using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Engine.Dsp;

/// <summary>Pure gain math. No audio I/O, fully unit-testable.</summary>
public static class MixMath
{
    /// <summary>
    /// Fader position (0..100) to linear amplitude. Square-law taper: 100 = 1.0 (0 dB), 50 = 0.25 (-12 dB), 0 = silence.
    /// Faders never boost above unity.
    /// </summary>
    public static float FaderToGain(double volume)
    {
        if (!double.IsFinite(volume) || volume <= 0) return 0f;
        var x = Math.Min(volume, 100) / 100.0;
        return (float)(x * x);
    }

    public static float FaderToGain(FaderSettings f) => f.Muted ? 0f : FaderToGain(f.Volume);

    /// <summary><see cref="FaderToGain(double)"/> in binary64, for reported values (gainDb, effective dB): the spec computes those in
    /// double precision so every implementation rounds them identically.</summary>
    public static double FaderToGainExact(double volume)
    {
        if (!double.IsFinite(volume) || volume <= 0) return 0;
        var x = Math.Min(volume, 100) / 100.0;
        return x * x;
    }

    public static double FaderToGainExact(double volume, bool muted) => muted ? 0 : FaderToGainExact(volume);

    /// <summary><see cref="ChatMix"/> in binary64, for reported values.</summary>
    public static (double left, double right) ChatMixExact(double balance)
    {
        if (!double.IsFinite(balance)) balance = 0;
        balance = Math.Clamp(balance, -1, 1);
        return (balance > 0 ? 1 - balance : 1, balance < 0 ? 1 + balance : 1);
    }

    public static double GainToDb(float gain) => gain <= 0 ? double.NegativeInfinity : 20 * Math.Log10(gain);

    /// <summary>
    /// ChatMix balance for a (left, right) pair; the default pair is (Game, Chat). -1 = full left (right exactly 0),
    /// 0 = both at 100%, +1 = full right (left exactly 0). Moving towards the left attenuates the right as 1 - |balance|
    /// (linear amplitude, exactly 0 at the end), and vice versa; the favoured side stays at 100%.
    /// </summary>
    public static (float left, float right) ChatMix(double balance)
    {
        if (!double.IsFinite(balance)) balance = 0;
        balance = Math.Clamp(balance, -1, 1);
        var left = balance > 0 ? 1 - balance : 1;
        var right = balance < 0 ? 1 + balance : 1;
        return ((float)left, (float)right);
    }

    public static GainTable Compute(MixerSettings s)
    {
        var mon = new float[GainTable.SourceCount];
        var str = new float[GainTable.SourceCount];
        var (cmLeft, cmRight) = ChatMix(s.ChatMix);
        foreach (var ch in Channels.AppChannels)
        {
            var c = s.Channel(ch);
            var cm = ch == s.ChatMixLeft ? cmLeft : ch == s.ChatMixRight ? cmRight : 1f; // channels outside the pair are unaffected
            mon[(int)ch] = FaderToGain(c.Monitor) * cm;
            str[(int)ch] = FaderToGain(c.Stream);
        }
        var micMain = FaderToGain(s.Mic.Main);
        mon[(int)ChannelId.Mic] = micMain * FaderToGain(s.Mic.Monitor);
        str[(int)ChannelId.Mic] = micMain * FaderToGain(s.Mic.Stream);
        return new GainTable(mon, str, FaderToGain(s.Master.Monitor), FaderToGain(s.Master.Stream), micMain);
    }
}

/// <summary>Immutable snapshot of all gains, swapped atomically into the audio threads.</summary>
public sealed class GainTable
{
    /// <summary>Sources are Game, Chat, Media, Aux, Mic (ChannelId 0..4).</summary>
    public const int SourceCount = 5;

    public GainTable(float[] monitor, float[] stream, float masterMonitor, float masterStream, float micOut)
    {
        Monitor = monitor;
        Stream = stream;
        MasterMonitor = masterMonitor;
        MasterStream = masterStream;
        MicOut = micOut;
    }

    public float[] Monitor { get; }
    public float[] Stream { get; }
    public float MasterMonitor { get; }
    public float MasterStream { get; }
    /// <summary>Gain of the mic signal sent to the Mic cable.</summary>
    public float MicOut { get; }

    public float Source(ChannelId src, Bus bus) => bus == Bus.Monitor ? Monitor[(int)src] : Stream[(int)src];
    public float Master(Bus bus) => bus == Bus.Monitor ? MasterMonitor : MasterStream;

    /// <summary>Total gain from a source to the final output of a bus.</summary>
    public float Total(ChannelId src, Bus bus) => Source(src, bus) * Master(bus);

    public static readonly GainTable Silent = new(new float[SourceCount], new float[SourceCount], 0, 0, 0);
}
