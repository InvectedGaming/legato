namespace AudioMixer.Engine.Dsp;

/// <summary>
/// Consumer side of an <see cref="AudioRing"/> with adaptive resampling (a simple ASRC).
/// VAC cables run on the system timer, the headphones on their own crystal, so capture and render drift apart.
/// The reader keeps the ring near a target fill level by nudging its resampling ratio (PI controller, max +-0.5%),
/// and also converts nominal rates (e.g. a 44.1 kHz source into a 48 kHz output).
/// Hard limits: above the max fill it drops audio; if the ring runs dry it pads silence and re-primes.
/// </summary>
public sealed class DriftReader
{
    private const int Ch = AudioRing.Channels;
    private const double MaxCorrection = 0.005;
    // Critically damped PI on an integrating plant (fill = integral of rate mismatch), loop time constant ~5 s.
    // Kp stays small so short-term fill jitter only moves the pitch by ~100 ppm; the integral tracks real drift.
    private const double Kp = 0.0026;
    private const double Ki = 0.00000088;
    private const double IntegralLimit = 3400; // Ki * limit = 0.3%, far above real clock drift (~0.01-0.05%)

    private readonly AudioRing _ring;
    private float[] _work = new float[4096 * Ch];
    private int _workFrames;     // frames in _work; _work[0] is the current interpolation base frame
    private double _frac;        // fractional read position relative to _work[0]
    private double _integral;
    private double _smoothedFill = -1;
    private bool _starved = true;

    public DriftReader(AudioRing ring, double targetMs = 20, double maxMs = 80)
    {
        _ring = ring;
        TargetMs = targetMs;
        MaxMs = maxMs;
    }

    public double TargetMs { get; }
    public double MaxMs { get; }

    /// <summary>Correction factor applied on top of the nominal rate ratio (1.0 = none).</summary>
    public double Correction { get; private set; } = 1.0;

    /// <summary>Number of times the ring ran dry while playing (not counted while idle/starved).</summary>
    public long UnderrunEvents { get; private set; }

    /// <summary>Frames discarded because the fill level exceeded the max.</summary>
    public long DroppedFrames { get; private set; }

    public bool IsStarved => _starved;

    /// <summary>Smoothed ring fill (ms of source audio) the controller works on; null before the first measurement.</summary>
    public double? FillMs { get; private set; }

    public void Reset()
    {
        _workFrames = 0;
        _frac = 0;
        _integral = 0;
        _smoothedFill = -1;
        Correction = 1.0;
        FillMs = null;
        _starved = true;
    }

    /// <summary>Fills dest (interleaved stereo, frames = dest.Length/2) at <paramref name="outRate"/>. Always fills completely.</summary>
    public void Read(Span<float> dest, int outRate)
    {
        var frames = dest.Length / Ch;
        if (frames == 0) return;
        var inRate = _ring.SampleRate;
        var available = _ring.AvailableFrames;
        var targetFrames = Math.Max(1, (int)(inRate * TargetMs / 1000));
        var maxFrames = (int)(inRate * MaxMs / 1000);

        var nominal = (double)inRate / outRate;
        var readFrames = frames * nominal;
        var startFill = targetFrames + (int)Math.Ceiling(readFrames);

        if (_starved)
        {
            // Wait for a cushion before (re)starting, so a dry source doesn't underrun every buffer.
            if (available < startFill)
            {
                dest.Clear();
                return;
            }
            _starved = false;
            _smoothedFill = -1;
            _integral = 0;
            // Start exactly at the target latency; stale audio queued while idle is not counted as a drop.
            if (available > startFill) available -= _ring.TrimTo(startFill);
        }
        else if (available > maxFrames)
        {
            DroppedFrames += _ring.TrimTo(startFill);
            available = _ring.AvailableFrames;
            _integral = 0;
            _smoothedFill = -1;
        }

        // PI controller on the smoothed fill left *after* this read. Above target => read slightly faster.
        var after = available - readFrames;
        _smoothedFill = _smoothedFill < 0 ? after : _smoothedFill * 0.98 + after * 0.02;
        FillMs = _smoothedFill * 1000.0 / inRate;
        var err = (_smoothedFill - targetFrames) / targetFrames;
        _integral = Math.Clamp(_integral + err, -IntegralLimit, IntegralLimit);
        Correction = 1 + Math.Clamp(Kp * err + Ki * _integral, -MaxCorrection, MaxCorrection);
        var ratio = nominal * Correction;

        // _work must hold every frame an interpolation point touches.
        var lastPos = _frac + (frames - 1) * ratio;
        var needFrames = (int)Math.Floor(lastPos) + 2;
        EnsureWork(needFrames);
        if (_workFrames < needFrames)
            _workFrames += _ring.Read(_work.AsSpan(_workFrames * Ch, (needFrames - _workFrames) * Ch));

        if (_workFrames < needFrames)
        {
            UnderrunEvents++;
            var usable = 0;
            for (var i = 0; i < frames; i++)
            {
                var p = _frac + i * ratio;
                var idx = (int)p;
                if (idx + 1 >= _workFrames) break;
                Interp(dest, i, idx, p - idx);
                usable++;
            }
            dest.Slice(usable * Ch).Clear();
            _workFrames = 0;
            _frac = 0;
            _starved = true;
            return;
        }

        for (var i = 0; i < frames; i++)
        {
            var p = _frac + i * ratio;
            var idx = (int)p;
            Interp(dest, i, idx, p - idx);
        }

        var end = _frac + frames * ratio;
        var consumed = (int)Math.Floor(end);
        _frac = end - consumed;
        var keep = _workFrames - consumed;
        if (keep > 0 && consumed > 0)
            Array.Copy(_work, consumed * Ch, _work, 0, keep * Ch);
        _workFrames = Math.Max(0, keep);
    }

    private void Interp(Span<float> dest, int i, int idx, double t)
    {
        var a = idx * Ch;
        var b = a + Ch;
        var tf = (float)t;
        dest[i * Ch] = _work[a] + (_work[b] - _work[a]) * tf;
        dest[i * Ch + 1] = _work[a + 1] + (_work[b + 1] - _work[a + 1]) * tf;
    }

    private void EnsureWork(int frames)
    {
        if (_work.Length < frames * Ch)
            Array.Resize(ref _work, frames * Ch * 2);
    }
}
