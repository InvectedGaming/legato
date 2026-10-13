using System.Text.Json;
using System.Text.Json.Nodes;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>
/// The committed api/openapi.json and api/events.schema.json must equal what the code generates, merged with
/// api/openapi.overlay.json: the contract parts only the Rust implementation serves (effect chains, gated on
/// capabilities.effectChains). This .NET app serves its own generated document without them.
/// After an intentional contract change, regenerate them with:
///   $env:AUDIOMIXER_UPDATE_SPEC = "1"; dotnet test --filter SpecDriftTests; Remove-Item Env:AUDIOMIXER_UPDATE_SPEC
/// </summary>
public class SpecDriftTests
{
    private static bool Update => Environment.GetEnvironmentVariable("AUDIOMIXER_UPDATE_SPEC") == "1";

    private static string Pretty(JsonNode node) =>
        node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";

    private static string Pretty(string json) => Pretty(JsonNode.Parse(json)!);

    private static JsonObject Overlay()
    {
        var o = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "api", "openapi.overlay.json")))!.AsObject();
        foreach (var k in o.Select(kv => kv.Key).Where(k => k.StartsWith("x-", StringComparison.Ordinal)).ToList()) o.Remove(k);
        return o;
    }

    /// <summary>
    /// Merges <paramref name="overlay"/> into <paramref name="target"/>: objects merge recursively, arrays append the overlay
    /// items they do not contain yet, any other overlay value replaces the target's.
    /// </summary>
    internal static void Merge(JsonObject target, JsonObject overlay)
    {
        foreach (var (key, value) in overlay)
        {
            if (value is null) continue;
            switch (target[key], value)
            {
                case (JsonObject t, JsonObject o):
                    Merge(t, o);
                    break;
                case (JsonArray t, JsonArray o):
                    foreach (var item in o)
                        if (!t.Any(x => JsonNode.DeepEquals(x, item)))
                            t.Add(item?.DeepClone());
                    break;
                default:
                    target[key] = value.DeepClone();
                    break;
            }
        }
    }

    private static async Task<(string openApi, string events)> Generated()
    {
        using var host = new ApiTestHost();
        var doc = JsonNode.Parse(await host.Client().GetStringAsync("/api/v1/openapi.json"))!.AsObject();
        Merge(doc, Overlay());
        var openApi = Pretty(doc);
        // The events schema is built from the merged components; its event list is ServerEvent's (the .NET catalog plus the
        // overlay's events, in that order).
        var events = JsonNode.Parse(AudioMixer.App.Api.EventsSchema.Build(openApi))!.AsObject();
        events["oneOf"] = new JsonArray(doc["components"]!["schemas"]!["ServerEvent"]!["oneOf"]!.AsArray()
            .Select(r => (JsonNode)new JsonObject { ["$ref"] = r!["$ref"]!.GetValue<string>().Replace("#/components/schemas/", "#/$defs/") })
            .ToArray());
        return (openApi, Pretty(events));
    }

    private static void Check(string generated, string relative)
    {
        var path = Path.Combine(RepoRoot(), relative);
        if (Update)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, generated);
            return;
        }
        Assert.True(File.Exists(path), $"{relative} is missing. Set AUDIOMIXER_UPDATE_SPEC=1 and run the tests to create it.");
        var committed = Pretty(File.ReadAllText(path));
        Assert.True(committed == generated,
            $"{relative} differs from the generated contract. If the change is intended, set AUDIOMIXER_UPDATE_SPEC=1, rerun, and commit.");
    }

    [Fact]
    public async Task Committed_openapi_matches_generated() => Check((await Generated()).openApi, Path.Combine("api", "openapi.json"));

    [Fact]
    public async Task Committed_events_schema_matches_generated() => Check((await Generated()).events, Path.Combine("api", "events.schema.json"));

    [Fact]
    public async Task The_served_documents_are_the_dotnet_part_only()
    {
        using var host = new ApiTestHost();
        var doc = JsonNode.Parse(await host.Client().GetStringAsync("/api/v1/openapi.json"))!;
        Assert.Null(doc["paths"]!["/api/v1/effects"]);
        Assert.NotNull(doc["components"]!["schemas"]!["Capabilities"]!["properties"]!["effectChains"]);
        var events = await host.Client().GetStringAsync("/api/v1/events.schema.json");
        Assert.Null(JsonNode.Parse(events)!["$defs"]!["ChainUpdatedEvent"]);
    }

    [Fact]
    public void Merge_appends_array_items_and_merges_objects()
    {
        var t = JsonNode.Parse("""{ "a": { "x": 1, "e": ["p", "q"] }, "b": 2 }""")!.AsObject();
        Merge(t, JsonNode.Parse("""{ "a": { "y": 3, "e": ["q", "r"] }, "b": 5, "c": [1] }""")!.AsObject());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "a": { "x": 1, "e": ["p", "q", "r"], "y": 3 }, "b": 5, "c": [1] }"""), t));
    }

    [Fact]
    public async Task Every_operation_has_an_id_and_problem_responses_are_documented()
    {
        using var host = new ApiTestHost();
        var doc = JsonNode.Parse(await host.Client().GetStringAsync("/api/v1/openapi.json"))!;
        Assert.StartsWith("3.0", doc["openapi"]!.GetValue<string>());
        var ops = doc["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject().Select(o => (path: p.Key, method: o.Key, op: o.Value!))).ToList();
        Assert.True(ops.Count >= 20, $"Only {ops.Count} operations.");
        Assert.All(ops, o => Assert.False(string.IsNullOrEmpty(o.op["operationId"]?.GetValue<string>()), $"{o.method} {o.path} has no operationId"));
        Assert.All(ops, o => Assert.StartsWith("/api/v1/", o.path));
        var patch = doc["paths"]!["/api/v1/channels/{channelId}"]!["patch"]!;
        Assert.NotNull(patch["responses"]!["400"]!["content"]!["application/problem+json"]);
        // Event payloads are in the components so generated clients get their types.
        Assert.NotNull(doc["components"]!["schemas"]!["ServerEvent"]);
        Assert.NotNull(doc["components"]!["schemas"]!["Meters"]);
    }
}
