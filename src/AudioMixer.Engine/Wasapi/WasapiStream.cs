using System.Runtime.InteropServices;
using AudioMixer.Engine.Dsp;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioMixer.Engine.Wasapi;

/// <summary>Receives captured stereo float at the device sample rate.</summary>
public delegate void CaptureHandler(ReadOnlySpan<float> stereo, int sampleRate);

/// <summary>Fills an interleaved stereo float buffer completely, at the device sample rate.</summary>
public delegate void RenderHandler(Span<float> stereo, int sampleRate);

public enum StreamState
{
    Stopped,
    Starting,
    Running,
    Failed,
}

/// <summary>
/// Event-driven WASAPI shared-mode stream on its own MMCSS ("Pro Audio") thread.
/// Opens the device in its shared mix format (for VAC that is the cable's fixed 48 kHz format) and
/// converts to/from the mixer's stereo float. Never uses exclusive mode, never changes device settings.
/// </summary>
public abstract class WasapiStream : IDisposable
{
    /// <summary>AUDCLNT_E_DEVICE_INVALIDATED: device unplugged, disabled, or format changed.</summary>
    public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    public const int EAccessDenied = unchecked((int)0x80070005);

    protected const long BufferDuration100ns = 20 * 10_000; // 20 ms

    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private MMDevice? _device;
    protected AudioClient? Client;
    protected EventWaitHandle? Event;

    protected WasapiStream(string deviceId, string label, ILogger logger)
    {
        DeviceId = deviceId;
        Label = label;
        Logger = logger;
    }

    public string DeviceId { get; }
    public string Label { get; }
    protected ILogger Logger { get; }

    public StreamState State { get; private set; } = StreamState.Stopped;
    public string? Error { get; private set; }
    public int SampleRate { get; private set; }
    public int DeviceChannels { get; private set; }
    public SampleKind Kind { get; private set; }
    public int BufferFrames { get; private set; }
    public string? DeviceName { get; private set; }

    protected abstract bool IsCapture { get; }

    /// <summary>Opens the device and starts the audio thread. Throws on failure.</summary>
    public void Start()
    {
        State = StreamState.Starting;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _device = enumerator.GetDevice(DeviceId);
            if (_device.State != DeviceState.Active)
                throw new InvalidOperationException($"Device is not active ({_device.State}).");
            DeviceName = _device.FriendlyName;
            Client = _device.AudioClient;
            var fmt = Client.MixFormat;
            (Kind, DeviceChannels, SampleRate) = Describe(fmt);
            Client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback,
                BufferDuration100ns, 0, fmt, Guid.Empty);
            BufferFrames = Client.BufferSize;
            Event = new EventWaitHandle(false, EventResetMode.AutoReset);
            Client.SetEventHandle(Event.SafeWaitHandle.DangerousGetHandle());
            OnInitialized();
            Client.Start();
            State = StreamState.Running;
            _thread = new Thread(ThreadMain) { IsBackground = true, Name = $"wasapi-{Label}", Priority = ThreadPriority.Highest };
            _thread.Start();
            Logger.LogInformation("{Label}: opened {Name} ({Rate} Hz, {Ch} ch, {Kind}, buffer {Frames} frames)",
                Label, DeviceName, SampleRate, DeviceChannels, Kind, BufferFrames);
        }
        catch (Exception ex)
        {
            Fail(ex);
            CleanupClient();
            throw;
        }
    }

    protected virtual void OnInitialized() { }

    protected abstract void Process();

    private void ThreadMain()
    {
        var taskIndex = 0;
        var mmcss = Mmcss.AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                // Timeout lets us notice cancellation and stalled devices.
                Event!.WaitOne(200);
                if (_cts.IsCancellationRequested) break;
                Process();
            }
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Fail(ex);
        }
        finally
        {
            try { Client?.Stop(); } catch { }
            if (mmcss != IntPtr.Zero) Mmcss.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    private void Fail(Exception ex)
    {
        State = StreamState.Failed;
        var hr = ex is COMException ce ? ce.HResult : ex.HResult;
        Error = hr switch
        {
            AudclntEDeviceInvalidated => "Device was removed or changed (AUDCLNT_E_DEVICE_INVALIDATED).",
            EAccessDenied => "Access denied. Check Windows microphone privacy settings (ms-settings:privacy-microphone).",
            _ => ex.Message,
        };
        Logger.LogWarning("{Label}: stream failed: {Error} (0x{Hr:X8})", Label, Error, hr);
    }

    public static (SampleKind kind, int channels, int rate) Describe(WaveFormat fmt)
    {
        var kind = fmt.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat => SampleKind.Float32,
            WaveFormatEncoding.Pcm => PcmKind(fmt.BitsPerSample),
            WaveFormatEncoding.Extensible when fmt is WaveFormatExtensible ext =>
                ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT ? SampleKind.Float32 : PcmKind(fmt.BitsPerSample),
            _ => throw new NotSupportedException($"Unsupported device format {fmt.Encoding}"),
        };
        return (kind, fmt.Channels, fmt.SampleRate);
    }

    private static SampleKind PcmKind(int bits) => bits switch
    {
        16 => SampleKind.Pcm16,
        24 => SampleKind.Pcm24,
        32 => SampleKind.Pcm32,
        _ => throw new NotSupportedException($"Unsupported PCM bit depth {bits}"),
    };

    private void CleanupClient()
    {
        try { Client?.Dispose(); } catch { }
        Client = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        Event?.Dispose();
        Event = null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { Event?.Set(); } catch { }
        if (_thread is not null && !_thread.Join(1000))
            Logger.LogWarning("{Label}: audio thread did not stop in time", Label);
        CleanupClient();
        if (State != StreamState.Failed) State = StreamState.Stopped;
        GC.SuppressFinalize(this);
    }
}

/// <summary>Captures a device and delivers stereo float buffers (at the device rate) to a callback.</summary>
public sealed class WasapiCaptureStream : WasapiStream
{
    private readonly CaptureHandler _onData;
    private float[] _stereo = new float[4096 * 2];
    private AudioCaptureClient? _capture;

    public WasapiCaptureStream(string deviceId, string label, CaptureHandler onData, ILogger logger)
        : base(deviceId, label, logger)
    {
        _onData = onData;
    }

    protected override bool IsCapture => true;

    protected override void OnInitialized() => _capture = Client!.AudioCaptureClient;

    protected override void Process()
    {
        var capture = _capture!;
        var blockAlign = SampleConverter.BytesPerSample(Kind) * DeviceChannels;
        while (capture.GetNextPacketSize() > 0)
        {
            var ptr = capture.GetBuffer(out var frames, out var flags);
            try
            {
                if (frames <= 0) continue;
                if (_stereo.Length < frames * 2) _stereo = new float[frames * 4];
                var dst = _stereo.AsSpan(0, frames * 2);
                if ((flags & AudioClientBufferFlags.Silent) != 0)
                {
                    dst.Clear();
                }
                else
                {
                    unsafe
                    {
                        var src = new ReadOnlySpan<byte>((void*)ptr, frames * blockAlign);
                        SampleConverter.ToStereo(src, Kind, DeviceChannels, frames, dst);
                    }
                }
                _onData(dst, SampleRate);
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }
        }
    }
}

/// <summary>Renders to a device, pulling stereo float (at the device rate) from a callback.</summary>
public sealed class WasapiRenderStream : WasapiStream
{
    private readonly RenderHandler _fill;
    private float[] _stereo = new float[4096 * 2];
    private AudioRenderClient? _render;

    /// <param name="fill">Called with an interleaved stereo buffer to fill completely, and the device sample rate.</param>
    public WasapiRenderStream(string deviceId, string label, RenderHandler fill, ILogger logger)
        : base(deviceId, label, logger)
    {
        _fill = fill;
    }

    protected override bool IsCapture => false;

    protected override void OnInitialized()
    {
        _render = Client!.AudioRenderClient;
        // Pre-roll silence so the first period doesn't glitch.
        var frames = Client.BufferSize;
        _render.GetBuffer(frames);
        _render.ReleaseBuffer(frames, AudioClientBufferFlags.Silent);
    }

    protected override void Process()
    {
        var client = Client!;
        var available = client.BufferSize - client.CurrentPadding;
        if (available <= 0) return;
        if (_stereo.Length < available * 2) _stereo = new float[available * 4];
        var src = _stereo.AsSpan(0, available * 2);
        _fill(src, SampleRate);
        var ptr = _render!.GetBuffer(available);
        unsafe
        {
            var blockAlign = SampleConverter.BytesPerSample(Kind) * DeviceChannels;
            var dst = new Span<byte>((void*)ptr, available * blockAlign);
            SampleConverter.FromStereo(src, dst, Kind, DeviceChannels, available);
        }
        _render.ReleaseBuffer(available, AudioClientBufferFlags.None);
    }
}

internal static class Mmcss
{
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref int taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
