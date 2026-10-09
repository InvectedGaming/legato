using System.Reflection;
using System.Text.Json;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace AudioMixer.App.Api;

/// <summary>OpenAPI 3 generation (Swashbuckle). The document is served at /api/v1/openapi.json; a copy is committed at api/openapi.json.</summary>
public static class OpenApiSetup
{
    public const string DocumentName = "v1";

    public static void AddApiDocs(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc(DocumentName, new OpenApiInfo
            {
                Title = "audiomixer API",
                Version = ApiMapper.ApiVersion,
                Description = "Local control API for the audiomixer engine. Bound to 127.0.0.1 only. " +
                              "Real-time updates: WebSocket at /api/v1/events (see docs/API.md and api/events.schema.json).",
            });
            var xml = Path.Combine(AppContext.BaseDirectory, Assembly.GetExecutingAssembly().GetName().Name + ".xml");
            if (File.Exists(xml)) c.IncludeXmlComments(xml);
            c.SupportNonNullableReferenceTypes();
            c.UseAllOfToExtendReferenceSchemas(); // lets nullable references carry "nullable: true"
            c.CustomSchemaIds(t => t == typeof(ApiChannelId) ? "ChannelId" : t.Name);
            c.MapType<JsonElement>(() => new OpenApiSchema { Type = "object", Description = "Any JSON object.", AdditionalPropertiesAllowed = true });
            c.MapType<uint>(() => new OpenApiSchema { Type = "integer", Format = "int64", Minimum = 0, Maximum = uint.MaxValue });
            c.SchemaFilter<ResponseRequiredSchemaFilter>();
            c.SchemaFilter<ProblemSchemaFilter>();
            c.OperationFilter<PathParameterFilter>();
            c.DocumentFilter<EventSchemasDocumentFilter>();
        });
    }

    /// <summary>RFC 7807 problem body as written by <see cref="ProblemWriter"/>.</summary>
    private static OpenApiSchema ProblemSchema() => new()
    {
        Type = "object",
        Description = "RFC 7807 problem details (application/problem+json).",
        Required = new SortedSet<string> { "code", "status", "title", "type" },
        AdditionalPropertiesAllowed = true,
        Properties = new Dictionary<string, OpenApiSchema>
        {
            ["type"] = new() { Type = "string", Description = "Always \"about:blank\"; use code instead." },
            ["title"] = new() { Type = "string", Description = "Short summary of the status." },
            ["status"] = new() { Type = "integer", Format = "int32", Description = "HTTP status code." },
            ["detail"] = new() { Type = "string", Nullable = true, Description = "Human-readable explanation." },
            ["instance"] = new() { Type = "string", Nullable = true, Description = "Request path." },
            ["code"] = new()
            {
                Type = "string",
                Description = "Stable machine-readable error code.",
                Enum = new[] { ProblemCodes.BadRequest, ProblemCodes.ValidationFailed, ProblemCodes.NotFound, ProblemCodes.MethodNotAllowed,
                    ProblemCodes.Conflict, ProblemCodes.UnsupportedMediaType, ProblemCodes.Forbidden, ProblemCodes.Unavailable, ProblemCodes.Internal }
                    .Select(c => (IOpenApiAny)new OpenApiString(c)).ToList(),
            },
            ["errors"] = new()
            {
                Type = "object",
                Description = "Only for code = validation_failed: field path (e.g. monitoring.volume) to messages.",
                AdditionalProperties = new OpenApiSchema { Type = "array", Items = new OpenApiSchema { Type = "string" } },
            },
        },
    };

    private sealed class ProblemSchemaFilter : ISchemaFilter
    {
        public void Apply(OpenApiSchema schema, SchemaFilterContext context)
        {
            if (context.Type != typeof(Microsoft.AspNetCore.Mvc.ProblemDetails)) return;
            var p = ProblemSchema();
            schema.Type = p.Type;
            schema.Description = p.Description;
            schema.Required = p.Required;
            schema.Properties = p.Properties;
            schema.AdditionalPropertiesAllowed = true;
            schema.AdditionalProperties = null;
        }
    }

    /// <summary>Response types: every property is required (nullable ones may be null). Request types: only [Required] ones.</summary>
    private sealed class ResponseRequiredSchemaFilter : ISchemaFilter
    {
        public void Apply(OpenApiSchema schema, SchemaFilterContext context)
        {
            var t = context.Type;
            if (schema.Properties is null || schema.Properties.Count == 0 || t.Namespace != typeof(State).Namespace) return;
            if (typeof(IApiRequest).IsAssignableFrom(t)) return;
            schema.Required = new SortedSet<string>(schema.Properties.Keys, StringComparer.Ordinal);
        }
    }

    private sealed class PathParameterFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            foreach (var p in operation.Parameters ?? [])
            {
                if (p.Name == "channelId")
                {
                    p.Description = "Channel id.";
                    p.Schema = new OpenApiSchema { Reference = new OpenApiReference { Type = ReferenceType.Schema, Id = "ChannelId" } };
                    context.SchemaGenerator.GenerateSchema(typeof(ApiChannelId), context.SchemaRepository);
                }
                else if (p.Name == "pid")
                {
                    p.Description = "Process id of the app (from GET /api/v1/sessions).";
                }
            }
        }
    }

    /// <summary>Adds the WebSocket event payloads and envelopes as components, so generated clients get their types.</summary>
    private sealed class EventSchemasDocumentFilter : IDocumentFilter
    {
        public void Apply(OpenApiDocument doc, DocumentFilterContext context)
        {
            var oneOf = new List<OpenApiSchema>();
            var mapping = new Dictionary<string, string>();
            foreach (var e in ApiEvents.Catalog)
            {
                var dataRef = context.SchemaGenerator.GenerateSchema(e.Data, context.SchemaRepository);
                var data = e.IsArray ? new OpenApiSchema { Type = "array", Items = dataRef } : dataRef;
                var envelope = new OpenApiSchema
                {
                    Type = "object",
                    Description = e.Description,
                    Required = new SortedSet<string> { "data", "type", "version" },
                    AdditionalPropertiesAllowed = false,
                    Properties = new Dictionary<string, OpenApiSchema>
                    {
                        ["type"] = new() { Type = "string", Enum = [new OpenApiString(e.Type)] },
                        ["version"] = new() { Type = "integer", Format = "int64", Description = e.BumpsVersion
                            ? "State version after this event (previous + 1)."
                            : "Current state version (not incremented by this event)." },
                        ["data"] = data,
                    },
                };
                context.SchemaRepository.Schemas[e.SchemaName] = envelope;
                var r = new OpenApiSchema { Reference = new OpenApiReference { Type = ReferenceType.Schema, Id = e.SchemaName } };
                oneOf.Add(r);
                mapping[e.Type] = "#/components/schemas/" + e.SchemaName;
            }
            context.SchemaRepository.Schemas["ServerEvent"] = new OpenApiSchema
            {
                Description = "Any message sent on the /api/v1/events WebSocket.",
                OneOf = oneOf,
                Discriminator = new OpenApiDiscriminator { PropertyName = "type", Mapping = mapping },
            };
        }
    }
}
