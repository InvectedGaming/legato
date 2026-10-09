using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi.Extensions;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace AudioMixer.App.Api;

/// <summary>
/// Builds api/events.schema.json (JSON Schema 2020-12) from the OpenAPI components, so REST and WebSocket share one set of types.
/// Conversion: nullable:true becomes a "null" type alternative; component refs become $defs refs; the discriminator is dropped.
/// </summary>
public static class EventsSchema
{
    public static string OpenApiJson(ISwaggerProvider provider)
    {
        var doc = provider.GetSwagger(OpenApiSetup.DocumentName);
        return doc.SerializeAsJson(OpenApiSpecVersion.OpenApi3_0);
    }

    public static string Build(string openApiJson)
    {
        var openApi = JsonNode.Parse(openApiJson)!;
        var schemas = openApi["components"]!["schemas"]!.AsObject();
        var defs = new JsonObject();
        foreach (var (name, schema) in schemas) defs[name] = Convert(schema!.DeepClone());

        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://audiomixer.local/api/v1/events.schema.json",
            ["title"] = "audiomixer WebSocket events (/api/v1/events)",
            ["description"] = "Every frame the server sends is one JSON object matching exactly one of these event schemas. " +
                              "Generated from api/openapi.json; do not edit by hand.",
            ["oneOf"] = new JsonArray(ApiEvents.Catalog.Select(e => (JsonNode)new JsonObject { ["$ref"] = "#/$defs/" + e.SchemaName }).ToArray()),
            ["$defs"] = defs,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static JsonNode Convert(JsonNode node)
    {
        switch (node)
        {
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                    if (arr[i] is { } item) arr[i] = Convert(item.DeepClone());
                return arr;
            case JsonObject obj:
            {
                obj.Remove("discriminator");
                if (obj["$ref"] is JsonValue r)
                    obj["$ref"] = r.GetValue<string>().Replace("#/components/schemas/", "#/$defs/", StringComparison.Ordinal);
                var nullable = obj["nullable"] is JsonValue n && n.GetValue<bool>();
                obj.Remove("nullable");
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                    if (obj[key] is { } child && child is JsonObject or JsonArray)
                        obj[key] = Convert(child.DeepClone());
                if (!nullable) return obj;
                if (obj["type"] is JsonValue t)
                {
                    obj["type"] = new JsonArray(t.GetValue<string>(), "null");
                    if (obj["enum"] is JsonArray en) en.Add(null);
                    return obj;
                }
                // Nullable $ref/allOf/oneOf: wrap.
                return new JsonObject { ["anyOf"] = new JsonArray(obj, new JsonObject { ["type"] = "null" }) };
            }
            default:
                return node;
        }
    }
}
