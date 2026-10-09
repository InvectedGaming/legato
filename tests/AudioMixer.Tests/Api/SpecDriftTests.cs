using System.Text.Json;
using System.Text.Json.Nodes;
using static AudioMixer.Tests.Api.ApiAssert;

namespace AudioMixer.Tests.Api;

/// <summary>
/// The committed api/openapi.json and api/events.schema.json must equal what the code generates.
/// After an intentional contract change, regenerate them with:
///   $env:AUDIOMIXER_UPDATE_SPEC = "1"; dotnet test --filter SpecDriftTests; Remove-Item Env:AUDIOMIXER_UPDATE_SPEC
/// </summary>
public class SpecDriftTests
{
    private static bool Update => Environment.GetEnvironmentVariable("AUDIOMIXER_UPDATE_SPEC") == "1";

    private static string Pretty(string json) =>
        JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";

    private static async Task Check(string url, string relative)
    {
        using var host = new ApiTestHost();
        var r = await host.Client().GetAsync(url);
        r.EnsureSuccessStatusCode();
        var generated = Pretty(await r.Content.ReadAsStringAsync());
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
    public Task Committed_openapi_matches_generated() => Check("/api/v1/openapi.json", Path.Combine("api", "openapi.json"));

    [Fact]
    public Task Committed_events_schema_matches_generated() => Check("/api/v1/events.schema.json", Path.Combine("api", "events.schema.json"));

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
