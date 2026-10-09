using System.Runtime.InteropServices;

namespace AudioMixer.Engine.Dsp.Mic;

/// <summary>
/// P/Invoke to RNNoise (Xiph / Jean-Marc Valin, BSD-3-Clause), the native rnnoise.dll that ships in the
/// YellowDogMan.RRNoise.NET NuGet package (runtimes/win-x64/native). Only the C API is used; see THIRD_PARTY_NOTICES.md.
/// RNNoise works on 48 kHz mono, 480-sample (10 ms) frames, with samples scaled to the 16-bit range (±32768).
/// </summary>
internal static unsafe class RnNoiseNative
{
    private const string Lib = "rnnoise";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void rnnoise_destroy(IntPtr st);

    /// <summary>Denoises one frame (out may not alias in). Returns the voice-activity probability 0..1.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern float rnnoise_process_frame(IntPtr st, float* output, float* input);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int rnnoise_get_frame_size();

    /// <summary>Safe wrapper for one frame (arrays of <see cref="NoiseSuppressor.FrameSize"/>).</summary>
    public static float ProcessFrame(IntPtr st, float[] output, float[] input)
    {
        fixed (float* pin = input)
        fixed (float* pout = output)
            return rnnoise_process_frame(st, pout, pin);
    }

    private static readonly Lazy<string?> LoadError = new(() =>
    {
        try
        {
            var n = rnnoise_get_frame_size();
            return n == NoiseSuppressor.FrameSize ? null : $"rnnoise frame size is {n}, expected {NoiseSuppressor.FrameSize}.";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "rnnoise native library could not be loaded: " + ex.Message;
        }
    });

    /// <summary>Null when the native library loaded and matches; otherwise why not.</summary>
    public static string? Error => LoadError.Value;
}

/// <summary>
/// AI noise suppression (RNNoise). Downmixes the interleaved input to mono, runs RNNoise on 480-sample frames and writes the
/// result to every channel. <see cref="Strength"/> blends the denoised signal with the time-aligned dry signal (100 = fully
/// denoised). Any buffer size works: samples are collected into frames, and the output is always exactly a fixed delay behind
/// the input (the frame collection plus RNNoise's own analysis delay).
/// <para>RNNoise only works at 48 kHz. At any other rate from <see cref="SincResampler.MinRate"/> to <see cref="SincResampler.MaxRate"/>
/// the mono signal is resampled to 48 kHz (windowed-sinc, <see cref="SincResampler"/>), denoised, and resampled back. A small FIFO
/// at the device rate, primed with <see cref="ResamplePrimeSamples"/> samples of silence, turns the resamplers' variable output counts
/// into exactly one output sample per input sample, so the delay stays fixed (<see cref="LatencyMsAt"/>). All buffers are
/// allocated in the constructor; Process never allocates. Outside that range (or without the native library) the stage passes
/// audio through untouched and reports why.</para>
/// </summary>
public sealed class NoiseSuppressor : IAudioEffect, IDisposable
{
    public const int FrameSize = 480;
    public const int SampleRate = 48000;

    /// <summary>RNNoise's internal delay (overlap-add analysis/synthesis): its output lags its input by one frame.</summary>
    public const int RnNoiseDelaySamples = FrameSize;

    /// <summary>Added latency at 48 kHz: frame collection (480) + RNNoise delay (480) = 960 samples = 20 ms.</summary>
    public const int LatencySamples = FrameSize + RnNoiseDelaySamples;

    /// <summary>Latency at 48 kHz (no resampling): 20 ms.</summary>
    public static double LatencyMs => LatencySamples * 1000.0 / SampleRate;

    /// <summary>Device-rate samples per resampling step (bounds every internal buffer).</summary>
    private const int Chunk = 1024;
    private const int FifoSize = 16384; // power of two, > prime + Chunk + resampler jitter
    private const int DryRingSize = 4096; // power of two, > LatencySamples
    private const float Scale = 32768f;

    private readonly float[] _in = new float[FrameSize];
    private readonly float[] _out = new float[FrameSize];
    private readonly float[] _nativeIn = new float[FrameSize];
    private readonly float[] _nativeOut = new float[FrameSize];
    private readonly float[] _dry = new float[DryRingSize];

    // Resampled path (rate != 48 kHz). Sized for the whole supported rate range.
    private readonly SincResampler _down = new(Chunk);
    private readonly SincResampler _up;
    private readonly float[] _mono = new float[Chunk];
    private readonly float[] _core;
    private readonly float[] _upOut;
    private readonly float[] _fifo = new float[FifoSize];
    private long _fifoRead, _fifoWrite;

    private IntPtr _state;
    private long _written; // mono samples written into the dry ring
    private int _pos;
    private int _rate = SampleRate;
    private int _channels = 2;
    private float _mix = 1f;
    private int _vadBits;

    public NoiseSuppressor()
    {
        var coreMax = (int)Math.Ceiling(Chunk * (double)SampleRate / SincResampler.MinRate) + 4;
        _core = new float[coreMax];
        _up = new SincResampler(coreMax);
        _upOut = new float[(int)Math.Ceiling(coreMax * (double)SincResampler.MaxRate / SampleRate) + 4];
        Error = RnNoiseNative.Error;
        if (Error is null)
        {
            _state = RnNoiseNative.rnnoise_create(IntPtr.Zero); // built-in model; allocates natively, so done here, never on the audio thread
            if (_state == IntPtr.Zero) Error = "rnnoise_create failed.";
        }
    }

    /// <summary>True when the native library is loaded (independent of the sample rate).</summary>
    public static bool LibraryAvailable => RnNoiseNative.Error is null;

    /// <summary>Why the denoiser cannot run at all (native library missing), else null.</summary>
    public string? Error { get; }

    public bool Enabled { get; set; } = true;

    /// <summary>0..100: blend of denoised (100) and dry (0) signal.</summary>
    public float Strength { get; set; } = 100;

    /// <summary>True when the last Process call actually denoised (enabled, library loaded, supported rate).</summary>
    public bool Active { get; private set; }

    /// <summary>True when a sample rate can be denoised: 48 kHz directly, or any rate the resampler supports.</summary>
    public static bool SupportsRate(int rate) => rate == SampleRate || SincResampler.Supports(rate);

    /// <summary>True when the current format can be denoised.</summary>
    public bool CanRun => _state != IntPtr.Zero && SupportsRate(_rate);

    /// <summary>True when the current rate is not 48 kHz, so the stage resamples around RNNoise.</summary>
    public bool Resampling => _rate != SampleRate && SincResampler.Supports(_rate);

    /// <summary>Times the output FIFO ran short (never expected; the priming covers the resamplers' lag). For tests and diagnostics.</summary>
    public long Underruns { get; private set; }

    /// <summary>RNNoise's voice-activity probability for the last frame, 0..1.</summary>
    public float VoiceProbability => BitConverter.Int32BitsToSingle(Volatile.Read(ref _vadBits));

    /// <summary>
    /// Silence the output FIFO starts with at a device rate other than 48 kHz: the most the two resamplers can hold back (their kernel
    /// half-widths, the up-resampler's converted to the device rate) plus rounding. 0 at 48 kHz.
    /// </summary>
    public static int ResamplePrimeSamples(int rate)
    {
        if (rate == SampleRate || !SincResampler.Supports(rate)) return 0;
        var down = SincResampler.HalfWidthFor(rate, SampleRate) + 1;           // device-rate samples
        var up = SincResampler.HalfWidthFor(SampleRate, rate) + 1;             // 48 kHz samples
        return down + (int)Math.Ceiling(up * (double)rate / SampleRate) + 2;
    }

    /// <summary>Total added latency in ms at a device rate: 20 ms, plus the resampling FIFO when the rate is not 48 kHz.</summary>
    public static double LatencyMsAt(int rate) =>
        rate <= 0 || rate == SampleRate || !SincResampler.Supports(rate) ? LatencyMs : LatencyMs + ResamplePrimeSamples(rate) * 1000.0 / rate;

    public void Prepare(int sampleRate, int channels)
    {
        _rate = sampleRate;
        _channels = Math.Max(1, channels);
        if (Resampling)
        {
            _down.Configure(sampleRate, SampleRate);
            _up.Configure(SampleRate, sampleRate);
        }
        Reset();
    }

    /// <summary>Clears the frame buffers and the resampling state. RNNoise's own recurrent state is kept: rnnoise_init allocates in
    /// some versions, so it is never called on the audio thread, and the network re-adapts within a few frames anyway.</summary>
    public void Reset()
    {
        Array.Clear(_in);
        Array.Clear(_out);
        Array.Clear(_dry);
        _written = 0;
        _pos = 0;
        _mix = Math.Clamp(Strength, 0, 100) / 100f;
        Volatile.Write(ref _vadBits, 0);
        _down.Reset();
        _up.Reset();
        Array.Clear(_fifo);
        _fifoRead = 0;
        _fifoWrite = ResamplePrimeSamples(_rate);
    }

    public void Process(Span<float> buf)
    {
        Active = false;
        if (!Enabled || !CanRun) return;
        Active = true;
        if (_rate == SampleRate) ProcessDirect(buf);
        else ProcessResampled(buf);
    }

    /// <summary>48 kHz: one mono sample in, one (delayed) sample out.</summary>
    private void ProcessDirect(Span<float> buf)
    {
        var ch = _channels;
        var frames = buf.Length / ch;
        var inv = 1f / ch;
        for (var f = 0; f < frames; f++)
        {
            var o = f * ch;
            var mono = 0f;
            for (var c = 0; c < ch; c++) mono += buf[o + c];
            var y = Tick(mono * inv);
            for (var c = 0; c < ch; c++) buf[o + c] = y;
        }
    }

    /// <summary>Other rates: mono → 48 kHz → RNNoise framing → device rate → FIFO, in chunks of at most <see cref="Chunk"/> frames.</summary>
    private void ProcessResampled(Span<float> buf)
    {
        var ch = _channels;
        var frames = buf.Length / ch;
        var inv = 1f / ch;
        for (var start = 0; start < frames; start += Chunk)
        {
            var n = Math.Min(Chunk, frames - start);
            for (var f = 0; f < n; f++)
            {
                var o = (start + f) * ch;
                var mono = 0f;
                for (var c = 0; c < ch; c++) mono += buf[o + c];
                _mono[f] = mono * inv;
            }
            var m = _down.Process(_mono.AsSpan(0, n), _core);
            for (var i = 0; i < m; i++) _core[i] = Tick(_core[i]);
            var k = _up.Process(_core.AsSpan(0, m), _upOut);
            for (var i = 0; i < k; i++)
            {
                if (_fifoWrite - _fifoRead >= FifoSize) _fifoRead++; // cannot happen in steady state; drop the oldest rather than corrupt
                _fifo[(int)(_fifoWrite++ & (FifoSize - 1))] = _upOut[i];
            }
            for (var f = 0; f < n; f++)
            {
                float y;
                if (_fifoRead < _fifoWrite) y = _fifo[(int)(_fifoRead++ & (FifoSize - 1))];
                else
                {
                    y = 0;
                    Underruns++;
                }
                var o = (start + f) * ch;
                for (var c = 0; c < ch; c++) buf[o + c] = y;
            }
        }
    }

    /// <summary>One 48 kHz mono sample in, the output <see cref="LatencySamples"/> earlier out (denoised/dry blend).</summary>
    private float Tick(float mono)
    {
        if (!float.IsFinite(mono)) mono = 0;
        var y = _out[_pos];
        _in[_pos] = mono;
        _dry[(int)(_written & (DryRingSize - 1))] = mono;
        _written++;
        if (++_pos == FrameSize)
        {
            RunFrame();
            _pos = 0;
        }
        return y;
    }

    private void RunFrame()
    {
        for (var k = 0; k < FrameSize; k++) _nativeIn[k] = _in[k] * Scale;
        var vad = RnNoiseNative.ProcessFrame(_state, _nativeOut, _nativeIn);
        Volatile.Write(ref _vadBits, BitConverter.SingleToInt32Bits(float.IsFinite(vad) ? Math.Clamp(vad, 0, 1) : 0));

        // _nativeOut[k] is the denoised version of the input sample RnNoiseDelaySamples earlier; blend with that dry sample.
        var frameStart = _written - FrameSize;
        var target = Math.Clamp(Strength, 0, 100) / 100f;
        var m = _mix;
        var step = (target - m) / FrameSize;
        for (var k = 0; k < FrameSize; k++)
        {
            m += step;
            var idx = frameStart + k - RnNoiseDelaySamples;
            var dry = idx >= 0 ? _dry[(int)(idx & (DryRingSize - 1))] : 0f;
            var wet = _nativeOut[k] / Scale;
            if (!float.IsFinite(wet)) wet = 0;
            _out[k] = dry + (wet - dry) * m;
        }
        _mix = target;
    }

    public void Dispose()
    {
        var st = Interlocked.Exchange(ref _state, IntPtr.Zero);
        if (st != IntPtr.Zero) RnNoiseNative.rnnoise_destroy(st);
    }
}
