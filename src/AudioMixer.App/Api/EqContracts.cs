using System.ComponentModel.DataAnnotations;

namespace AudioMixer.App.Api;

// v1 wire contract for the per-channel EQ and presets. Same rules as Contracts.cs.

/// <summary>Filter shape of an EQ band (RBJ cookbook biquads).</summary>
public enum EqBandType
{
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
    Notch,
}

/// <summary>
/// Preset category. Channel presets apply to game, chat, media and aux; mic presets apply only to the mic EQ (the EQ stage of the
/// mic processing chain). Applying a preset of the other category returns 409.
/// </summary>
public enum PresetCategory
{
    Channel,
    Mic,
}

/// <summary>Where a preset comes from. BuiltIn presets are read-only.</summary>
public enum PresetOrigin
{
    BuiltIn,
    User,
    Sonar,
}

/// <summary>One parametric EQ band.</summary>
/// <param name="Enabled">Band on/off.</param>
/// <param name="Type">Filter shape.</param>
/// <param name="Frequency">Centre/corner frequency in Hz (limits.eq.frequencyMin..frequencyMax).</param>
/// <param name="Gain">Gain in dB (limits.eq.gainMin..gainMax). Used by peaking, lowShelf and highShelf; ignored by the others.</param>
/// <param name="Q">Q (limits.eq.qMin..qMax). For shelves this is the RBJ shelf Q (0.7071 = steepest without overshoot).</param>
public sealed record EqBand(bool Enabled, EqBandType Type, double Frequency, double Gain, double Q);

/// <summary>A full set of EQ values. Processing order: preamp, bands, bass boost, treble boost, voice clarity, limiter.</summary>
/// <param name="Enabled">Global EQ switch. False = the channel passes through untouched (limiter included).</param>
/// <param name="Preamp">General gain before the filters, dB (limits.eq.toneMin..toneMax).</param>
/// <param name="BassBoost">Low shelf at limits.eq.bassFrequency, dB.</param>
/// <param name="TrebleBoost">High shelf at limits.eq.trebleFrequency, dB.</param>
/// <param name="VoiceClarity">Presence peak at limits.eq.voiceClarityFrequency, dB.</param>
/// <param name="Limiter">Output safety limiter: the channel never exceeds 0 dBFS, so boosts cannot clip. Always false on the mic EQ and on
/// mic presets: the mic chain ends in its own limiter (micProcessing.limiter), so the EQ never limits twice.</param>
/// <param name="Bands">Exactly limits.eq.bandCount bands, index 0 first.</param>
public sealed record EqParameters(bool Enabled, double Preamp, double BassBoost, double TrebleBoost, double VoiceClarity, bool Limiter, IReadOnlyList<EqBand> Bands);

/// <summary>EQ of one channel. On game, chat, media and aux it is applied before the monitoring/streaming split, so both mixes hear
/// it. On the mic it is the eq stage of the mic processing chain (after the gate, before the compressor).</summary>
/// <param name="Channel">game, chat, media, aux or mic (limits.eq.channelIds).</param>
/// <param name="PresetId">Preset last applied to the channel, or null (custom).</param>
/// <param name="PresetName">Name of that preset, or null.</param>
/// <param name="Modified">True if the values were changed after the preset was applied (always false without a preset).</param>
/// <param name="Eq">The values in use.</param>
public sealed record ChannelEq(ApiChannelId Channel, string? PresetId, string? PresetName, bool Modified, EqParameters Eq);

/// <summary>A saved set of EQ values.</summary>
/// <param name="Id">Stable id. Built-in ids are fixed words (flat, bass-boost, ...); user and imported ids start with "u-".</param>
/// <param name="Name">Display name (max limits.eq.presetNameMaxLength).</param>
/// <param name="BuiltIn">True for presets shipped with the app (read-only).</param>
/// <param name="Origin">builtIn, user or sonar (imported from SteelSeries Sonar).</param>
/// <param name="Channel">Channel the preset is meant for. For channel presets a filter hint (game, chat, media, aux) or null for any
/// of them; a channel preset can be applied to any of the four. Always mic for mic presets.</param>
/// <param name="Eq">The values.</param>
/// <param name="Category">channel or mic. A preset can only be applied to a channel of its category.</param>
public sealed record Preset(string Id, string Name, bool BuiltIn, PresetOrigin Origin, ApiChannelId? Channel, EqParameters Eq, PresetCategory Category);

/// <summary>One point of a magnitude response.</summary>
/// <param name="Frequency">Hz.</param>
/// <param name="GainDb">Gain at that frequency in dB (preamp plus all active filters).</param>
public sealed record EqResponsePoint(double Frequency, double GainDb);

/// <summary>Computed magnitude response of a channel's EQ, log-spaced from limits.eq.frequencyMin to frequencyMax. Draw it as-is.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Enabled">The channel's global EQ switch. The curve shows the configured values either way; when false the audio is not processed.</param>
/// <param name="SampleRate">Sample rate the curve was computed at (Hz).</param>
/// <param name="Points">The curve, low to high frequency.</param>
public sealed record EqResponse(ApiChannelId Channel, bool Enabled, int SampleRate, IReadOnlyList<EqResponsePoint> Points);

/// <summary>EQ ranges and fixed frequencies, so a UI never hardcodes them.</summary>
/// <param name="ChannelIds">Channels that have an EQ: game, chat, media, aux and mic.</param>
/// <param name="BandCount">Number of parametric bands.</param>
/// <param name="FrequencyMin">Lowest band frequency (Hz).</param>
/// <param name="FrequencyMax">Highest band frequency (Hz).</param>
/// <param name="GainMin">Lowest band gain (dB).</param>
/// <param name="GainMax">Highest band gain (dB).</param>
/// <param name="QMin">Lowest Q.</param>
/// <param name="QMax">Highest Q.</param>
/// <param name="ToneMin">Lowest preamp / bass boost / treble boost / voice clarity (dB).</param>
/// <param name="ToneMax">Highest preamp / bass boost / treble boost / voice clarity (dB).</param>
/// <param name="BassFrequency">Bass boost shelf frequency (Hz).</param>
/// <param name="TrebleFrequency">Treble boost shelf frequency (Hz).</param>
/// <param name="VoiceClarityFrequency">Voice clarity peak frequency (Hz).</param>
/// <param name="LimiterCeilingDb">Safety limiter ceiling (dBFS) of the channel EQ (the mic EQ has no limiter).</param>
/// <param name="PresetNameMaxLength">Maximum preset name length after trimming.</param>
/// <param name="ResponsePointsMax">Maximum points for GET /channels/{channelId}/eq/response.</param>
public sealed record EqRanges(IReadOnlyList<ApiChannelId> ChannelIds, int BandCount, double FrequencyMin, double FrequencyMax, double GainMin, double GainMax,
    double QMin, double QMax, double ToneMin, double ToneMax, double BassFrequency, double TrebleFrequency, double VoiceClarityFrequency,
    double LimiterCeilingDb, int PresetNameMaxLength, int ResponsePointsMax);

/// <summary>A Sonar config that was imported.</summary>
/// <param name="Preset">The resulting preset.</param>
/// <param name="Replaced">True if it replaced an earlier import of the same Sonar config.</param>
/// <param name="IgnoredFields">Sonar fields that exist in the config but were not imported (unsupported features such as virtual surround, reverb, smart volume, chat noise reduction, or unknown keys).</param>
/// <param name="Warnings">Values that had to be changed (clamped to range, unknown filter type).</param>
public sealed record SonarImportedPreset(Preset Preset, bool Replaced, IReadOnlyList<string> IgnoredFields, IReadOnlyList<string> Warnings);

/// <summary>A Sonar config that was not imported.</summary>
/// <param name="Name">Sonar config name.</param>
/// <param name="Role">Sonar role (configs.vad): 1 game, 2 chat, 3 mic, 4 media, 5 aux.</param>
/// <param name="Reason">Why it was skipped.</param>
public sealed record SonarSkippedConfig(string Name, int Role, string Reason);

/// <summary>Result of a Sonar import.</summary>
/// <param name="Source">Database that was read (a private read-only copy of it was opened, never the original).</param>
/// <param name="Imported">Imported presets.</param>
/// <param name="Skipped">Configs that were not imported, with reasons.</param>
/// <param name="BuiltInSkipped">Number of SteelSeries-shipped presets not imported because includeBuiltIn was false.</param>
public sealed record SonarImportReport(string Source, IReadOnlyList<SonarImportedPreset> Imported, IReadOnlyList<SonarSkippedConfig> Skipped, int BuiltInSkipped);

// ---------- requests ----------

/// <summary>Partial update of one band, addressed by index.</summary>
/// <param name="Index">Band index, 0..limits.eq.bandCount-1.</param>
/// <param name="Enabled">Band on/off.</param>
/// <param name="Type">Filter shape.</param>
/// <param name="Frequency">Hz.</param>
/// <param name="Gain">dB.</param>
/// <param name="Q">Q.</param>
public sealed record EqBandUpdate([property: Required, Range(0, 9)] int? Index, bool? Enabled, EqBandType? Type,
    [property: Range(20, 20000)] double? Frequency, [property: Range(-12, 12)] double? Gain, [property: Range(0.1, 10)] double? Q) : IApiRequest;

/// <summary>Partial EQ update. Omitted or null properties are unchanged; all changes apply atomically. Out-of-range values return 400.</summary>
/// <param name="Enabled">Global EQ switch.</param>
/// <param name="Preamp">dB.</param>
/// <param name="BassBoost">dB.</param>
/// <param name="TrebleBoost">dB.</param>
/// <param name="VoiceClarity">dB.</param>
/// <param name="Limiter">Safety limiter on/off. Must not be true for the mic EQ or a mic preset (400): the mic chain has its own limiter.</param>
/// <param name="Bands">Bands to change, each addressed by index (any subset, each index at most once).</param>
public sealed record EqUpdate(bool? Enabled, [property: Range(-12, 12)] double? Preamp, [property: Range(-12, 12)] double? BassBoost,
    [property: Range(-12, 12)] double? TrebleBoost, [property: Range(-12, 12)] double? VoiceClarity, bool? Limiter,
    IReadOnlyList<EqBandUpdate>? Bands) : IApiRequest;

/// <summary>Apply a preset to a channel (PUT). The preset must be of the channel's category (mic presets on the mic only), else 409.</summary>
/// <param name="PresetId">Preset id from GET /api/v1/presets.</param>
public sealed record PresetSelection([property: Required] string? PresetId) : IApiRequest;

/// <summary>Create a user preset (POST). Give eq (applied on top of Flat) or fromChannel (copies that channel's current EQ and links the
/// channel to the new preset), not both. The category follows channel, or fromChannel when channel is omitted: mic makes a mic preset.</summary>
/// <param name="Name">Display name (required, max limits.eq.presetNameMaxLength after trimming).</param>
/// <param name="Channel">Channel hint (game, chat, media, aux), mic for a mic preset, or omit for any app channel. Must be of the same
/// category as fromChannel.</param>
/// <param name="Eq">Values, as changes to Flat.</param>
/// <param name="FromChannel">Copy the current EQ of this channel.</param>
public sealed record PresetCreate([property: Required, MaxLength(40)] string? Name, ApiChannelId? Channel, EqUpdate? Eq, ApiChannelId? FromChannel) : IApiRequest;

/// <summary>Partial preset update (PATCH). Built-in presets cannot be changed (409). The category cannot change (400).</summary>
/// <param name="Name">New name.</param>
/// <param name="Channel">New channel hint (channel presets: game, chat, media or aux; mic presets: only mic).</param>
/// <param name="ClearChannel">True to make a channel preset apply to any app channel (channel = null). Not allowed for mic presets.</param>
/// <param name="Eq">Changes to the preset's values.</param>
public sealed record PresetUpdate([property: MaxLength(40)] string? Name, ApiChannelId? Channel, bool? ClearChannel, EqUpdate? Eq) : IApiRequest;

/// <summary>Sonar import options (POST).</summary>
/// <param name="IncludeBuiltIn">Also import the presets SteelSeries ships with Sonar (several hundred). Default false: only your own configs.</param>
public sealed record SonarImportRequest(bool? IncludeBuiltIn) : IApiRequest;
