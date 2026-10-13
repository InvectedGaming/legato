using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AudioMixer.Engine;
using AudioMixer.Engine.Settings;

namespace AudioMixer.App.Api;

/// <summary>The /api/v1 routes. Handlers validate, call <see cref="MixerService"/>, and return the updated resource.</summary>
public static class ApiEndpoints
{
    public const string Prefix = "/api/v1";
    public const string VersionHeader = "X-State-Version";

    public static void MapApiV1(this WebApplication app)
    {
        var api = app.MapGroup(Prefix);
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            var tracker = ctx.HttpContext.RequestServices.GetRequiredService<StateTracker>();
            ctx.HttpContext.Response.Headers[VersionHeader] = tracker.Version.ToString();
            return result;
        });

        // ---------- meta ----------
        api.MapGet("/version", (AudioMixer.Engine.DeviceNames.DeviceRenameService rename, MixerService mixer) =>
                TypedResults.Ok(ApiMapper.Version(MixerHost.MeterRateHz, rename.Status.Available, rename.Status.Error, mixer.RoutingSimulated)))
            .WithName("getVersion").WithTags("Meta").WithSummary("API version, capabilities and limits");
        api.MapGet("/health", (StateTracker t) => TypedResults.Ok(t.Health()))
            .WithName("getHealth").WithTags("Meta").WithSummary("Health summary (always 200, no token needed; check status, which is down when the engine is down)");
        api.MapGet("/state", (StateTracker t) => TypedResults.Ok(t.RefreshSessions())) // sessions are only polled while WebSocket clients exist, so refresh once here
            .WithName("getState").WithTags("State").WithSummary("Full state snapshot");
        api.MapGet("/engine", (StateTracker t) => TypedResults.Ok(t.Current.Engine))
            .WithName("getEngine").WithTags("Engine").WithSummary("Engine and stream status");

        // ---------- channels ----------
        api.MapGet("/channels", (StateTracker t) => TypedResults.Ok(t.Current.Channels))
            .WithName("listChannels").WithTags("Channels").WithSummary("All input channels");
        api.MapGet("/channels/{channelId}", (string channelId, StateTracker t) => TypedResults.Ok(FindChannel(t.Current, ParseChannel(channelId))))
            .WithName("getChannel").WithTags("Channels").WithSummary("One input channel")
            .ProducesProblem(404);
        api.MapPatch("/channels/{channelId}", (string channelId, ChannelUpdate body, MixerService svc, StateTracker t) =>
            {
                var id = ParseChannel(channelId);
                var v = new Validator();
                v.Name("name", body.Name, MixerService.MaxNameLength);
                CheckFader(v, "main", body.Main);
                CheckFader(v, "monitoring", body.Monitoring);
                CheckFader(v, "streaming", body.Streaming);
                if (body.Main is not null && id != ApiChannelId.Mic) v.Add("main", "Only the mic channel has a main fader.");
                v.ThrowIfAny();
                svc.UpdateChannel(ApiMapper.ToEngine(id), body.Name, Change(body.Main), Change(body.Monitoring), Change(body.Streaming));
                return TypedResults.Ok(FindChannel(t.Publish(), id));
            })
            .WithName("updateChannel").WithTags("Channels").WithSummary("Partially update a channel (name, faders)")
            .ProducesProblem(400).ProducesProblem(404);

        // ---------- mic processing ----------
        api.MapMicProcessing();

        // ---------- master ----------
        api.MapGet("/master", (StateTracker t) => TypedResults.Ok(t.Current.Master))
            .WithName("getMaster").WithTags("Master").WithSummary("Master sections of both mixes");
        api.MapPatch("/master", (MasterUpdate body, MixerService svc, StateTracker t) =>
            {
                var v = new Validator();
                if (body.Monitoring?.Name is not null) v.Add("monitoring.name", "The monitoring mix cannot be renamed.");
                v.Range("monitoring.volume", body.Monitoring?.Volume, 0, 100);
                v.Range("streaming.volume", body.Streaming?.Volume, 0, 100);
                v.Name("streaming.name", body.Streaming?.Name, MixerService.MaxNameLength);
                v.ThrowIfAny();
                svc.UpdateMaster(MasterChange(body.Monitoring), MasterChange(body.Streaming), body.Streaming?.Name);
                return TypedResults.Ok(t.Publish().Master);
            })
            .WithName("updateMaster").WithTags("Master").WithSummary("Partially update master faders / streaming mix name")
            .ProducesProblem(400);

        // ---------- chatmix ----------
        api.MapGet("/chatmix", (StateTracker t) => TypedResults.Ok(t.Current.ChatMix))
            .WithName("getChatMix").WithTags("ChatMix").WithSummary("ChatMix balance");
        api.MapPut("/chatmix", (ChatMixUpdate body, MixerService svc, StateTracker t) =>
            {
                var v = new Validator();
                v.Range("balance", body.Balance, -1, 1);
                if (body.Balance is null && body.Left is null && body.Right is null)
                    v.Add("balance", "Send balance, left or right.");
                foreach (var (field, id) in new[] { ("left", body.Left), ("right", body.Right) })
                    if (id == ApiChannelId.Mic) v.Add(field, "Must be game, chat, media or aux.");
                v.ThrowIfAny();
                var cur = t.Current.ChatMix;
                if ((body.Left ?? cur.Left) == (body.Right ?? cur.Right))
                    v.Add(body.Right is not null ? "right" : "left", "Left and right must be different channels.");
                v.ThrowIfAny();
                svc.SetChatMix(body.Balance,
                    body.Left is { } l ? ApiMapper.ToEngine(l) : null,
                    body.Right is { } r ? ApiMapper.ToEngine(r) : null);
                return TypedResults.Ok(t.Publish().ChatMix);
            })
            .WithName("setChatMix").WithTags("ChatMix").WithSummary("Set the ChatMix balance and/or the channel pair")
            .ProducesProblem(400);

        // ---------- devices ----------
        api.MapGet("/devices", (StateTracker t) => TypedResults.Ok(t.Current.Devices))
            .WithName("getDevices").WithTags("Devices").WithSummary("Real output/input devices and the selection");
        api.MapPut("/devices/output", (DeviceSelection body, MixerService svc, StateTracker t) =>
            {
                RequireId(body);
                svc.SetOutputDevice(body.Id!);
                return TypedResults.Ok(t.Publish().Devices);
            })
            .WithName("selectOutputDevice").WithTags("Devices").WithSummary("Select the monitoring output device")
            .ProducesProblem(400).ProducesProblem(404);
        api.MapPut("/devices/input", (DeviceSelection body, MixerService svc, StateTracker t) =>
            {
                RequireId(body);
                svc.SetMicDevice(body.Id!);
                return TypedResults.Ok(t.Publish().Devices);
            })
            .WithName("selectInputDevice").WithTags("Devices").WithSummary("Select the microphone")
            .ProducesProblem(400).ProducesProblem(404);
        api.MapPost("/devices/refresh", (MixerService svc, StateTracker t) =>
            {
                svc.RefreshDevices();
                return TypedResults.Ok(t.Publish().Devices);
            })
            .WithName("refreshDevices").WithTags("Devices").WithSummary("Re-enumerate Windows devices now");

        // ---------- sessions / routing ----------
        api.MapGet("/sessions", (StateTracker t) => TypedResults.Ok(t.RefreshSessions().Sessions))
            .WithName("listSessions").WithTags("Sessions").WithSummary("Apps with audio sessions (re-enumerated on each call)");
        api.MapGet("/sessions/{pid}", (uint pid, StateTracker t) => TypedResults.Ok(FindSession(t.RefreshSessions(), pid)))
            .WithName("getSession").WithTags("Sessions").WithSummary("One app session")
            .ProducesProblem(400).ProducesProblem(404);
        api.MapPut("/sessions/{pid}/route", (uint pid, RouteUpdate body, MixerService svc, StateTracker t) =>
            {
                var v = new Validator();
                v.Required("channel", body.Channel);
                if (body.Channel == ApiChannelId.Mic) v.Add("channel", "Apps can only be routed to game, chat, media or aux.");
                v.ThrowIfAny();
                svc.AssignApp(pid, ApiMapper.ToEngine(body.Channel!.Value));
                return TypedResults.Ok(FindSession(t.RefreshSessions(), pid));
            })
            .WithName("routeSession").WithTags("Sessions").WithSummary("Route an app to a channel (persists in Windows per app)")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);
        api.MapDelete("/sessions/{pid}/route", (uint pid, MixerService svc, StateTracker t) =>
            {
                svc.AssignApp(pid, null);
                return TypedResults.Ok(FindSession(t.RefreshSessions(), pid));
            })
            .WithName("resetSessionRoute").WithTags("Sessions").WithSummary("Put an app back on the Windows default output")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);
        api.MapPost("/sessions/reset-routes", (MixerService svc, StateTracker t) =>
            {
                svc.ResetAllApps();
                return TypedResults.Ok(t.RefreshSessions().Sessions);
            })
            .WithName("resetAllSessionRoutes").WithTags("Sessions")
            .WithSummary("Clear EVERY per-app output device in Windows (including ones set outside the mixer)")
            .ProducesProblem(503);

        // ---------- settings ----------
        api.MapGet("/settings", (MixerService svc) => TypedResults.Ok(ApiMapper.Settings(svc.SettingsPath, svc.GetSettingsCopy())))
            .WithName("getSettings").WithTags("Settings").WithSummary("Export the settings document");
        api.MapPut("/settings", (SettingsRestore body, MixerService svc, StateTracker t) =>
            {
                // Missing or null: a missing field (validation_failed). Any other non-object: a wrong JSON type (bad_request).
                if (body.Document is not { } d || d.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    throw new ApiException(400, ProblemCodes.ValidationFailed, "One or more fields are invalid.",
                        new Dictionary<string, string[]> { ["document"] = ["Required."] });
                if (d.ValueKind != JsonValueKind.Object) throw ApiException.BadRequest("document must be a JSON object.");
                var doc = d;
                MixerSettings parsed;
                try { parsed = SettingsStore.Deserialize(doc.GetRawText()); }
                catch (JsonException ex) { throw ApiException.BadRequest("Invalid settings document: " + ex.Message); }
                svc.ReplaceSettings(parsed);
                t.Publish();
                return TypedResults.Ok(ApiMapper.Settings(svc.SettingsPath, svc.GetSettingsCopy()));
            })
            .WithName("restoreSettings").WithTags("Settings").WithSummary("Replace all settings with a previously exported document")
            .ProducesProblem(400);

        // ---------- EQ and presets (EqEndpoints.cs) ----------
        EqEndpoints.MapEq(api);
        // ---------- Windows device names (rename helper) ----------
        api.MapDeviceRename();

        // ---------- events ----------
        app.Map(Prefix + "/events", EventsEndpoint).ExcludeFromDescription();
    }

    private static ApiChannelId ParseChannel(string id) =>
        ApiMapper.TryParseChannel(id, out var c) ? c : throw ApiException.NotFound($"Unknown channel '{id}'.");

    private static Channel FindChannel(State s, ApiChannelId id) => s.Channels.First(c => c.Id == id);

    private static AppSession FindSession(State s, uint pid) =>
        s.Sessions.FirstOrDefault(a => a.Pid == pid) ?? throw ApiException.NotFound($"No audio session for process {pid}.");

    private static void CheckFader(Validator v, string field, FaderUpdate? f) => v.Range(field + ".volume", f?.Volume, 0, 100);

    private static FaderChange? Change(FaderUpdate? f) => f is null ? null : new FaderChange(f.Volume, f.Muted);

    private static FaderChange? MasterChange(MasterMixUpdate? m) =>
        m is null || (m.Volume is null && m.Muted is null) ? null : new FaderChange(m.Volume, m.Muted);

    private static void RequireId(DeviceSelection body)
    {
        var v = new Validator();
        if (string.IsNullOrWhiteSpace(body.Id)) v.Add("id", "Required.");
        v.ThrowIfAny();
    }

    /// <summary>
    /// WebSocket event stream. Query: meters=false disables meter frames. Sends a snapshot, then deltas.
    /// Client messages are ignored. Close code 1013 (try again later) = the client fell behind; reconnect.
    /// </summary>
    private static async Task EventsEndpoint(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            await ProblemWriter.WriteAsync(ctx, 400, ProblemCodes.BadRequest, "WebSocket upgrade required.");
            return;
        }
        var tracker = ctx.RequestServices.GetRequiredService<StateTracker>();
        var meters = !string.Equals(ctx.Request.Query["meters"], "false", StringComparison.OrdinalIgnoreCase);
        // Echo the marker subprotocol when the browser used it to carry the token (never echo the token itself).
        var offered = ctx.WebSockets.WebSocketRequestedProtocols.Contains(ApiToken.WebSocketProtocol);
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { SubProtocol = offered ? ApiToken.WebSocketProtocol : null });
        tracker.RefreshSessions(); // one-off refresh so the snapshot has current sessions; polling runs only while clients are subscribed
        var sub = tracker.Subscribe(meters);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var receive = DrainIncoming(ws, cts);
        try
        {
            await foreach (var frame in sub.Queue.Reader.ReadAllAsync(cts.Token))
                await ws.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, cts.Token);
            // Reader completed without overflow: server shutting down.
            await CloseQuietly(ws, WebSocketCloseStatus.EndpointUnavailable, "Server stopping");
        }
        catch (SubscriberOverflowException)
        {
            await CloseQuietly(ws, (WebSocketCloseStatus)1013, "Fell behind; reconnect");
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            tracker.Unsubscribe(sub);
            cts.Cancel();
            try { await receive; } catch { }
        }
    }

    private static async Task DrainIncoming(WebSocket ws, CancellationTokenSource cts)
    {
        var buf = new byte[1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await CloseQuietly(ws, WebSocketCloseStatus.NormalClosure, "");
                    break;
                }
            }
        }
        catch { }
        finally
        {
            cts.Cancel();
        }
    }

    private static async Task CloseQuietly(WebSocket ws, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(status, reason, CancellationToken.None);
        }
        catch { }
    }
}
