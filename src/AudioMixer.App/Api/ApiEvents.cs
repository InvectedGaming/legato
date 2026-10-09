using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMixer.App.Api;

/// <summary>One WebSocket frame: <c>{"type": ..., "version": ..., "data": ...}</c>.</summary>
public sealed record ApiEvent(string Type, long Version, object Data);

/// <summary>Event catalog: the single source for event names, payload types and docs (used by the server, the OpenAPI document and events.schema.json).</summary>
public static class ApiEvents
{
    public const string Snapshot = "snapshot";
    public const string ChannelUpdated = "channel.updated";
    public const string MasterUpdated = "master.updated";
    public const string ChatMixUpdated = "chatmix.updated";
    public const string DevicesChanged = "devices.changed";
    public const string SessionsChanged = "sessions.changed";
    public const string EngineStatus = "engine.status";
    public const string MicProcessingUpdated = "mic.processing.updated";
    public const string DevicesRenamed = "devices.renamed";
    public const string Meters = "meters";
    public const string EqUpdated = "eq.updated";
    public const string PresetsChanged = "presets.changed";

    /// <param name="Type">Event type string.</param>
    /// <param name="SchemaName">Name of the envelope schema (OpenAPI component / JSON Schema $defs).</param>
    /// <param name="Data">Payload type.</param>
    /// <param name="IsArray">True if data is an array of <paramref name="Data"/>.</param>
    /// <param name="BumpsVersion">True if the event increments the state version.</param>
    /// <param name="Description">Human description (goes into the schemas).</param>
    public sealed record Entry(string Type, string SchemaName, Type Data, bool IsArray, bool BumpsVersion, string Description);

    public static readonly IReadOnlyList<Entry> Catalog = new Entry[]
    {
        new(Snapshot, "SnapshotEvent", typeof(State), false, false,
            "Full state. Sent first on every connection. version = the state version it reflects."),
        new(ChannelUpdated, "ChannelUpdatedEvent", typeof(Channel), false, true,
            "One channel changed (faders, name, mapping or effective gain). Replace the channel with this id."),
        new(MasterUpdated, "MasterUpdatedEvent", typeof(Master), false, true, "Master faders, names or output changed. Replace master."),
        new(ChatMixUpdated, "ChatMixUpdatedEvent", typeof(ChatMix), false, true, "ChatMix changed. Replace chatMix."),
        new(DevicesChanged, "DevicesChangedEvent", typeof(Devices), false, true, "Device list or selection changed. Replace devices."),
        new(SessionsChanged, "SessionsChangedEvent", typeof(AppSession), true, true, "App sessions or their routing changed. Replace sessions."),
        new(EngineStatus, "EngineStatusEvent", typeof(Api.EngineStatus), false, true, "Engine/stream status changed. Replace engine."),
        new(MicProcessingUpdated, "MicProcessingUpdatedEvent", typeof(MicProcessing), false, true,
            "Mic processing settings or status changed. Replace micProcessing."),
        new(DevicesRenamed, "DevicesRenamedEvent", typeof(DeviceNames), false, true,
            "Windows names of the virtual cables or the rename helper status changed. Replace deviceNames. (Renamed endpoints also update channel.virtualDevice via channel.updated / master.updated.)"),
        new(Meters, "MetersEvent", typeof(Api.Meters), false, false,
            "Level meters, at most limits.meterRateHz per second. Not part of the state; version = current state version. Not sent while all levels stay at 0."),
        new(EqUpdated, "EqUpdatedEvent", typeof(ChannelEq), false, true,
            "One channel's EQ changed (values, preset link or modified flag). Replace the eq entry with this channel."),
        new(PresetsChanged, "PresetsChangedEvent", typeof(Preset), true, true, "A preset was created, changed, deleted or imported. Replace presets."),
    };
}

public static class ApiJson
{
    /// <summary>Wire format: camelCase properties, camelCase enum strings (no integers), nulls written, unknown request properties rejected.</summary>
    public static void Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        o.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        o.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping; // JSON is never embedded in HTML; keep names readable
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    }

    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(o);
        return o;
    }

    public static string Serialize(ApiEvent e) => JsonSerializer.Serialize(e, Options);
}
