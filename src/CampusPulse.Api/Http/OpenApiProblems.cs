using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi;

namespace CampusPulse.Api.Http;

/// <summary>Names the documented body of one error status of an endpoint, when it carries extension fields
/// (<see cref="OpenApiProblems.ProducesProblemWith"/>).</summary>
public sealed record ProblemSchemaMetadata(int Status, string Schema);

/// <summary>
/// Describes the error bodies in the contract (#79), so the clients generated from /openapi/v1.json get them typed:
/// <list type="bullet">
/// <item><c>ProblemType</c>: every <c>type</c> the API sends (<see cref="ProblemTypes"/>);</item>
/// <item><c>ProblemDetails</c>: what every problem has (type, title, status, requestId, traceId; detail when there is
/// one);</item>
/// <item>a schema per set of extension fields, on the responses that carry them (<see cref="ProducesProblemWith"/>);</item>
/// <item>the 400 <c>invalid-request</c> and 413 <c>body-too-large</c> that any operation with a body (or, for the 400, a
/// query parameter) can get; the 500 (an unexpected error) and 504 (the request timeout, every endpoint's) any can get;
/// and <c>Retry-After</c> on every 429.</item>
/// </list>
/// Documentation only: no response changes.
/// </summary>
public static class OpenApiProblems
{
    public const string ProblemDetails = "ProblemDetails";
    public const string ProblemType = "ProblemType";
    public const string EmailHintProblem = "EmailHintProblem";
    public const string AccountUsesAnotherEmailProblem = "AccountUsesAnotherEmailProblem";
    public const string WrongCodesProblem = "WrongCodesProblem";
    public const string WrongCode = "WrongCode";
    private const string ProblemJson = "application/problem+json";

    /// <summary>A ProblemDetails response of <paramref name="status"/> whose body is the documented
    /// <paramref name="schema"/> (one of this class's names) rather than the plain <c>ProblemDetails</c>.</summary>
    public static RouteHandlerBuilder ProducesProblemWith(this RouteHandlerBuilder builder, int status, string schema) =>
        builder.WithMetadata(new ProblemSchemaMetadata(status, schema)).ProducesProblem(status);

    public static OpenApiOptions AddProblemSchemas(this OpenApiOptions options)
    {
        options.AddOperationTransformer((operation, context, _) =>
        {
            operation.Responses ??= new OpenApiResponses();
            var responses = operation.Responses;
            if (operation.RequestBody is not null)
            {
                responses.TryAdd("400", ProblemResponse(400, context.Document));
                responses.TryAdd("413", ProblemResponse(413, context.Document));
            }
            else if (operation.Parameters?.Any(p => p.In == ParameterLocation.Query) == true)
            {
                responses.TryAdd("400", ProblemResponse(400, context.Document));
            }

            responses.TryAdd("500", ProblemResponse(500, context.Document));
            responses.TryAdd("504", ProblemResponse(504, context.Document));

            foreach (var documented in context.Description.ActionDescriptor.EndpointMetadata.OfType<ProblemSchemaMetadata>())
            {
                if (responses.TryGetValue(documented.Status.ToString(System.Globalization.CultureInfo.InvariantCulture), out var response)
                    && response.Content?.TryGetValue(ProblemJson, out var media) == true)
                {
                    media.Schema = new OpenApiSchemaReference(documented.Schema, context.Document);
                }
            }

            if (responses.TryGetValue("429", out var tooMany) && tooMany is OpenApiResponse limited)
            {
                limited.Headers ??= new Dictionary<string, IOpenApiHeader>();
                limited.Headers["Retry-After"] = new OpenApiHeader
                {
                    Description = "Seconds to wait before trying again.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                };
            }

            // In status order, so the added ones sit with the rest.
            var ordered = responses.OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
            responses.Clear();
            foreach (var (status, response) in ordered)
            {
                responses[status] = response;
            }

            return Task.CompletedTask;
        });

        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
            var schemas = document.Components.Schemas;
            schemas[ProblemType] = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Description = "A problem's type: the stable value a client switches on (the title and detail are for people). "
                    + "The RFC 9110 links are problems without a type of their own (read the title).\n\n"
                    + string.Join("\n", ProblemTypes.All.Select(t => $"- `{t.Type}` ({string.Join(", ", t.Statuses)}): {t.Meaning}")),
                Enum = [.. ProblemTypes.All.Select(t => (JsonNode)JsonValue.Create(t.Type)!)],
            };
            schemas[ProblemDetails] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "Every error body (RFC 9457). Extension fields of some responses are in the schemas built on this one.",
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["type"] = new OpenApiSchemaReference(ProblemType, document),
                    ["title"] = Text("What went wrong, for people."),
                    ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "The HTTP status." },
                    ["detail"] = Text("More about it, for people, when there is more to say."),
                    ["instance"] = Text("Not used."),
                    ["requestId"] = Text("The request's X-Request-Id: every log line of the request carries it. Put it in an error report. "
                        + "There whenever the request accepts JSON (any app does: fetch sends Accept: */*)."),
                    ["traceId"] = Text("The W3C trace id, for tracing tools. There when requestId is."),
                },
                // requestId and traceId are added by the problem writer, which steps aside for a request that doesn't
                // accept JSON: then ASP.NET writes the body without them.
                Required = new HashSet<string> { "type", "title", "status" },
            };
            schemas[EmailHintProblem] = Extended(document, "upt-previously-linked: the account the UPT account was unlinked from.",
                new Dictionary<string, IOpenApiSchema> { ["emailHint"] = EmailHint() }, ["emailHint"]);
            schemas[AccountUsesAnotherEmailProblem] = Extended(document,
                "account-uses-another-email: the account's email now, and whether it can also sign in with UPT.",
                new Dictionary<string, IOpenApiSchema>
                {
                    ["emailHint"] = EmailHint(),
                    ["uptLinked"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Boolean,
                        Description = "The account has UPT linked: offer \"or Continue with UPT\" too.",
                    },
                },
                ["emailHint", "uptLinked"]);
            schemas[WrongCode] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "A wrong code: burned or expired means only new codes help (start again); neither means it was mistyped.",
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["field"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = [JsonValue.Create("code")!, JsonValue.Create("currentCode")!],
                        Description = "The request field: code (the new address's) or currentCode (the current address's).",
                    },
                    ["burned"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "5 wrong tries." },
                    ["expired"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Boolean,
                        Description = "No code to match any more: it expired, was used, or none was sent.",
                    },
                },
                Required = new HashSet<string> { "field", "burned", "expired" },
            };
            schemas[WrongCodesProblem] = Extended(document,
                "The 400 of /me/email/change/verify: a wrong code (invalid-code, code-burned, invalid-current-code, "
                + "current-code-burned) lists every wrong one in wrongCodes; the other 400s have none.",
                new Dictionary<string, IOpenApiSchema>
                {
                    ["wrongCodes"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference(WrongCode, document) },
                },
                []);
            return Task.CompletedTask;
        });

        return options;
    }

    private static OpenApiResponse ProblemResponse(int status, OpenApiDocument? document) => new()
    {
        Description = ReasonPhrases.GetReasonPhrase(status),
        Content = new Dictionary<string, OpenApiMediaType>
        {
            [ProblemJson] = new() { Schema = new OpenApiSchemaReference(ProblemDetails, document) },
        },
    };

    /// <summary><c>ProblemDetails</c> plus <paramref name="properties"/>.</summary>
    private static OpenApiSchema Extended(OpenApiDocument document, string description, Dictionary<string, IOpenApiSchema> properties,
        HashSet<string> required)
    {
        IOpenApiSchema own = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = properties, Required = required };
        return new OpenApiSchema { Description = description, AllOf = [new OpenApiSchemaReference(ProblemDetails, document), own] };
    }

    private static OpenApiSchema EmailHint() => Text("The account's email, masked: s***@gmail.com.");

    private static OpenApiSchema Text(string description) => new() { Type = JsonSchemaType.String, Description = description };
}
