using AudioMixer.Engine.Dsp;

namespace AudioMixer.Engine;

/// <summary>
/// An engine that opens no audio streams. Used by --no-audio (frontend development next to a running mixer, without
/// rendering a second copy of the mix into the cables) and as a base for test fakes.
/// </summary>
public class NullAudioEngine : IAudioEngine
{
    private static readonly EngineSlot[] Slots = Enum.GetValues<EngineSlot>();

    public GainTable Gains { get; set; } = GainTable.Silent;

    public virtual void Start() { }

    public virtual void Poke(bool devicesChanged = false) { }

    public virtual (float[] sources, float monitor, float stream, float micOut) TakeMeters() =>
        (new float[GainTable.SourceCount], 0, 0, 0);

    public virtual IReadOnlyList<SlotStatus> GetStatus() =>
        Slots.Select(s => new SlotStatus(s, null, null, "Stopped", null, 0, 0, 0, 1)).ToList();

    public virtual void Dispose() => GC.SuppressFinalize(this);
}
