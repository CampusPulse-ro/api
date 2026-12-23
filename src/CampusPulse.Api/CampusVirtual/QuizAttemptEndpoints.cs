using System.Globalization;
using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The in-app quiz attempt (CampusPulse-ro/api#86, UX spec 06 §6.4; <see cref="CampusVirtualQuizAttempts"/>) under
/// <c>/me/campus-virtual/quizzes/{cmid}/attempts</c>. Errors as the other Campus Virtual endpoints, plus the quiz's own:
/// 409 <c>campus-virtual-quiz-not-in-app</c>, <c>-quiz-not-allowed</c> (<c>refusal</c>), <c>-quiz-password-needed</c>,
/// <c>-quiz-changed</c>; 422 <c>campus-virtual-quiz-password-wrong</c>; 400 <c>campus-virtual-invalid-input</c> for answers that
/// don't fit their questions. Attempt reads aren't cached: they change with every answer.
/// </summary>
public static class QuizAttemptEndpoints
{
    public static RouteGroupBuilder MapCampusVirtualQuizAttempts(this RouteGroupBuilder cv)
    {
        const string Attempt = "/quizzes/{cmid:long}/attempts/{attemptId:long}";
        // Answers can carry an essay (up to QuizAnswers.MaxEssayChars, escaped as JSON): more than Limits:MaxRequestBodyBytes.
        var answers = new RequestSizeLimitAttribute(MaxAnswersBodyBytes);
        cv.MapPost("/quizzes/{cmid:long}/attempts", Start).WithName("StartCampusVirtualQuizAttempt").WithQuizCalls();
        cv.MapGet(Attempt, Page).WithName("GetCampusVirtualQuizAttemptPage").WithQuizCalls();
        cv.MapPut(Attempt + "/answers", Save).WithName("SaveCampusVirtualQuizAnswers").WithMetadata(answers).WithQuizCalls();
        cv.MapPost(Attempt + "/pages/{page:int}", NextPage).WithName("MoveCampusVirtualQuizAttemptForward").WithMetadata(answers).WithQuizCalls();
        cv.MapPost(Attempt + "/check", Check).WithName("CheckCampusVirtualQuizQuestion").WithMetadata(answers).WithQuizCalls();
        cv.MapPost(Attempt + "/try-again", TryAgain).WithName("TryCampusVirtualQuizQuestionAgain").WithQuizCalls();
        cv.MapPut(Attempt + "/flags/{slot:int}", Flag).WithName("FlagCampusVirtualQuizQuestion").WithQuizCalls();
        cv.MapPut(Attempt + "/attachments/{slot:int}", QuizAttachmentsForm.SaveAsync).WithName("SaveCampusVirtualQuizAttachments")
            .WithMetadata(QuizAttachmentsForm.Metadata).Produces<CampusVirtualQuizAttemptUpdate>().WithQuizCalls()
            .WithRequestTimeout(CampusVirtualSetup.UploadTimeoutPolicy);
        cv.MapGet(Attempt + "/summary", Summary).WithName("GetCampusVirtualQuizAttemptSummary").WithQuizCalls();
        cv.MapPost(Attempt + "/finish", Finish).WithName("FinishCampusVirtualQuizAttempt").WithMetadata(answers).WithQuizCalls();
        return cv;
    }

    /// <summary>The largest body of a call that carries answers (nginx: the quiz attempt's own <c>location</c>).</summary>
    public const long MaxAnswersBodyBytes = 2 * 1024 * 1024;

    private static RouteHandlerBuilder WithQuizCalls(this RouteHandlerBuilder builder) => builder
        .WithMetadata(new CampusVirtualLaneMetadata(CampusVirtualLane.Action)) // the clock runs: its reads go first too
        .ProducesProblemWith(StatusCodes.Status400BadRequest, OpenApiProblems.CampusVirtualInvalidInputProblem)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.CampusVirtualQuizProblem)
        .ProducesProblemWith(StatusCodes.Status422UnprocessableEntity, OpenApiProblems.CampusVirtualWriteRefusedProblem)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    private static Task<Results<Ok<T>, ProblemHttpResult>> UseAsync<T>(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualQuizAttempts attempts, ILoggerFactory loggers,
        Func<OpenConnection, QuizRef, Task<T>> work, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<T>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await work(open, await attempts.QuizAsync(open, cmid, cancellationToken))), cancellationToken);

    /// <summary>Starts an attempt (or continues the one in progress: <c>new</c> says which) and answers its current page. The
    /// quiz password goes here, for a quiz that has one. A new attempt starts its timer and uses one of the quiz's attempts:
    /// only with <c>confirm: true</c>, which the client sets once the student confirmed (twice for the last attempt); without
    /// it, 400 <c>campus-virtual-invalid-input</c> (<c>confirm</c>) and nothing is sent. Continuing needs none.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptStart>, ProblemHttpResult>> Start(long cmid, StartQuizAttemptRequest? request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.StartAsync(open, quiz, request?.Password, request?.Confirm == true, cancellationToken), cancellationToken);

    /// <summary>A page of the attempt (<c>page</c> absent: the current one), its questions as typed data. In a sequential quiz
    /// only the current page; an attempt in its grace period answers with no questions.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptPage>, ProblemHttpResult>> Page(long cmid, long attemptId, int? page,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        page is < 0
            ? Task.FromResult<Results<Ok<CampusVirtualQuizAttemptPage>, ProblemHttpResult>>(TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Not a page", detail: "page is 0 or more."))
            : UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
                (open, quiz) => attempts.PageAsync(open, quiz, attemptId, page, cancellationToken), cancellationToken);

    /// <summary>Saves answers (autosave: nothing is graded), each checked against a fresh read of its question; answers the
    /// questions' pages read again. Starting the attempt was the confirmation for these.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptUpdate>, ProblemHttpResult>> Save(long cmid, long attemptId, SaveQuizAnswersRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.SaveAsync(open, quiz, attemptId, request.Answers ?? [], cancellationToken), cancellationToken);

    /// <summary>A sequential quiz: submits the current page's answers and moves to <c>page</c>, the next one. There is no way
    /// back: clients confirm it first.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptPage>, ProblemHttpResult>> NextPage(long cmid, long attemptId, int page,
        NextQuizPageRequest? request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.NextPageAsync(open, quiz, attemptId, page, request?.Answers ?? [], cancellationToken), cancellationToken);

    /// <summary>An interactive or immediate-feedback question's Check: the answer submitted for grading; answers the question
    /// with its state, feedback and tries left.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptUpdate>, ProblemHttpResult>> Check(long cmid, long attemptId, CampusVirtualQuizAnswer answer,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.CheckAsync(open, quiz, attemptId, answer, cancellationToken), cancellationToken);

    /// <summary>An interactive question's Try again.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptUpdate>, ProblemHttpResult>> TryAgain(long cmid, long attemptId, QuizTryAgainRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.TryAgainAsync(open, quiz, attemptId, request, cancellationToken), cancellationToken);

    /// <summary>Flags or unflags a question (a marker for the student only).</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptUpdate>, ProblemHttpResult>> Flag(long cmid, long attemptId, int slot, QuizFlagRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.FlagAsync(open, quiz, attemptId, slot, request.Flagged, cancellationToken), cancellationToken);

    /// <summary>Every question with its state and flag, and the counts the finish dialog names.</summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptSummary>, ProblemHttpResult>> Summary(long cmid, long attemptId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualQuizAttempts attempts,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
            (open, quiz) => attempts.SummaryAsync(open, quiz, attemptId, cancellationToken), cancellationToken);

    /// <summary>
    /// Finishes the attempt, which can't be undone: only with <c>confirm: true</c>, which the client sets after its second
    /// confirmation step (400 <c>campus-virtual-invalid-input</c>, <c>confirm</c>, without), or with <c>timeUp: true</c> once
    /// Moodle's end of the attempt has passed (409 <c>timeNotUp</c> before). Answers the attempt's state and the quiz read again.
    /// </summary>
    internal static Task<Results<Ok<CampusVirtualQuizAttemptFinish>, ProblemHttpResult>> Finish(long cmid, long attemptId, FinishQuizAttemptRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuizAttempts attempts, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        !request.Confirm && !request.TimeUp
            ? Task.FromResult<Results<Ok<CampusVirtualQuizAttemptFinish>, ProblemHttpResult>>(
                CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]))
            : UseAsync(cmid, principal, db, configuration, connections, attempts, loggers,
                (open, quiz) => attempts.FinishAsync(open, quiz, attemptId, request, CancellationToken.None), cancellationToken);
}

/// <summary>
/// The body of <c>PUT /me/campus-virtual/quizzes/{cmid}/attempts/{attemptId}/attachments/{slot}</c> in the contract: an essay's
/// attachments, <c>multipart/form-data</c> read in this order:
/// <list type="bullet">
/// <item><c>sequenceCheck</c>: the essay's, from the read the files were chosen on;</item>
/// <item><c>text</c> (optional): the essay's text, saved with them (absent: as it is);</item>
/// <item><c>typedAt</c> (optional): when that text was typed, as an answer's <c>typedAt</c>;</item>
/// <item><c>keep</c> (optional): a JSON array of the essay's own file ids (<c>input.essay.files[].fileId</c>) to keep;</item>
/// <item><c>files</c> (optional): a JSON array <c>[{ "name": "sketch.png", "bytes": 12345 }]</c>, the new files;</item>
/// <item><c>file</c>: one part per entry of <c>files</c>, in its order, after the fields, each exactly that entry's bytes.</item>
/// </list>
/// The essay's attachments become exactly the kept files and the new ones.
/// </summary>
public sealed class QuizAttachmentsForm
{
    public const string Schema = nameof(QuizAttachmentsForm);
    private const string Multipart = "multipart/form-data";

    public static readonly QuizAttachmentsForm Metadata = new();

    private QuizAttachmentsForm()
    {
    }

    /// <summary>Puts the form in the contract, as <see cref="SaveSubmissionForm"/> does for its own.</summary>
    public static OpenApiOptions AddQuizAttachmentsFormSchema(OpenApiOptions options)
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
                Description = "An essay's attachments, multipart/form-data: the fields, then one file part per entry of files, in its order. "
                    + "Checked against the essay (a fresh read: its attachment rules, its sequence check) before anything is written: 400 "
                    + "campus-virtual-invalid-input, 409 campus-virtual-quiz-changed. Any other content type: 400 invalid-request.",
                Required = new HashSet<string> { "sequenceCheck" },
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["sequenceCheck"] = Field(JsonSchemaType.Integer, "The essay's sequenceCheck, from the read the files were chosen on."),
                    ["text"] = Field(JsonSchemaType.String, "The essay's text, saved with the files (HTML for the editor, else plain text). "
                        + "Absent: the text stays."),
                    ["typedAt"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Format = "date-time",
                        Description = "When that text was typed (an answer's typedAt): what the student types while the files travel is newer.",
                    },
                    ["keep"] = Field(JsonSchemaType.String, "JSON, [\"<fileId>\", …]: the essay's attached files to keep (input.essay.files)."),
                    ["files"] = Field(JsonSchemaType.String, "JSON, [{ \"name\": \"sketch.png\", \"bytes\": 12345 }]: the new files. The "
                        + "attachments become exactly the kept and the new ones."),
                    ["file"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                        Description = "One part per entry of files, after the fields, each exactly that entry's bytes.",
                    },
                },
            };
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Replaces an essay's attachments (the kept files copied from Campus Virtual into a new draft area, then the new ones
    /// streamed through, as the official app does), checked first against the essay's rules (count, types, size; Moodle's
    /// web service doesn't check them) and a fresh read; then saved with the essay's text and read again. Once started, it is
    /// finished whatever the client does (<see cref="SubmissionForm.FinishAsync"/>).
    /// </summary>
    public static async Task<Results<Ok<CampusVirtualQuizAttemptUpdate>, ProblemHttpResult>> SaveAsync(long cmid, long attemptId, int slot,
        HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, CampusVirtualQuizAttempts attempts, CampusVirtualFiles campusFiles, MoodleClient moodle,
        IOptions<CampusVirtualOptions> options, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = options.Value.MaxSubmissionBytes;
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals(Multipart, StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return SubmissionForm.InvalidRequest("The body must be multipart/form-data.");
        }

        return await CampusVirtualEndpoints.UseAsync<CampusVirtualQuizAttemptUpdate>(principal, db, configuration, connections, loggers, open =>
            SubmissionForm.FinishAsync<CampusVirtualQuizAttemptUpdate>(http, loggers, options.Value, open, "quiz attachments", async token =>
        {
            var quiz = await attempts.QuizAsync(open, cmid, token);
            var reader = new MultipartReader(boundary, http.Request.Body);
            int? sequenceCheck = null;
            string? text = null;
            DateTimeOffset? typedAt = null;
            List<SubmissionForm.DeclaredFile>? files = null;
            List<Guid>? keep = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            MultipartSection? section;
            ContentDispositionHeaderValue? disposition = null;
            while ((section = await reader.ReadNextSectionAsync(token)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out disposition)
                    || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    return SubmissionForm.InvalidRequest("Every part must be form-data.");
                }

                if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                {
                    break; // the files follow the fields
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                var value = await SubmissionForm.ReadFieldAsync(section.Body, token);
                if (value is null || !seen.Add(name))
                {
                    return SubmissionForm.InvalidRequest($"The field {name} is too long, not UTF-8 or sent twice.");
                }

                switch (name)
                {
                    case "sequenceCheck" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var check):
                        sequenceCheck = check;
                        break;
                    case "text" when value.Length <= QuizAnswers.MaxEssayChars:
                        text = value;
                        break;
                    case "typedAt" when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var typed):
                        typedAt = typed;
                        break;
                    case "files" when SubmissionForm.Declared(value) is { } declared:
                        files = declared;
                        break;
                    case "keep" when SubmissionForm.Kept(value) is { } ids:
                        keep = ids;
                        break;
                    default:
                        return SubmissionForm.InvalidRequest($"The field {name} isn't one of sequenceCheck, text, typedAt, keep and files, or its value isn't valid.");
                }
            }

            if (sequenceCheck is null)
            {
                return SubmissionForm.InvalidRequest("sequenceCheck is required.");
            }

            if (section is not null && (files is null || HeaderUtilities.RemoveQuotes(disposition!.Name).Value != "file"))
            {
                return SubmissionForm.InvalidRequest("File parts are named file and come after the files field that declares them.");
            }

            // The essay as a fresh read shows it: it takes attachments now, unchanged since the student chose the files.
            var essay = await attempts.EssayForAttachmentsAsync(open, quiz, attemptId, slot, sequenceCheck.Value, token);
            var rules = essay.Attachments!;
            var problems = new List<CampusVirtualInputProblem>();
            var kept = new List<CampusVirtualFileRef>();
            foreach (var id in keep?.Distinct() ?? [])
            {
                if (essay.Files.FirstOrDefault(f => f.FileId == id) is { } file)
                {
                    kept.Add(file);
                }
                else
                {
                    problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.UnknownFile, Slot: slot));
                }
            }

            var all = kept.Select(f => new PickedFile(f.Name, f.Size ?? 0)).Concat((files ?? []).Select(f => new PickedFile(f.Name, f.Bytes))).ToList();
            var limits = new CampusVirtualFileRules(rules.Max < 0 ? int.MaxValue : rules.Max, rules.MaxBytes, rules.Types, rules.TypesUnknown);
            problems.AddRange(Assignments.CheckFiles(all, limits).Select(p => p with { Slot = slot }));
            problems.AddRange(all.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                .Select(g => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Duplicate, Name: g.Key, Slot: slot)));
            if (problems.Count > 0)
            {
                return CampusVirtualProblems.InvalidInput(problems);
            }

            var itemId = await SubmissionForm.DraftItemIdAsync(moodle, open, token);
            foreach (var file in kept)
            {
                // A save replaces the whole set: each kept file is copied from Campus Virtual into the new draft area.
                await SubmissionForm.CopyKeptAsync(moodle, campusFiles, open, itemId, file.FileId, file.Name, file.MimeType, file.Size ?? 0, token);
            }

            for (var i = 0; i < (files?.Count ?? 0); i++)
            {
                if (i > 0)
                {
                    section = await reader.ReadNextSectionAsync(token);
                }

                if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var part)
                    || HeaderUtilities.RemoveQuotes(part.Name).Value != "file" || !(part.FileName.HasValue || part.FileNameStar.HasValue))
                {
                    return SubmissionForm.InvalidRequest("Fewer file parts than the files field declared.");
                }

                try
                {
                    await moodle.UploadDraftFileAsync(open.Session, itemId, files![i].Name, section.ContentType, section.Body, files[i].Bytes, token);
                }
                catch (UploadTooShortException)
                {
                    return SubmissionForm.SizeMismatch(files![i].Name);
                }

                if (await section.Body.ReadAsync(new byte[1], token) > 0)
                {
                    return SubmissionForm.SizeMismatch(files[i].Name);
                }
            }

            if (files is { Count: > 0 })
            {
                section = await reader.ReadNextSectionAsync(token);
            }

            if (section is not null)
            {
                return SubmissionForm.InvalidRequest("More parts than the files field declared.");
            }

            return TypedResults.Ok(await attempts.SaveAttachmentsAsync(open, quiz, attemptId, slot, sequenceCheck.Value, itemId, text, typedAt, token));
        }), cancellationToken);
    }
}
