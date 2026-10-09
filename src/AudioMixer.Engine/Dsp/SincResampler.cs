namespace AudioMixer.Engine.Dsp;

/// <summary>
/// Streaming mono sample-rate converter: band-limited (windowed-sinc) interpolation at a fixed ratio.
/// <para>Quality: a Kaiser-windowed sinc (beta 8.6, about -85 dB stopband) with <see cref="ZeroCrossings"/> zero crossings per side,
/// cut off at <see cref="Rolloff"/> of the lower Nyquist frequency, so downsampling does not alias. The kernel is tabulated at
/// <see cref="Phases"/> phases per input sample and linearly interpolated between them.</para>
/// <para>Real time: every buffer is allocated in the constructor for the whole supported range (<see cref="MinRate"/> to
/// <see cref="MaxRate"/> against any other supported rate), so <see cref="Configure"/>, <see cref="Reset"/> and <see cref="Process"/>
/// never allocate.</para>
/// <para>Timing: input-driven. Each call takes up to <see cref="MaxInput"/> samples and returns every output sample that can be
/// computed so far. Output sample j is the input signal at time j / outRate (no time shift), but it can only be computed once the
/// input has reached <see cref="HalfWidth"/> samples past that time, so the output count lags the ideal count by about that many
/// input samples. A caller that needs a fixed number of samples per call primes a FIFO with that lag (see NoiseSuppressor).</para>
/// </summary>
public sealed class SincResampler
{
    public const int ZeroCrossings = 32;
    public const int Phases = 128;
    public const int MinRate = 8000;
    public const int MaxRate = 192000;
    public const double Rolloff = 0.92;
    private const double KaiserBeta = 8.6;

    /// <summary>Largest half-width over every supported pair of rates (in input samples).</summary>
    public static readonly int MaxHalfWidthAll = HalfWidthFor(MaxRate, MinRate);

    private readonly float[] _table;
    private readonly float[] _hist;
    private int _w = 1;
    private double _step = 1;
    private double _pos;
    private int _count;

    /// <param name="maxInput">Most input samples per <see cref="Process"/> call.</param>
    public SincResampler(int maxInput)
    {
        if (maxInput <= 0) throw new ArgumentOutOfRangeException(nameof(maxInput));
        MaxInput = maxInput;
        _table = new float[MaxHalfWidthAll * Phases + 2];
        _hist = new float[maxInput + 2 * MaxHalfWidthAll + 4];
        Configure(48000, 48000);
    }

    public int MaxInput { get; }
    public int InRate { get; private set; }
    public int OutRate { get; private set; }

    /// <summary>Kernel half-width in input samples (also the processing lag, see the class remarks).</summary>
    public int HalfWidth => _w;

    public static bool Supports(int rate) => rate >= MinRate && rate <= MaxRate;

    /// <summary>Normalized cutoff (1 = input Nyquist).</summary>
    private static double Cutoff(int inRate, int outRate) => Rolloff * Math.Min(1.0, (double)outRate / inRate);

    /// <summary>Kernel half-width in input samples for a pair of rates.</summary>
    public static int HalfWidthFor(int inRate, int outRate) => (int)Math.Ceiling(ZeroCrossings / Cutoff(inRate, outRate));

    /// <summary>Most output samples one call with <paramref name="inputCount"/> inputs can return.</summary>
    public int MaxOutput(int inputCount) => (int)Math.Ceiling(inputCount / _step) + 2;

    /// <summary>Sets the rates and redesigns the kernel (no allocation), then resets the stream.</summary>
    public void Configure(int inRate, int outRate)
    {
        if (!Supports(inRate) || !Supports(outRate)) throw new ArgumentOutOfRangeException(nameof(inRate), $"Rates must be {MinRate}..{MaxRate} Hz.");
        InRate = inRate;
        OutRate = outRate;
        _step = (double)inRate / outRate;
        var fc = Cutoff(inRate, outRate);
        _w = HalfWidthFor(inRate, outRate);
        var n = _w * Phases;
        var i0b = BesselI0(KaiserBeta);
        for (var i = 0; i <= n; i++)
        {
            var x = (double)i / Phases;                 // distance from the centre, in input samples
            var r = x / _w;                             // 0..1 across the window
            var win = BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0b;
            var a = Math.PI * fc * x;
            var sinc = i == 0 ? 1.0 : Math.Sin(a) / a;
            _table[i] = (float)(fc * sinc * win);
        }
        _table[n + 1] = 0;
        Reset();
    }

    /// <summary>Clears the history: the stream restarts as if preceded by silence.</summary>
    public void Reset()
    {
        Array.Clear(_hist);
        _count = _w;   // _w samples of leading silence, so the first output has its full left wing
        _pos = _w;     // output 0 sits on input sample 0
    }

    /// <summary>Feeds <paramref name="input"/> (at most <see cref="MaxInput"/> samples) and writes the outputs that are ready.</summary>
    /// <param name="output">Room for at least <see cref="MaxOutput"/>(input.Length) samples.</param>
    /// <returns>Number of output samples written.</returns>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.Length > MaxInput) throw new ArgumentException("Input chunk larger than MaxInput.", nameof(input));
        input.CopyTo(_hist.AsSpan(_count));
        _count += input.Length;
        var w = _w;
        var o = 0;
        var hist = _hist;
        var table = _table;
        while (o < output.Length)
        {
            var c = (int)_pos;
            if (c + w >= _count) break;
            var frac = _pos - c;
            double acc = 0;
            // Left wing and centre: samples c, c-1, ... at distance frac, frac+1, ...
            var d = frac * Phases;
            for (var k = 0; k < w; k++, d += Phases)
            {
                var ii = (int)d;
                var f = (float)(d - ii);
                acc += hist[c - k] * (table[ii] + (table[ii + 1] - table[ii]) * f);
            }
            // Right wing: samples c+1, c+2, ... at distance 1-frac, 2-frac, ...
            d = (1 - frac) * Phases;
            for (var k = 1; k <= w; k++, d += Phases)
            {
                var ii = (int)d;
                if (ii > w * Phases) break;
                var f = (float)(d - ii);
                acc += hist[c + k] * (table[ii] + (table[ii + 1] - table[ii]) * f);
            }
            output[o++] = (float)acc;
            _pos += _step;
        }
        // Keep only what the next output still needs (its left wing).
        var drop = (int)_pos - w + 1;
        if (drop > 0)
        {
            if (drop > _count) drop = _count;
            hist.AsSpan(drop, _count - drop).CopyTo(hist);
            _count -= drop;
            _pos -= drop;
        }
        return o;
    }

    /// <summary>Zeroth-order modified Bessel function of the first kind (series; converges fast for the betas used here).</summary>
    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, q = x * x / 4;
        for (var k = 1; k < 50; k++)
        {
            term *= q / (k * (double)k);
            sum += term;
            if (term < 1e-12 * sum) break;
        }
        return sum;
    }
}
