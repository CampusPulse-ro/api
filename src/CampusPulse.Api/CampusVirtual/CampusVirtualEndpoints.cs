using System.Security.Claims;
using System.Text.Json;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Users;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The Campus Virtual account a connection uses.</summary>
public sealed record CampusVirtualMoodleUser(long Id, string Username, string FullName);

/// <summary>Body of <c>GET</c> and <c>PUT /me/campus-virtual</c>: whether a usable connection is stored, whose, since
/// when, and the latest its token can expire (null when unknown; it can die sooner: the official Moodle app shares the
/// token and may have made it earlier). Never the token.</summary>
public sealed record CampusVirtualStatus(bool Connected, CampusVirtualMoodleUser? MoodleUser, DateTimeOffset? ConnectedAt,
    DateTimeOffset? ExpiresAt)
{
    internal static CampusVirtualStatus Of(CampusVirtualConnection? row) => row is null
        ? new CampusVirtualStatus(false, null, null, null)
        : new CampusVirtualStatus(true, new CampusVirtualMoodleUser(row.MoodleUserId, row.MoodleUsername, row.MoodleFullName),
            row.ConnectedAt, row.ExpiresAt);
}

/// <summary>Body of <c>PUT /me/campus-virtual</c>: what Moodle's launch flow handed the client, the base64 payload of
/// its <c>&lt;scheme&gt;://token=</c> redirect (or that whole redirect), or the bare token.</summary>
public sealed record ConnectCampusVirtualRequest(string Token);

/// <summary>Body of <c>PUT /me/campus-virtual/courses/{courseId}/completion/{cmid}</c>: done or not done.</summary>
public sealed record SetCompletionRequest(bool Done);

/// <summary>Body of <c>POST …/submission/submit-for-grading</c>: the student accepted the assignment's statement (needed
/// when it has one).</summary>
public sealed record SubmitForGradingRequest(bool AcceptStatement = false);

/// <summary>The student's own submission. <see cref="Text"/>: the online text as plain text (one line per paragraph).
/// <see cref="TextHasEmbeddedFiles"/>: it has images pasted on the website, which a save through the API would drop, so
/// it is changed on Campus Virtual only.</summary>
public sealed record CampusVirtualSubmission(CampusVirtualSubmissionStatus Status, bool CanEdit, bool CanSubmit, bool Locked, bool Graded,
    string? GradingStatus, DateTimeOffset? ModifiedAt, DateTimeOffset? ExtensionDueAt, string Text, bool TextHasEmbeddedFiles,
    IReadOnlyList<CampusVirtualSubmittedFile> Files)
{
    internal static CampusVirtualSubmission Of(SubmissionState s) => new(s.Status, s.CanEdit, s.CanSubmit, s.Locked, s.Graded, s.GradingStatus,
        s.ModifiedAt, s.ExtensionDueAt, s.Text, MoodleText.HasEmbeddedFiles(s.TextHtml), s.Files);
}

/// <summary>An assignment, the student's submission, and what they may do now (checked again at every write).</summary>
public sealed record CampusVirtualAssignmentDetail(CampusVirtualAssignment Assignment, CampusVirtualSubmission Submission,
    CampusVirtualActions Actions);

/// <summary>
/// Campus Virtual through the API (CampusPulse-ro/api#86): the student's connection (<c>/me/campus-virtual</c>) and what
/// the apps show from it, read and written with the token the API keeps (<see cref="CampusVirtualConnections"/>), only
/// through <see cref="MoodleFunctions"/>' lists. Every endpoint needs an account (404 <c>account-gone</c>), counts
/// against the student's Campus Virtual bucket on top of the general limits, and answers 503
/// <c>campus-virtual-not-configured</c> on a server without a key. Without a usable connection, 409
/// <c>campus-virtual-reconnect</c>: also when Moodle refuses the stored token, which is then forgotten. 502
/// <c>campus-virtual-unavailable</c> when Campus Virtual can't be reached, <c>campus-virtual-error</c> when it answers
/// with an error (its code in <c>moodleError</c>).
/// <para>A write is sent only after a fresh read says Moodle allows it (409 <c>campus-virtual-not-allowed</c>) and the
/// input fits the activity's rules (400 <c>campus-virtual-invalid-input</c>); a write Moodle answers with warnings is 422
/// <c>campus-virtual-write-refused</c> with its reasons. The data is read again after every write and returned.</para>
/// </summary>
public static partial class CampusVirtualEndpoints
{
    public const string LogCategory = "CampusPulse.Api.CampusVirtual";

    /// <summary>The longest span of deadlines one request reads.</summary>
    public static readonly TimeSpan MaxDeadlineSpan = TimeSpan.FromDays(366);

    /// <summary>The default span from <c>from</c> (mobile's: two weeks).</summary>
    public static readonly TimeSpan DefaultDeadlineSpan = TimeSpan.FromDays(14);

    /// <summary>Moodle's own cap on one read of action events.</summary>
    public const int MaxEvents = 50;

    public static IEndpointRouteBuilder MapCampusVirtual(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("", GetStatus)
            .WithName("GetCampusVirtual")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        cv.MapPut("", Connect)
            .WithName("ConnectCampusVirtual")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        cv.MapDelete("", Disconnect)
            .WithName("DisconnectCampusVirtual")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        cv.MapGet("/deadlines", Deadlines)
            .WithName("GetCampusVirtualDeadlines")
            .WithReads();

        cv.MapGet("/courses/{courseId:long}/completion", Completion)
            .WithName("GetCampusVirtualCompletion")
            .WithReads();

        cv.MapPut("/courses/{courseId:long}/completion/{cmid:long}", SetCompletion)
            .WithName("SetCampusVirtualCompletion")
            .WithWrites();

        cv.MapGet("/assignments", AssignmentList)
            .WithName("GetCampusVirtualAssignments")
            .WithReads();

        cv.MapGet("/courses/{courseId:long}/assignments/{assignmentId:long}", Assignment)
            .WithName("GetCampusVirtualAssignment")
            .WithReads();

        cv.MapPut("/courses/{courseId:long}/assignments/{assignmentId:long}/submission", SubmissionForm.SaveAsync)
            .WithName("SaveCampusVirtualSubmission")
            .Accepts<SaveSubmissionForm>("multipart/form-data")
            .Produces<CampusVirtualAssignmentDetail>()
            .WithWrites()
            .WithRequestTimeout(CampusVirtualSetup.UploadTimeoutPolicy);

        cv.MapPost("/courses/{courseId:long}/assignments/{assignmentId:long}/submission/submit-for-grading", SubmitForGrading)
            .WithName("SubmitCampusVirtualSubmissionForGrading")
            .WithWrites();

        return app;
    }

    private static RouteHandlerBuilder WithReads(this RouteHandlerBuilder builder) => builder
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    private static RouteHandlerBuilder WithWrites(this RouteHandlerBuilder builder) => builder
        .ProducesProblemWith(StatusCodes.Status400BadRequest, OpenApiProblems.CampusVirtualInvalidInputProblem)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.CampusVirtualNotAllowedProblem)
        .ProducesProblemWith(StatusCodes.Status422UnprocessableEntity, OpenApiProblems.CampusVirtualWriteRefusedProblem)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    /// <summary>The stored connection (no call to Campus Virtual): <c>connected: false</c> when there is none, or it
    /// can't be used here (then it is forgotten).</summary>
    internal static async Task<Results<Ok<CampusVirtualStatus>, ProblemHttpResult>> GetStatus(ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        return TypedResults.Ok(CampusVirtualStatus.Of(await connections.FindAsync(userId, cancellationToken)));
    }

    /// <summary>
    /// Connects Campus Virtual with what the launch flow handed the client (<see cref="ConnectCampusVirtualRequest"/>).
    /// The token is checked with <c>core_webservice_get_site_info</c> and kept only when that Moodle account is the UPT
    /// account linked to this account (<see cref="CampusVirtualToken.IsUptAccount"/>): 409 <c>campus-virtual-needs-upt</c>
    /// without one, <c>campus-virtual-wrong-account</c> for another. 422 <c>campus-virtual-token-invalid</c> for a token
    /// that isn't one or that Moodle refuses. Connecting again replaces what was stored.
    /// </summary>
    internal static async Task<Results<Ok<CampusVirtualStatus>, ProblemHttpResult>> Connect(ConnectCampusVirtualRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        if (CampusVirtualToken.Parse(request.Token) is not { } token)
        {
            return CampusVirtualProblems.TokenInvalid();
        }

        var upt = await db.UserIdentities.AsNoTracking().Where(i => i.UserId == userId && i.Provider == UserIdentity.UptMicrosoft)
            .Select(i => new { i.Email }).FirstOrDefaultAsync(cancellationToken);
        if (upt is null)
        {
            return CampusVirtualProblems.NeedsUpt();
        }

        JsonElement info;
        try
        {
            info = await moodle.ReadAsync(new MoodleSession(userId, token), MoodleFunctions.SiteInfo, null, cancellationToken);
        }
        catch (MoodleTokenRefusedException)
        {
            return CampusVirtualProblems.TokenInvalid();
        }
        catch (MoodleUnavailableException)
        {
            return CampusVirtualProblems.Unavailable();
        }
        catch (MoodleErrorException e)
        {
            return CampusVirtualProblems.Error(e);
        }

        var logger = loggers.CreateLogger(LogCategory);
        if (MoodleJson.Number(info, "userid") is not { } moodleUserId || moodleUserId <= 0 || MoodleJson.String(info, "username") is not { } username)
        {
            return CampusVirtualProblems.TokenInvalid();
        }

        if (!CampusVirtualToken.IsUptAccount(username, upt.Email))
        {
            LogWrongAccount(logger);
            return CampusVirtualProblems.WrongAccount();
        }

        var account = new MoodleAccount(moodleUserId, username, MoodleText.Plain(MoodleJson.String(info, "fullname") ?? ""));
        var row = await connections.StoreAsync(userId, token, account, cancellationToken);
        if (row is null)
        {
            return MeEndpoint.NoAccount();
        }

        LogConnected(logger);
        return TypedResults.Ok(CampusVirtualStatus.Of(row));
    }

    /// <summary>Forgets the student's connection: 204, also when there was none. The token itself stays valid on Campus
    /// Virtual until it expires (neither an app nor a student can revoke it there).</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Disconnect(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConnections connections, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await connections.DisconnectAsync(userId, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>The student's Campus Virtual deadlines (calendar action events) due from <paramref name="from"/> (default:
    /// now) to <paramref name="to"/> (default: two weeks later; at most a year), soonest first, at most
    /// <see cref="MaxEvents"/>.</summary>
    internal static Task<Results<Ok<IReadOnlyList<CampusVirtualDeadline>>, ProblemHttpResult>> Deadlines(DateTimeOffset? from,
        DateTimeOffset? to, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var start = from ?? time.GetUtcNow();
        var end = to ?? start + DefaultDeadlineSpan;
        if (end < start || end - start > MaxDeadlineSpan)
        {
            return Task.FromResult<Results<Ok<IReadOnlyList<CampusVirtualDeadline>>, ProblemHttpResult>>(TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Not a date range", detail: "to must be after from, by at most a year."));
        }

        return UseAsync<IReadOnlyList<CampusVirtualDeadline>>(principal, db, configuration, connections, loggers, async open =>
        {
            var events = await moodle.ReadAsync(open.Session, MoodleFunctions.ActionEvents, new MoodleParams()
                .Add("timesortfrom", start.ToUnixTimeSeconds()).Add("timesortto", end.ToUnixTimeSeconds()).Add("limitnum", MaxEvents),
                cancellationToken);
            return TypedResults.Ok(Activities.ParseDeadlines(events));
        }, cancellationToken);
    }

    /// <summary>The completion of every activity of a course the student can see.</summary>
    internal static Task<Results<Ok<IReadOnlyList<CampusVirtualCompletion>>, ProblemHttpResult>> Completion(long courseId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<CampusVirtualCompletion>>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await ReadCompletionAsync(moodle, open, courseId, cancellationToken)), cancellationToken);

    /// <summary>Marks an activity done or not done by hand, when a fresh read says Moodle allows it (manual completion,
    /// not automatic, not set by a teacher: 409 <c>campus-virtual-not-allowed</c> otherwise), and answers its completion
    /// read again. 404 when the course has no such activity for the student.</summary>
    internal static Task<Results<Ok<CampusVirtualCompletion>, ProblemHttpResult>> SetCompletion(long courseId, long cmid,
        SetCompletionRequest request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<CampusVirtualCompletion>(principal, db, configuration, connections, loggers, async open =>
        {
            var before = (await ReadCompletionAsync(moodle, open, courseId, cancellationToken)).FirstOrDefault(c => c.Cmid == cmid);
            if (before is null)
            {
                return NoActivity();
            }

            if (!before.CanMarkManually)
            {
                return CampusVirtualProblems.NotAllowed(null);
            }

            await moodle.WriteAsync(open.Session, MoodleFunctions.UpdateCompletionManually,
                new MoodleParams().Add("cmid", cmid).Add("completed", request.Done), cancellationToken);
            var after = (await ReadCompletionAsync(moodle, open, courseId, cancellationToken)).FirstOrDefault(c => c.Cmid == cmid);
            return after is null ? NoActivity() : TypedResults.Ok(after);
        }, cancellationToken);

    /// <summary>Every assignment the student can see, or those of one course (<paramref name="courseId"/>), with the rules
    /// a submission must follow.</summary>
    internal static Task<Results<Ok<IReadOnlyList<CampusVirtualAssignment>>, ProblemHttpResult>> AssignmentList(long? courseId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<CampusVirtualAssignment>>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await ReadAssignmentsAsync(moodle, open, courseId, cancellationToken)), cancellationToken);

    /// <summary>An assignment of a course, the student's submission, and what they may do now. 404 when the course has
    /// no such assignment for the student.</summary>
    internal static Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> Assignment(long courseId, long assignmentId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<CampusVirtualAssignmentDetail>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return NoAssignment();
            }

            return TypedResults.Ok(Detail(rules, await ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken), time.GetUtcNow()));
        }, cancellationToken);

    /// <summary>Submits the saved draft for grading; after it the student can't change it (clients confirm twice). Sent
    /// only when a fresh read offers it (a draft, drafts on, Moodle's <c>cansubmit</c>; 409 <c>campus-virtual-not-allowed</c>)
    /// and, when the assignment has a statement, it was accepted (400 <c>campus-virtual-invalid-input</c>,
    /// <c>statement</c>). Answers the assignment read again.</summary>
    internal static Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> SubmitForGrading(long courseId, long assignmentId,
        SubmitForGradingRequest request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        UseAsync<CampusVirtualAssignmentDetail>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return NoAssignment();
            }

            var before = await ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken);
            var actions = Assignments.Allowed(rules, before, time.GetUtcNow());
            if (!actions.SubmitForGrading)
            {
                return CampusVirtualProblems.NotAllowed(actions.Reason);
            }

            if (rules.Statement is not null && !request.AcceptStatement)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Statement)]);
            }

            await moodle.WriteAsync(open.Session, MoodleFunctions.SubmitForGrading,
                Assignments.SubmitForGradingParams(rules, request.AcceptStatement), cancellationToken);
            return TypedResults.Ok(Detail(rules, await ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken), time.GetUtcNow()));
        }, cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> with the student's connection, and turns Campus Virtual's failures into problems: no
    /// account 404, no key 503, no usable connection 409 <c>campus-virtual-reconnect</c>; a token Moodle refuses is
    /// forgotten (only that row: one stored meanwhile stays) and answers the same; Moodle unreachable or answering an
    /// error 502; a write it refused 422.
    /// </summary>
    internal static async Task<Results<Ok<T>, ProblemHttpResult>> UseAsync<T>(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, ILoggerFactory loggers,
        Func<OpenConnection, Task<Results<Ok<T>, ProblemHttpResult>>> work, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        if (await connections.OpenAsync(userId, cancellationToken) is not { } open)
        {
            return CampusVirtualProblems.Reconnect();
        }

        try
        {
            return await work(open);
        }
        catch (MoodleTokenRefusedException)
        {
            // Forgotten even when the client went away meanwhile: the token is dead either way.
            await connections.ForgetAsync(userId, open.Row.Nonce, CancellationToken.None);
            LogTokenRefused(loggers.CreateLogger(LogCategory));
            return CampusVirtualProblems.Reconnect();
        }
        catch (MoodleUnavailableException)
        {
            return CampusVirtualProblems.Unavailable();
        }
        catch (MoodleErrorException e)
        {
            return CampusVirtualProblems.Error(e);
        }
        catch (MoodleWriteRefusedException e)
        {
            return CampusVirtualProblems.WriteRefused(e);
        }
    }

    internal static async Task<IReadOnlyList<CampusVirtualCompletion>> ReadCompletionAsync(MoodleClient moodle, OpenConnection open,
        long courseId, CancellationToken cancellationToken) =>
        Activities.ParseCompletion(await moodle.ReadAsync(open.Session, MoodleFunctions.CompletionStatus,
            new MoodleParams().Add("courseid", courseId).Add("userid", open.Row.MoodleUserId), cancellationToken));

    internal static async Task<IReadOnlyList<CampusVirtualAssignment>> ReadAssignmentsAsync(MoodleClient moodle, OpenConnection open,
        long? courseId, CancellationToken cancellationToken)
    {
        var parameters = new MoodleParams();
        if (courseId is { } course)
        {
            parameters.AddList("courseids", [course]);
        }

        return Assignments.Parse(await moodle.ReadAsync(open.Session, MoodleFunctions.Assignments, parameters, cancellationToken));
    }

    internal static async Task<CampusVirtualAssignment?> FindAssignmentAsync(MoodleClient moodle, OpenConnection open, long courseId,
        long assignmentId, CancellationToken cancellationToken) =>
        (await ReadAssignmentsAsync(moodle, open, courseId, cancellationToken)).FirstOrDefault(a => a.Id == assignmentId && a.CourseId == courseId);

    internal static async Task<SubmissionState> ReadSubmissionAsync(MoodleClient moodle, OpenConnection open, long assignmentId,
        CancellationToken cancellationToken) =>
        Assignments.ParseSubmission(await moodle.ReadAsync(open.Session, MoodleFunctions.SubmissionStatus,
            new MoodleParams().Add("assignid", assignmentId), cancellationToken));

    internal static CampusVirtualAssignmentDetail Detail(CampusVirtualAssignment rules, SubmissionState state, DateTimeOffset now) =>
        new(rules, CampusVirtualSubmission.Of(state), Assignments.Allowed(rules, state, now));

    internal static ProblemHttpResult NoAssignment() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No such assignment", detail: "The course has no such assignment for this student on Campus Virtual.");

    private static ProblemHttpResult NoActivity() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No such activity", detail: "The course has no such activity for this student on Campus Virtual.");

    [LoggerMessage(EventId = 861, Level = LogLevel.Information, Message = "Campus Virtual connected")]
    private static partial void LogConnected(ILogger logger);

    [LoggerMessage(EventId = 862, Level = LogLevel.Information,
        Message = "Campus Virtual connect refused: the token's Moodle account isn't the linked UPT account")]
    private static partial void LogWrongAccount(ILogger logger);

    [LoggerMessage(EventId = 863, Level = LogLevel.Information, Message = "Campus Virtual refused a stored token: forgotten")]
    private static partial void LogTokenRefused(ILogger logger);
}
