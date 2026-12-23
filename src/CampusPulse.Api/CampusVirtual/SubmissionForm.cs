using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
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
/// <item><c>modifiedAt</c> (optional): <c>submission.modifiedAt</c> as the client showed it, empty when it was null. When the
/// submission isn't that version any more, nothing is sent: 409 <c>campus-virtual-submission-changed</c>.</item>
/// <item><c>keep</c> (optional): a JSON array of the submission's own file ids (<c>files[].fileId</c> of its status), the
/// files to keep: they are copied into the new set before the new files.</item>
/// <item><c>files</c> (optional): a JSON array <c>[{ "name": "report.pdf", "bytes": 12345 }]</c>, the new files. With
/// <c>keep</c> or <c>files</c>, the submitted files become exactly the kept ones and the new ones. With neither, the files
/// stay as they are. A save may not leave the submission empty (no file, no text): Moodle refuses one.</item>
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
                    ["modifiedAt"] = Field(JsonSchemaType.String, "submission.modifiedAt as the client showed it when the student confirmed, "
                        + "as it came; empty when it was null. When the submission isn't that version any more (another device, Campus "
                        + "Virtual in a browser), nothing is sent: 409 campus-virtual-submission-changed, read it again. Absent: not checked."),
                    ["keep"] = Field(JsonSchemaType.String, "JSON, [\"<fileId>\", …]: submitted files to keep (their fileId in the "
                        + "submission's files), copied into the new set before the new files."),
                    ["files"] = Field(JsonSchemaType.String, "JSON, [{ \"name\": \"report.pdf\", \"bytes\": 12345 }]: the new files, kept "
                        + "under the names Moodle allows (without control characters and & < > \" ` | ' :). With keep "
                        + "or files, the submitted files become exactly the kept and the new ones; with neither, they stay. A save may not "
                        + "leave the submission empty (no file, no text): 400 empty."),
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
/// assignment with an online text sends the stored text back unchanged, its images included (Moodle refuses one without
/// it).
/// </summary>
public static partial class SubmissionForm
{
    public const int MaxTextChars = 256 * 1024;
    public const int MaxFieldBytes = 1024 * 1024;
    public const int MaxNameChars = 255;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record DeclaredFile(string Name, long Bytes);

    public const int MaxKept = 100;

    public static async Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> SaveAsync(long courseId,
        long assignmentId, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, CampusVirtualFiles campusFiles, CampusVirtualAssignmentExtensions extensions,
        SubmissionLocks locks, TimeProvider time, IOptions<CampusVirtualOptions> options, ILoggerFactory loggers, CancellationToken cancellationToken)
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
                var result = await FinishAsync(http, loggers, options.Value, open, "submission save",
                    token => SaveCoreAsync(courseId, assignmentId, http, boundary, open, moodle, campusFiles, extensions, locks, time, token));
                if (result.Result is Ok<CampusVirtualAssignmentDetail>)
                {
                    // "N of M handed in" is counted again at the next poll.
                    await db.CampusVirtualPollStates.Where(s => s.UserId == open.Session.UserId)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.CountsAt, (DateTimeOffset?)null), CancellationToken.None);
                }

                return result;
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs a write that carries a body (a submission save, a forum post) to its end once it has started, whatever the
    /// client does (a phone freezes an app in the background mid-request): nginx has the whole body before the API reads
    /// it and keeps the connection when the client goes (<c>proxy_ignore_client_abort</c>), so the body is read, the files
    /// uploaded, the write sent and the data read again on this server-side timeout (<c>CampusVirtual:UploadTimeoutSeconds</c>),
    /// never on the request's cancellation. The result is what the next read shows. A client that goes while sending the
    /// body to the API itself (no proxy) ends the body: nothing is written. The outcome is logged (never what was sent).
    /// </summary>
    internal static async Task<Results<Ok<T>, ProblemHttpResult>> FinishAsync<T>(HttpContext http, ILoggerFactory loggers, CampusVirtualOptions options,
        OpenConnection open, string what, Func<CancellationToken, Task<Results<Ok<T>, ProblemHttpResult>>> work)
    {
        var logger = loggers.CreateLogger(LogCategory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.UploadTimeoutSeconds));
        var outcome = "failed";
        try
        {
            var result = await work(timeout.Token);
            outcome = result.Result switch
            {
                Ok<T> => "done",
                ProblemHttpResult problem => "refused " + (problem.ProblemDetails.Type ?? problem.StatusCode.ToString(CultureInfo.InvariantCulture)),
                _ => "done",
            };
            return result;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            outcome = "timed out";
            return open.Session.Writing.Made ? CampusVirtualProblems.Written()
                : open.Session.Writing.MayBeWritten ? CampusVirtualProblems.WriteUnknown() : CampusVirtualProblems.Unavailable();
        }
        catch (Exception e) when (e is MoodleWriteRefusedException or MoodleErrorException or MoodleUnavailableException or MoodleTokenRefusedException)
        {
            outcome = (open.Session.Writing.Made ? "made, not read again: " : open.Session.Writing.MayBeWritten ? "not known: " : "not made: ") + e.GetType().Name;
            throw;
        }
        finally
        {
            LogFinished(logger, what, open.Session.UserId, outcome, http.RequestAborted.IsCancellationRequested ? "gone" : "connected");
        }
    }

    private const string LogCategory = "CampusPulse.Api.CampusVirtual.Writes";

    [LoggerMessage(EventId = 864, Level = LogLevel.Information, Message = "Campus Virtual {What} for {UserId}: {Outcome}; client {Client}")]
    private static partial void LogFinished(ILogger logger, string what, Guid userId, string outcome, string client);

    private static async Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> SaveCoreAsync(long courseId, long assignmentId,
        HttpContext http, string boundary, OpenConnection open, MoodleClient moodle, CampusVirtualFiles campusFiles,
        CampusVirtualAssignmentExtensions extensions, SubmissionLocks locks, TimeProvider time, CancellationToken token)
    {
        using var turn = await locks.EnterAsync(open.Session.UserId, assignmentId, token);
        var rules = await CampusVirtualEndpoints.FindAssignmentAsync(moodle, open, courseId, assignmentId, token);
        if (rules is null)
        {
            return CampusVirtualEndpoints.NoAssignment();
        }

        var before = await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, rules, campusFiles, extensions, token);
        var actions = Assignments.Allowed(rules, before, time.GetUtcNow());
        if (!actions.Edit)
        {
            return CampusVirtualProblems.NotAllowed(actions.Reason);
        }

        var reader = new MultipartReader(boundary, http.Request.Body);
        string? text = null;
        bool? acceptStatement = null;
        DateTimeOffset? shown = null;
        List<DeclaredFile>? files = null;
        List<Guid>? keep = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        MultipartSection? section;
        ContentDispositionHeaderValue? disposition = null;
        while ((section = await reader.ReadNextSectionAsync(token)) is not null)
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
            var value = await ReadFieldAsync(section.Body, token);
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
                case "modifiedAt" when value.Length == 0:
                    break;
                case "modifiedAt" when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at):
                    shown = at;
                    break;
                case "files" when Declared(value) is { } declared:
                    files = declared;
                    break;
                case "keep" when Kept(value) is { } ids:
                    keep = ids;
                    break;
                default:
                    return InvalidRequest($"The field {name} isn't one of text, acceptStatement, modifiedAt, keep and files, or its value isn't "
                        + "valid.");
            }
        }

        // A file part without the files field, or one that isn't named "file": not this contract.
        if (section is not null && (files is null || HeaderUtilities.RemoveQuotes(disposition!.Name).Value != "file"))
        {
            return InvalidRequest("File parts are named file and come after the files field that declares them.");
        }

        if (seen.Contains("modifiedAt") && before.ChangedSince(shown))
        {
            return CampusVirtualProblems.SubmissionChanged();
        }

        // The checks of mobile's saveSubmission, before anything is written.
        var sendsText = text is not null && rules.OnlineText is not null;
        // The text as it is (a client that always sends it): the stored one goes back, formatting and images included.
        var changesText = sendsText && text!.ReplaceLineEndings("\n").Trim() != before.Text;
        var sendsFiles = (files is not null || keep is not null) && rules.Files is not null;
        if (!rules.Drafts && rules.Statement is not null && acceptStatement != true)
        {
            return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Statement)]);
        }

        // Files without a new text: the stored text goes back unchanged (formatting, images and all), or Moodle refuses the
        // save on an assignment with an online text (measured). Its words are counted all the same, as Moodle does at every save.
        var textHtml = rules.OnlineText is null ? null
            : changesText ? MoodleText.TextToHtml(text!) : MoodleText.Stored(before.TextHtml, before.SubmissionId);
        var problems = new List<CampusVirtualInputProblem>();
        if (textHtml is not null && Assignments.CheckText(textHtml, rules) is { } textProblem)
        {
            problems.Add(textProblem);
        }

        if (changesText && before.TextHasEmbeddedFiles)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.EmbeddedFiles));
        }

        // The files to keep: each one of the submission's own (by the id its status gave), kept before the new ones.
        var kept = new List<CampusVirtualSubmittedFile>();
        foreach (var id in keep?.Distinct() ?? [])
        {
            if (before.Files.FirstOrDefault(f => f.FileId == id) is { } file)
            {
                kept.Add(file);
            }
            else
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.UnknownFile));
            }
        }

        if (files is not null || keep is not null)
        {
            var all = kept.Select(f => new PickedFile(f.Name, f.Bytes)).Concat((files ?? []).Select(f => new PickedFile(f.Name, f.Bytes))).ToList();
            problems.AddRange(rules.Files is null
                ? all.Count > 0 ? [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooMany, Max: 0)] : []
                : Assignments.CheckFiles(all, rules));
            problems.AddRange(all.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                .Select(g => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Duplicate, Name: g.Key)));
        }

        if (problems.Count > 0)
        {
            return CampusVirtualProblems.InvalidInput(problems);
        }

        // Nothing to save, or a save that would leave the submission with nothing in it (no file, no text): Moodle refuses
        // the latter (measured on the lab), so neither goes out.
        var filesAfter = sendsFiles ? kept.Count + (files?.Count ?? 0) : before.Files.Count;
        var textAfter = changesText ? text!.Trim().Length > 0
            : rules.OnlineText is not null && (before.Text.Length > 0 || before.TextHasEmbeddedFiles);
        if ((!sendsText && !sendsFiles) || (filesAfter == 0 && !textAfter))
        {
            return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty)]);
        }

        long? filesItemId = null;
        if (sendsFiles)
        {
            filesItemId = await DraftItemIdAsync(moodle, open, token);

            // The kept files first: a save replaces the whole set, so each is copied from Campus Virtual into the new draft
            // area (downloaded and uploaded again, as the website's file picker does inside Moodle).
            foreach (var file in kept)
            {
                await CopyKeptAsync(moodle, campusFiles, open, filesItemId.Value, file.FileId!.Value, file.Name, file.MimeType, file.Bytes, token);
            }

            for (var i = 0; i < (files?.Count ?? 0); i++)
            {
                if (i > 0)
                {
                    section = await reader.ReadNextSectionAsync(token);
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
                    await moodle.UploadDraftFileAsync(open.Session, filesItemId.Value, files![i].Name, section.ContentType, section.Body,
                        files[i].Bytes, token);
                }
                catch (UploadTooShortException)
                {
                    return SizeMismatch(files![i].Name);
                }

                if (await section.Body.ReadAsync(new byte[1], token) > 0)
                {
                    return SizeMismatch(files[i].Name);
                }
            }

            if (files is { Count: > 0 })
            {
                section = await reader.ReadNextSectionAsync(token);
            }
        }

        if (section is not null)
        {
            return InvalidRequest("More parts than the files field declared.");
        }

        // The files took their time (minutes, on a slow connection): work saved elsewhere meanwhile would be
        // replaced by this save, whatever the client sent.
        if (sendsFiles && kept.Count + (files?.Count ?? 0) > 0)
        {
            var now = await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, token);
            if (now.ChangedSince(before.ModifiedAt))
            {
                return CampusVirtualProblems.SubmissionChanged();
            }

            if (Assignments.Allowed(rules, now, time.GetUtcNow()) is { Edit: false } refused)
            {
                return CampusVirtualProblems.NotAllowed(refused.Reason);
            }
        }

        try
        {
            await moodle.WriteAsync(open.Session, MoodleFunctions.SaveSubmission, Assignments.SaveParams(rules, textHtml, filesItemId), token);
        }
        catch (MoodleWriteRefusedException e)
        {
            // Moodle saves each part on its own: what it refused one for (a limit the teacher just lowered) may have come after
            // it replaced another. Its modification time says nothing then (measured), so the parts are compared.
            throw new MoodleWriteRefusedException(e.Reasons, await MayHaveChangedAsync(moodle, open, before, assignmentId, token));
        }

        return TypedResults.Ok(await CampusVirtualEndpoints.ReadDetailAsync(moodle, open, rules, campusFiles, extensions, time.GetUtcNow(), token));
    }

    private static async Task<bool> MayHaveChangedAsync(MoodleClient moodle, OpenConnection open, SubmissionState before, long assignmentId,
        CancellationToken token)
    {
        static IEnumerable<object?> Parts(SubmissionState s) =>
            [s.Status, s.ModifiedAt, s.TextHtml, .. s.Files.Select(f => (f.Name, f.Bytes)), .. s.Sources ?? []];
        try
        {
            return !Parts(before).SequenceEqual(Parts(await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, token)));
        }
        catch (Exception e) when (e is MoodleErrorException or MoodleUnavailableException)
        {
            return true; // not known
        }
    }

    /// <summary>The <c>keep</c> field: a JSON array of the submission's file ids, at most <see cref="MaxKept"/>; null when
    /// it isn't that.</summary>
    internal static List<Guid>? Kept(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(value, Json) is { Count: <= MaxKept } ids ? ids : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Copies a file the student keeps into the new draft area: downloaded and uploaded again under its own name. Only when it
    /// is as long as Campus Virtual lists it (<paramref name="size"/>, 0: not known), so that nothing else ever takes a kept file's
    /// place.</summary>
    internal static async Task CopyKeptAsync(MoodleClient moodle, CampusVirtualFiles files, OpenConnection open, long itemId, Guid fileId, string name,
        string? mimeType, long size, CancellationToken cancellationToken)
    {
        var stored = await files.FindAsync(open.Session.UserId, fileId, cancellationToken) ?? throw new MoodleErrorException("filenotfound", null);
        using var answer = await moodle.GetFileAsync(open.Session, stored.Url, null, null, cancellationToken);
        var length = answer.Content.Headers.ContentLength ?? size;
        if (size > 0 && length != size)
        {
            throw new MoodleUnavailableException("a kept file has another size than listed");
        }

        await using var bytes = await answer.Content.ReadAsStreamAsync(cancellationToken);
        await moodle.UploadDraftFileAsync(open.Session, itemId, name, mimeType, bytes, length, cancellationToken);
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
    /// 0; null when it isn't that. The names as Moodle will keep them (<see cref="MoodleText.FileName"/>), so they are checked
    /// and compared as such.</summary>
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
            && f.Name.Trim() == f.Name && f.Name.IndexOfAny(['/', '\\', '\0']) < 0 && MoodleText.FileName(f.Name).Length > 0)
            ? [.. files.Select(f => f with { Name = MoodleText.FileName(f.Name) })]
            : null;
    }
}
