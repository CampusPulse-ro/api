using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The body of <c>PUT /me/campus-virtual/courses/{courseId}/assignments/{assignmentId}/submission</c> in the contract: a
/// <c>multipart/form-data</c> read in this order (the endpoint streams it, <see cref="SubmissionForm"/>):
/// <list type="bullet">
/// <item><c>text</c> (optional): the new online text, plain text, one paragraph per line. Absent: the text stays as it
/// is.</item>
/// <item><c>acceptStatement</c> (optional, <c>true</c>/<c>false</c>): the student accepted the assignment's statement,
/// needed to save an assignment without drafts that has one (a save there submits).</item>
/// <item><c>files</c> (optional): a JSON array <c>[{ "name": "report.pdf", "bytes": 12345 }]</c>, the files that will
/// replace ALL submitted files (<c>[]</c> removes them). Absent: the files stay as they are.</item>
/// <item><c>file</c>: one part per entry of <c>files</c>, in the same order, after the fields above, each exactly that
/// entry's bytes.</item>
/// </list>
/// The endpoint declares no body type of its own (<c>Accepts</c> would make routing answer any other content type with
/// a bare 415): the handler checks the content type and answers 400 <c>invalid-request</c>, and this describes the body.
/// </summary>
public sealed class SaveSubmissionForm
{
    public const string Schema = nameof(SaveSubmissionForm);
    private const string Multipart = "multipart/form-data";

    /// <summary>Marks the endpoint whose body is this form.</summary>
    public static readonly SaveSubmissionForm Metadata = new();

    private SaveSubmissionForm()
    {
    }

    /// <summary>Puts the form in the contract: the request body of the marked endpoint (before the problem transformers,
    /// which add the 400 and 413 of any operation with a body), and its schema.</summary>
    public static OpenApiOptions AddSubmissionFormSchema(OpenApiOptions options)
    {
        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.Contains(Metadata))
            {
                operation.RequestBody = new OpenApiRequestBody
                {
                    Required = true,
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        [Multipart] = new() { Schema = new OpenApiSchemaReference(Schema, context.Document) },
                    },
                };
            }

            return Task.CompletedTask;
        });
        return options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
            static OpenApiSchema Field(JsonSchemaType type, string description) => new() { Type = type, Description = description };
            document.Components.Schemas[Schema] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "A submission save, multipart/form-data: the fields (any of them), then one file part per entry of files, in "
                    + "its order. Everything is checked against the assignment before anything is written: 400 campus-virtual-invalid-input. "
                    + "Any other content type: 400 invalid-request.",
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["text"] = Field(JsonSchemaType.String, "The new online text, plain text, one paragraph per line. Absent: the text stays."),
                    ["acceptStatement"] = Field(JsonSchemaType.Boolean, "true when the student accepted the assignment's statement: needed to "
                        + "save an assignment without drafts that has one (such a save submits)."),
                    ["files"] = Field(JsonSchemaType.String, "JSON, [{ \"name\": \"report.pdf\", \"bytes\": 12345 }]: the files that replace ALL "
                        + "submitted files ([] removes them). Absent: the files stay."),
                    ["file"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                        Description = "One part per entry of files, after the fields, each exactly that entry's bytes (its filename isn't "
                            + "used: the entry's name is).",
                    },
                },
            };
            return Task.CompletedTask;
        });
    }
}

/// <summary>
/// Saving a submission (CampusPulse-ro/api#86): mobile's <c>saveSubmission</c>, with files streamed through the API to
/// Moodle's draft area instead of uploaded from the phone. Everything Moodle and the assignment allow is checked before
/// anything is written: a fresh read (Moodle allows editing now), then the text and the declared files against the
/// assignment's rules (word limit; file count, size and types, which Moodle's web service doesn't check). Files only go
/// to a private draft area, which becomes the submission only when <c>mod_assign_save_submission</c> is sent, after every
/// file arrived with exactly its declared size. A save with files replaces the whole set; a files-only save on an
/// assignment with an online text sends the stored text back unchanged (Moodle refuses one without it).
/// </summary>
public static class SubmissionForm
{
    public const int MaxTextChars = 256 * 1024;
    public const int MaxFieldBytes = 1024 * 1024;
    public const int MaxNameChars = 255;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record DeclaredFile(string Name, long Bytes);

    public static async Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> SaveAsync(long courseId,
        long assignmentId, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, TimeProvider time, IOptions<CampusVirtualOptions> options,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        // This endpoint alone takes large bodies (files); everything else keeps Limits:MaxRequestBodyBytes.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = options.Value.MaxSubmissionBytes;
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return InvalidRequest("The body must be multipart/form-data.");
        }

        return await CampusVirtualEndpoints.UseAsync<CampusVirtualAssignmentDetail>(principal, db, configuration, connections, loggers,
            async open =>
            {
                var rules = await CampusVirtualEndpoints.FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
                if (rules is null)
                {
                    return CampusVirtualEndpoints.NoAssignment();
                }

                var before = await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken);
                var actions = Assignments.Allowed(rules, before, time.GetUtcNow());
                if (!actions.Edit)
                {
                    return CampusVirtualProblems.NotAllowed(actions.Reason);
                }

                // Images embedded in the text would be lost by any save from here.
                if (rules.OnlineText is not null && MoodleText.HasEmbeddedFiles(before.TextHtml))
                {
                    return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.EmbeddedFiles)]);
                }

                var reader = new MultipartReader(boundary, http.Request.Body);
                string? text = null;
                bool? acceptStatement = null;
                List<DeclaredFile>? files = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                MultipartSection? section;
                ContentDispositionHeaderValue? disposition = null;
                while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out disposition)
                        || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                    {
                        return InvalidRequest("Every part must be form-data.");
                    }

                    if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                    {
                        break; // the files follow the fields
                    }

                    var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                    var value = await ReadFieldAsync(section.Body, cancellationToken);
                    if (value is null || !seen.Add(name))
                    {
                        return InvalidRequest($"The field {name} is too long, not UTF-8 or sent twice.");
                    }

                    switch (name)
                    {
                        case "text" when value.Length <= MaxTextChars:
                            text = value;
                            break;
                        case "acceptStatement" when bool.TryParse(value, out var accepted):
                            acceptStatement = accepted;
                            break;
                        case "files" when Declared(value) is { } declared:
                            files = declared;
                            break;
                        default:
                            return InvalidRequest($"The field {name} isn't one of text, acceptStatement and files, or its value isn't valid.");
                    }
                }

                // A file part without the files field, or one that isn't named "file": not this contract.
                if (section is not null && (files is null || HeaderUtilities.RemoveQuotes(disposition!.Name).Value != "file"))
                {
                    return InvalidRequest("File parts are named file and come after the files field that declares them.");
                }

                // The checks of mobile's saveSubmission, before anything is written.
                var sendsText = text is not null && rules.OnlineText is not null;
                var sendsFiles = files is not null && rules.Files is not null;
                if (!rules.Drafts && rules.Statement is not null && acceptStatement != true)
                {
                    return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Statement)]);
                }

                var problems = new List<CampusVirtualInputProblem>();
                if (text is not null && Assignments.CheckText(text, rules) is { } textProblem)
                {
                    problems.Add(textProblem);
                }

                if (files is not null)
                {
                    problems.AddRange(rules.Files is null
                        ? files.Count > 0 ? [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooMany, Max: 0)] : []
                        : Assignments.CheckFiles([.. files.Select(f => new PickedFile(f.Name, f.Bytes))], rules));
                }

                if (problems.Count > 0)
                {
                    return CampusVirtualProblems.InvalidInput(problems);
                }

                if (!sendsText && !sendsFiles)
                {
                    return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty)]);
                }

                // Files without a new text: the stored text goes back unchanged (formatting and all), or Moodle refuses the
                // save on an assignment with an online text (measured).
                var textHtml = sendsText ? MoodleText.TextToHtml(text!) : sendsFiles && rules.OnlineText is not null ? before.TextHtml : null;
                var textItemId = textHtml is not null ? await DraftItemIdAsync(moodle, open, cancellationToken) : (long?)null;
                long? filesItemId = null;
                if (sendsFiles)
                {
                    filesItemId = await DraftItemIdAsync(moodle, open, cancellationToken);
                    for (var i = 0; i < files!.Count; i++)
                    {
                        if (i > 0)
                        {
                            section = await reader.ReadNextSectionAsync(cancellationToken);
                        }

                        // The declared name is the file's name (it was checked); the part's own filename may be encoded
                        // differently by each client, so it isn't compared.
                        if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var part)
                            || HeaderUtilities.RemoveQuotes(part.Name).Value != "file" || !(part.FileName.HasValue || part.FileNameStar.HasValue))
                        {
                            return InvalidRequest("Fewer file parts than the files field declared.");
                        }

                        try
                        {
                            await moodle.UploadDraftFileAsync(open.Session, filesItemId.Value, files[i].Name, section.ContentType, section.Body,
                                files[i].Bytes, cancellationToken);
                        }
                        catch (UploadTooShortException)
                        {
                            return SizeMismatch(files[i].Name);
                        }

                        if (await section.Body.ReadAsync(new byte[1], cancellationToken) > 0)
                        {
                            return SizeMismatch(files[i].Name);
                        }
                    }

                    if (files.Count > 0)
                    {
                        section = await reader.ReadNextSectionAsync(cancellationToken);
                    }
                }

                if (section is not null)
                {
                    return InvalidRequest("More parts than the files field declared.");
                }

                await moodle.WriteAsync(open.Session, MoodleFunctions.SaveSubmission,
                    Assignments.SaveParams(rules, textHtml, textItemId, filesItemId), cancellationToken);
                return TypedResults.Ok(CampusVirtualEndpoints.Detail(rules,
                    await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken), time.GetUtcNow()));
            }, cancellationToken);
    }

    /// <summary>A body that doesn't follow this contract: the same type as any request that doesn't match the
    /// contract.</summary>
    internal static ProblemHttpResult InvalidRequest(string detail) =>
        Problems.Of(StatusCodes.Status400BadRequest, "invalid-request", "Bad request", detail);

    internal static ProblemHttpResult SizeMismatch(string name) =>
        CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.SizeMismatch, Name: name)]);

    internal static async Task<long> DraftItemIdAsync(MoodleClient moodle, OpenConnection open, CancellationToken cancellationToken)
    {
        var answer = await moodle.ReadAsync(open.Session, MoodleFunctions.UnusedDraftItemId, null, cancellationToken);
        // An unexpected answer, not an expired token.
        return MoodleJson.Number(answer, "itemid") ?? throw new MoodleErrorException("no_draft_itemid", null);
    }

    /// <summary>A form field's value as UTF-8 text, or null when it is longer than <see cref="MaxFieldBytes"/> or isn't
    /// UTF-8.</summary>
    internal static async Task<string?> ReadFieldAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxFieldBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The <c>files</c> field: each entry a name of 1-255 characters without a path, and a size of at least
    /// 0; null when it isn't that.</summary>
    internal static List<DeclaredFile>? Declared(string value)
    {
        List<DeclaredFile>? files;
        try
        {
            files = JsonSerializer.Deserialize<List<DeclaredFile>>(value, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        return files is not null && files.All(f => f is { Name.Length: > 0 and <= MaxNameChars, Bytes: >= 0 }
            && f.Name.Trim() == f.Name && f.Name.IndexOfAny(['/', '\\', '\0']) < 0)
            ? files
            : null;
    }
}
