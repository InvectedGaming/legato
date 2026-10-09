using AudioMixer.Engine.Dsp;
using AudioMixer.Engine.Model;
using AudioMixer.Engine.Settings;

namespace AudioMixer.Tests;

public class MixMathTests
{
    [Theory]
    [InlineData(100, 1.0)]
    [InlineData(50, 0.25)]
    [InlineData(0, 0.0)]
    [InlineData(-5, 0.0)]
    [InlineData(150, 1.0)] // never boosts
    public void FaderToGain_square_law(double volume, double expected) =>
        Assert.Equal(expected, MixMath.FaderToGain(volume), 5);

    [Fact]
    public void FaderToGain_nan_is_silent() => Assert.Equal(0f, MixMath.FaderToGain(double.NaN));

    [Fact]
    public void Muted_fader_is_silent() =>
        Assert.Equal(0f, MixMath.FaderToGain(new FaderSettings { Volume = 100, Muted = true }));

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(-1, 1, 0)]     // full Game: chat silent
    [InlineData(1, 0, 1)]      // full Chat: game silent
    [InlineData(-0.5, 1, 0.5)] // towards Game attenuates Chat
    [InlineData(0.25, 0.75, 1)]
    [InlineData(-7, 1, 0)]     // clamped
    public void ChatMix_balance(double balance, float game, float chat)
    {
        var (g, c) = MixMath.ChatMix(balance);
        Assert.Equal(game, g, 5);
        Assert.Equal(chat, c, 5);
    }

    [Fact]
    public void ChatMix_endpoints_and_centre_are_exact()
    {
        Assert.Equal((1f, 1f), MixMath.ChatMix(0));
        Assert.Equal((1f, 0f), MixMath.ChatMix(-1));
        Assert.Equal((0f, 1f), MixMath.ChatMix(1));
    }

    [Fact]
    public void ChatMix_is_monotonic_and_favoured_side_stays_unity()
    {
        float prevGame = 1, prevChat = -1;
        for (var i = -100; i <= 100; i++)
        {
            var (g, c) = MixMath.ChatMix(i / 100.0);
            Assert.True(g <= prevGame, $"game rises at {i}");
            Assert.True(c >= prevChat, $"chat falls at {i}");
            if (i <= 0) Assert.Equal(1f, g);
            if (i >= 0) Assert.Equal(1f, c);
            prevGame = g; prevChat = c;
        }
    }

    [Fact]
    public void Compute_applies_chatmix_to_monitor_only()
    {
        var s = new MixerSettings { ChatMix = -0.5 };
        s.Normalize();
        var g = MixMath.Compute(s);
        Assert.Equal(1f, g.Source(ChannelId.Game, Bus.Monitor), 5);
        Assert.Equal(0.5f, g.Source(ChannelId.Chat, Bus.Monitor), 5);
        Assert.Equal(1f, g.Source(ChannelId.Chat, Bus.Stream), 5); // stream mix unaffected
        Assert.Equal(1f, g.Source(ChannelId.Media, Bus.Monitor), 5);
    }

    [Fact]
    public void Compute_combines_channel_and_master()
    {
        var s = new MixerSettings();
        s.Normalize();
        s.Channel(ChannelId.Media).Stream.Volume = 50;
        s.Master.Stream.Volume = 50;
        var g = MixMath.Compute(s);
        Assert.Equal(0.25f * 0.25f, g.Total(ChannelId.Media, Bus.Stream), 5);
        s.Master.Stream.Muted = true;
        Assert.Equal(0f, MixMath.Compute(s).Total(ChannelId.Media, Bus.Stream));
    }

    [Fact]
    public void Mic_sidetone_is_off_by_default_and_mic_mute_silences_everything()
    {
        var s = new MixerSettings();
        s.Normalize();
        var g = MixMath.Compute(s);
        Assert.Equal(0f, g.Source(ChannelId.Mic, Bus.Monitor));
        Assert.Equal(1f, g.Source(ChannelId.Mic, Bus.Stream));
        Assert.Equal(1f, g.MicOut);

        s.Mic.Main.Muted = true;
        g = MixMath.Compute(s);
        Assert.Equal(0f, g.MicOut);
        Assert.Equal(0f, g.Source(ChannelId.Mic, Bus.Stream));
    }

    [Fact]
    public void MixRamp_reaches_target_gain_at_end_of_buffer()
    {
        var src = Enumerable.Repeat(1f, 200).ToArray(); // 100 stereo frames
        var acc = new float[200];
        SampleConverter.MixRamp(src, acc, 0f, 1f);
        Assert.Equal(1f, acc[^1], 4);
        Assert.True(acc[0] < 0.05f);
        Assert.True(acc.Zip(acc.Skip(2)).All(p => p.Second >= p.First)); // monotonic
    }

    [Fact]
    public void ApplyRampAndClip_clamps()
    {
        var buf = new[] { 2f, -2f, 0.5f, -0.5f };
        SampleConverter.ApplyRampAndClip(buf, 1f, 1f);
        Assert.Equal(new[] { 1f, -1f, 0.5f, -0.5f }, buf);
    }
}
