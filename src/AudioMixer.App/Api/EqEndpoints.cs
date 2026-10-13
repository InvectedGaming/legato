using AudioMixer.Engine;
using AudioMixer.Engine.Settings;

namespace AudioMixer.App.Api;

/// <summary>The /api/v1 EQ and preset routes (capabilities eq and presets).</summary>
public static class EqEndpoints
{
    public static void MapEq(RouteGroupBuilder api)
    {
        // ---------- per-channel EQ ----------
        api.MapGet("/eq", (StateTracker t) => TypedResults.Ok(t.Current.Eq))
            .WithName("listChannelEq").WithTags("EQ").WithSummary("EQ of every channel that has one (game, chat, media, aux, mic)");
        api.MapGet("/channels/{channelId}/eq", (string channelId, StateTracker t) => TypedResults.Ok(FindEq(t.Current, EqChannel(channelId))))
            .WithName("getChannelEq").WithTags("EQ").WithSummary("EQ of one channel")
            .ProducesProblem(404);
        api.MapPatch("/channels/{channelId}/eq", (string channelId, EqUpdate body, MixerService svc, StateTracker t) =>
            {
                var id = EqChannel(channelId);
                var v = new Validator();
                EqMapper.Validate(v, "", body, Category(id));
                v.ThrowIfAny();
                svc.UpdateEq(ApiMapper.ToEngine(id), values => EqMapper.Apply(values, body));
                return TypedResults.Ok(FindEq(t.Publish(), id));
            })
            .WithName("updateChannelEq").WithTags("EQ").WithSummary("Partially update a channel's EQ (switch, preamp, tone controls, limiter, bands by index)")
            .ProducesProblem(400).ProducesProblem(404);
        api.MapPut("/channels/{channelId}/eq/preset", (string channelId, PresetSelection body, MixerService svc, StateTracker t) =>
            {
                var id = EqChannel(channelId);
                var v = new Validator();
                if (string.IsNullOrWhiteSpace(body.PresetId)) v.Add("presetId", "Required.");
                v.ThrowIfAny();
                svc.ApplyPreset(ApiMapper.ToEngine(id), body.PresetId!);
                return TypedResults.Ok(FindEq(t.Publish(), id));
            })
            .WithName("applyChannelPreset").WithTags("EQ")
            .WithSummary("Apply a preset to a channel (copies its values; the channel then tracks 'modified'). Mic presets only on the mic, channel presets only on the others (409)")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);
        api.MapGet("/channels/{channelId}/eq/response", (string channelId, int? points, MixerService svc) =>
            {
                var id = EqChannel(channelId);
                var n = points ?? EqMapper.ResponsePointsDefault;
                var v = new Validator();
                v.Range("points", n, 2, EqMapper.ResponsePointsMax);
                v.ThrowIfAny();
                return TypedResults.Ok(EqMapper.Response(svc.GetEq(ApiMapper.ToEngine(id)), n));
            })
            .WithName("getChannelEqResponse").WithTags("EQ")
            .WithSummary("Magnitude response of a channel's EQ (dB vs Hz, log-spaced), so a UI can draw the curve without DSP code")
            .ProducesProblem(400).ProducesProblem(404);

        // ---------- presets ----------
        api.MapGet("/presets", (string? channel, StateTracker t) =>
            {
                var all = t.Current.Presets;
                if (channel is null) return TypedResults.Ok(all);
                var id = ParseEqChannelQuery(channel);
                var category = EqMapper.ToApi(Category(id));
                return TypedResults.Ok((IReadOnlyList<Preset>)all.Where(p => p.Category == category && (p.Channel is null || p.Channel == id)).ToList());
            })
            .WithName("listPresets").WithTags("Presets")
            .WithSummary("All presets: built-in first, then user and imported ones. ?channel=game lists the ones that can be applied to that channel and are meant for it or for any channel; ?channel=mic lists the mic presets")
            .ProducesProblem(400);
        api.MapGet("/presets/{presetId}", (string presetId, StateTracker t) => TypedResults.Ok(FindPreset(t.Current, presetId)))
            .WithName("getPreset").WithTags("Presets").WithSummary("One preset")
            .ProducesProblem(404);
        api.MapPost("/presets", (PresetCreate body, MixerService svc, StateTracker t) =>
            {
                var v = new Validator();
                if (string.IsNullOrWhiteSpace(body.Name)) v.Add("name", "Required.");
                v.Name("name", body.Name, EqLimits.PresetNameMaxLength);
                CheckEqChannel(v, "channel", body.Channel);
                CheckEqChannel(v, "fromChannel", body.FromChannel);
                if (body.Eq is not null && body.FromChannel is not null) v.Add("fromChannel", "Give eq or fromChannel, not both.");
                if (body is { Channel: { } hint, FromChannel: { } from } && Category(hint) != Category(from))
                    v.Add("channel", "channel and fromChannel must both be mic, or both app channels (mic and channel presets are separate).");
                var category = body.Channel is { } ch ? Category(ch) : body.FromChannel is { } fch ? Category(fch) : EqPresetCategory.Channel;
                EqMapper.Validate(v, "eq.", body.Eq, category);
                v.ThrowIfAny();
                EqValues? values = null;
                if (body.FromChannel is null)
                {
                    values = EqValues.Flat(category);
                    EqMapper.Apply(values, body.Eq);
                }
                var p = svc.CreatePreset(body.Name!, body.Channel is { } c ? ApiMapper.ToEngine(c) : null, values,
                    body.FromChannel is { } fc ? ApiMapper.ToEngine(fc) : null);
                return TypedResults.Ok(FindPreset(t.Publish(), p.Id));
            })
            .WithName("createPreset").WithTags("Presets")
            .WithSummary("Create a user preset from values or from a channel's current EQ (channel or fromChannel mic makes a mic preset)")
            .ProducesProblem(400).ProducesProblem(409);
        api.MapPatch("/presets/{presetId}", (string presetId, PresetUpdate body, MixerService svc, StateTracker t) =>
            {
                var v = new Validator();
                if (body.Name is not null && string.IsNullOrWhiteSpace(body.Name)) v.Add("name", "Must not be empty.");
                v.Name("name", body.Name, EqLimits.PresetNameMaxLength);
                CheckEqChannel(v, "channel", body.Channel);
                if (body.Channel is not null && body.ClearChannel == true) v.Add("clearChannel", "Give channel or clearChannel, not both.");
                var category = svc.GetPreset(presetId).Category; // 404 for an unknown preset
                if (body.Channel is { } nc && Category(nc) != category)
                    v.Add("channel", category == EqPresetCategory.Mic
                        ? "A mic preset's channel is always mic."
                        : "A channel preset cannot become a mic preset; create a mic preset instead.");
                if (body.ClearChannel == true && category == EqPresetCategory.Mic) v.Add("clearChannel", "A mic preset's channel is always mic.");
                EqMapper.Validate(v, "eq.", body.Eq, category);
                v.ThrowIfAny();
                EqValues? values = null;
                if (body.Eq is not null)
                {
                    values = svc.GetPreset(presetId).Values;
                    EqMapper.Apply(values, body.Eq);
                }
                var setChannel = body.Channel is not null || body.ClearChannel == true;
                svc.UpdatePreset(presetId, body.Name, setChannel, body.Channel is { } c ? ApiMapper.ToEngine(c) : null, values);
                return TypedResults.Ok(FindPreset(t.Publish(), presetId));
            })
            .WithName("updatePreset").WithTags("Presets").WithSummary("Partially update a user or imported preset (built-in presets: 409)")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);
        api.MapDelete("/presets/{presetId}", (string presetId, MixerService svc, StateTracker t) =>
            {
                svc.DeletePreset(presetId);
                return TypedResults.Ok(t.Publish().Presets);
            })
            .WithName("deletePreset").WithTags("Presets")
            .WithSummary("Delete a user or imported preset; returns the remaining presets. Channels using it keep their values (built-in presets: 409)")
            .ProducesProblem(404).ProducesProblem(409);
        api.MapPost("/presets/import/sonar", (SonarImportRequest? body, MixerService svc, StateTracker t) =>
            {
                var result = svc.ImportSonar(body?.IncludeBuiltIn ?? false);
                t.Publish();
                return TypedResults.Ok(EqMapper.Report(result));
            })
            .WithName("importSonarPresets").WithTags("Presets")
            .WithSummary("Import SteelSeries Sonar EQ configs as presets, mic configs as mic presets (reads a private copy of Sonar's database; never writes to it)")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);
    }

    /// <summary>Path channel that has an EQ (game, chat, media, aux, mic). Unknown ids return 404.</summary>
    private static ApiChannelId EqChannel(string id)
    {
        if (!ApiMapper.TryParseChannel(id, out var c)) throw ApiException.NotFound($"Unknown channel '{id}'.");
        if (!EqLimits.HasEq(ApiMapper.ToEngine(c))) throw ApiException.NotFound($"Channel '{id}' has no EQ.");
        return c;
    }

    private static ApiChannelId ParseEqChannelQuery(string id)
    {
        // An unknown value of an enum-typed query parameter is a malformed request (bad_request), like an unknown enum string in a body.
        if (ApiMapper.TryParseChannel(id, out var c) && EqLimits.HasEq(ApiMapper.ToEngine(c))) return c;
        throw ApiException.BadRequest($"Unknown channel '{id}': must be game, chat, media, aux or mic.");
    }

    private static void CheckEqChannel(Validator v, string field, ApiChannelId? id)
    {
        if (id is { } c && !EqLimits.HasEq(ApiMapper.ToEngine(c))) v.Add(field, "Must be game, chat, media, aux or mic.");
    }

    private static EqPresetCategory Category(ApiChannelId id) => EqLimits.CategoryFor(ApiMapper.ToEngine(id));

    private static ChannelEq FindEq(State s, ApiChannelId id) => s.Eq.First(e => e.Channel == id);

    private static Preset FindPreset(State s, string id) =>
        s.Presets.FirstOrDefault(p => p.Id == id) ?? throw ApiException.NotFound($"Unknown preset '{id}'.");
}
