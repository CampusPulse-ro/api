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
    public const string LinkUptProblem = "LinkUptProblem";
    public const string UnlinkUptProblem = "UnlinkUptProblem";
    public const string WrongCode = "WrongCode";
    public const string CampusVirtualErrorProblem = "CampusVirtualErrorProblem";
    public const string CampusVirtualNotAllowedProblem = "CampusVirtualNotAllowedProblem";
    public const string CampusVirtualInvalidInputProblem = "CampusVirtualInvalidInputProblem";
    public const string CampusVirtualInputProblem = "CampusVirtualInputProblem";
    public const string CampusVirtualWriteRefusedProblem = "CampusVirtualWriteRefusedProblem";
    public const string CampusVirtualNoAccessProblem = "CampusVirtualNoAccessProblem";
    public const string CampusVirtualQuizProblem = "CampusVirtualQuizProblem";
    public const string ConversionProblem = "ConversionProblem";
    public const string CampusVirtualWatchProblem = "CampusVirtualWatchProblem";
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
            schemas[LinkUptProblem] = Extended(document, "The 409 of linking UPT: link-code-required has emailHint, the others have nothing more.",
                new Dictionary<string, IOpenApiSchema> { ["emailHint"] = Text("The address the code goes to (the account's email), masked.") }, []);
            schemas[UnlinkUptProblem] = Extended(document,
                "The 409 of unlinking UPT: unlink-code-required has emailHint, unlink-too-soon has availableAt, the others have neither.",
                new Dictionary<string, IOpenApiSchema>
                {
                    ["emailHint"] = Text("The address the code goes to (the one the account had before its email changed), masked: s***@gmail.com."),
                    ["availableAt"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Format = "date-time",
                        Description = "From when UPT can be unlinked.",
                    },
                },
                []);
            AddCampusVirtualSchemas(document, schemas);
            return Task.CompletedTask;
        });

        return options;
    }

    /// <summary>The extension fields of Campus Virtual's problems (CampusPulse-ro/api#86). Each schema is the body of
    /// one status, shared with plainer problems of the same status, so its fields are optional.</summary>
    private static void AddCampusVirtualSchemas(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas)
    {
        schemas[CampusVirtualErrorProblem] = Extended(document,
            "The 502 of Campus Virtual's endpoints: campus-virtual-error carries Moodle's error code (its message for people is the "
            + "detail); campus-virtual-unavailable has none.",
            new Dictionary<string, IOpenApiSchema> { ["moodleError"] = Text("Moodle's error code, as invalidrecord or nopermissions.") },
            []);
        schemas[CampusVirtualNotAllowedProblem] = Extended(document,
            "The 409 of Campus Virtual's writes: campus-virtual-not-allowed, with why it can't be done now when that is known "
            + "(reason); campus-virtual-choice-full, with the option that filled first when one was asked for (optionId); "
            + "campus-virtual-not-connected and campus-virtual-reconnect have neither.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["reason"] = EnumOf<CampusVirtual.CampusVirtualNotEditable>("Why it can't be done now: not open yet, closed, already "
                    + "submitted (or answered, where an answer can't be changed), locked, nothing to submit, or not allowed."),
                ["optionId"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Description = "campus-virtual-choice-full: the option." },
            },
            []);
        schemas[CampusVirtualInputProblem] = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "Why what was sent breaks the activity's rules. kind says which; the other fields are there when it has them: "
                + "tooManyWords (words, limit), tooMany (max), tooBig (name, maxBytes), wrongType (name, types), sizeMismatch (name), subject (max), "
                + "tooLong (max); a quiz answer's problem also has its slot, and answer the part it is about (name).",
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["kind"] = EnumOf<CampusVirtual.CampusVirtualInputProblemKind>("What is wrong."),
                ["name"] = Text("The file it is about."),
                ["words"] = Integer("The text's words, counted as Moodle does."),
                ["limit"] = Integer("The assignment's word limit."),
                ["max"] = Integer("The most files the assignment takes."),
                ["maxBytes"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Description = "The assignment's size limit per file." },
                ["types"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = Text("An extension, as .pdf."),
                    Description = "The types the assignment accepts.",
                },
                ["slot"] = Integer("A quiz answer's problem: the question's slot."),
            },
            Required = new HashSet<string> { "kind" },
        };
        schemas[CampusVirtualInvalidInputProblem] = Extended(document,
            "The 400 of Campus Virtual's writes: campus-virtual-invalid-input lists every problem in inputProblems; invalid-request has none.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["inputProblems"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = new OpenApiSchemaReference(CampusVirtualInputProblem, document),
                },
            },
            []);
        schemas[CampusVirtualNoAccessProblem] = Extended(document,
            "campus-virtual-no-access: Campus Virtual no longer gives the student this course; historyAvailable says whether CampusPulse kept it.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["historyAvailable"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Description = "CampusPulse kept the course: GET /me/campus-virtual/history/{courseId}.",
                },
            },
            ["historyAvailable"]);
        schemas[CampusVirtualQuizProblem] = Extended(document,
            "The 409 of a quiz attempt's calls: campus-virtual-quiz-not-in-app (attemptReason, unsupportedTypes), campus-virtual-quiz-not-allowed "
            + "(refusal; preventReasons when an attempt can't start; endsAt with timeNotUp), campus-virtual-quiz-hand-in (endsAt, filesKept), campus-virtual-quiz-changed (slots); campus-virtual-quiz-password-needed, "
            + "campus-virtual-not-connected and campus-virtual-reconnect have none.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["attemptReason"] = EnumOf<CampusVirtual.CampusVirtualQuizAttemptReason>("Why the attempt is taken on Campus Virtual."),
                ["unsupportedTypes"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = Text("A question type, as ddmarker."),
                    Description = "The quiz's question types the app doesn't draw.",
                },
                ["refusal"] = EnumOf<CampusVirtual.CampusVirtualQuizRefusal>("Why the attempt doesn't take this now."),
                ["endsAt"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Format = "date-time",
                    Description = "When the attempt ends. campus-virtual-quiz-hand-in: hand it in then, finish with timeUp: true and the answers not saved yet. "
                        + "timeNotUp: it goes on until then.",
                },
                ["filesKept"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Description = "campus-virtual-quiz-hand-in, for an essay's files: they have arrived and go in with that finish.",
                },
                ["preventReasons"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = Text("A reason, in the student's language."),
                    Description = "cannotStart: Moodle's own reasons.",
                },
                ["slots"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = Integer("A question's slot."),
                    Description = "campus-virtual-quiz-changed: the questions saved elsewhere since they were read.",
                },
            },
            []);
        schemas[ConversionProblem] = Extended(document,
            "The 422, 429 and 503 of previews and conversions: conversion-unsupported, conversion-failed, conversion-limit and "
            + "conversion-unavailable, with why.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["reason"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Description = "unsupported: type, tooBig, passwordProtected; failed: load, crash, timeout; unavailable: off, busy, "
                        + "source, error, full; limit: pending, kept.",
                },
            },
            []);
        schemas[CampusVirtualWatchProblem] = Extended(document,
            "The 409 of POST /me/campus-virtual/watches: campus-virtual-watch-refused, with why.",
            new Dictionary<string, IOpenApiSchema>
            {
                ["reason"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Description = "open (it is open already, or has no opening time: nothing to wait for), closed, limit (as many watches as allowed).",
                },
            },
            []);
        schemas[CampusVirtualWriteRefusedProblem] = Extended(document,
            "The 422 of Campus Virtual's writes: campus-virtual-write-refused, Moodle's reasons as plain text (often one).",
            new Dictionary<string, IOpenApiSchema>
            {
                ["reasons"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = Text("A reason.") },
                ["changed"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Description = "true: refused, yet what was there may have changed (Moodle saves a submission part by part): read it again. "
                        + "Absent: nothing changed.",
                },
            },
            []);
    }

    /// <summary>An enum as the API writes it: its names in camelCase.</summary>
    private static OpenApiSchema EnumOf<T>(string description) where T : struct, Enum => new()
    {
        Type = JsonSchemaType.String,
        Description = description,
        Enum = [.. Enum.GetNames<T>().Select(name => (JsonNode)JsonValue.Create(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name))!)],
    };

    private static OpenApiSchema Integer(string description) => new() { Type = JsonSchemaType.Integer, Format = "int32", Description = description };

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
