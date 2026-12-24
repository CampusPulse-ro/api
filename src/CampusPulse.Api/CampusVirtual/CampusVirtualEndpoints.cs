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

/// <summary>Body of <c>GET</c> and <c>PUT /me/campus-virtual</c>, never the token. <see cref="Status"/>:
/// <c>connected</c>; <c>notConnected</c> (never, or the student disconnected: the apps say "Connect");
/// <c>reconnect</c> (Campus Virtual refused the token, it expired: "Your access expired, connect again").
/// <see cref="Connected"/> is <c>status == connected</c>. <see cref="MoodleUser"/>: whose Campus Virtual account (also
/// for <c>reconnect</c>). <see cref="ConnectedAt"/> and <see cref="ExpiresAt"/> (the latest the token can expire; it can
/// die sooner: the official Moodle app shares the token and may have made it earlier) only when connected;
/// <see cref="RefusedAt"/> only for <c>reconnect</c>.</summary>
public sealed record CampusVirtualStatus(CampusVirtualConnectionStatus Status, bool Connected, CampusVirtualMoodleUser? MoodleUser,
    DateTimeOffset? ConnectedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RefusedAt)
{
    internal static CampusVirtualStatus Of(CampusVirtualConnection? row, CampusVirtualConnectionStatus status) => row is null
        ? new CampusVirtualStatus(CampusVirtualConnectionStatus.NotConnected, false, null, null, null, null)
        : status == CampusVirtualConnectionStatus.Connected
            ? new CampusVirtualStatus(status, true, MoodleUserOf(row), row.ConnectedAt, row.ExpiresAt, null)
            : new CampusVirtualStatus(status, false, MoodleUserOf(row), null, null, row.RefusedAt);

    private static CampusVirtualMoodleUser MoodleUserOf(CampusVirtualConnection row) =>
        new(row.MoodleUserId, row.MoodleUsername, row.MoodleFullName);
}

/// <summary>Body of <c>PUT /me/campus-virtual</c>: what Moodle's launch flow handed the client, the base64 payload of
/// its <c>&lt;scheme&gt;://token=</c> redirect (or that whole redirect), or the bare token.</summary>
public sealed record ConnectCampusVirtualRequest(string Token);

/// <summary>Body of <c>PUT /me/campus-virtual/courses/{courseId}/completion/{cmid}</c>: done or not done.</summary>
public sealed record SetCompletionRequest(bool Done);

/// <summary>Body of <c>POST …/submission/submit-for-grading</c>: the student accepted the assignment's statement (needed
/// when it has one), and the <see cref="ModifiedAt"/> of the submission they confirmed on: when it isn't the version there any
/// more, nothing is submitted (409 <c>campus-virtual-submission-changed</c>). Without it, whatever is there is.
/// <see cref="Confirm"/>: the student confirmed what can't be undone. Send true; it becomes required once every app does.</summary>
public sealed record SubmitForGradingRequest(bool AcceptStatement = false, DateTimeOffset? ModifiedAt = null, bool? Confirm = null);

/// <summary>The group a group assignment is handed in with: its <see cref="Name"/> (null when Campus Virtual doesn't give it).
/// <see cref="IsDefault"/>: the student is in no group or in several, so they hand in together with everyone else who is (Moodle's
/// "default group"). <see cref="WaitingFor"/>: how many members still have to submit before it counts as submitted (0 when one
/// is enough); <see cref="SubmittedByYou"/>: the student has.</summary>
public sealed record CampusVirtualSubmissionGroup(string? Name, bool IsDefault, int WaitingFor, bool SubmittedByYou);

/// <summary>The student's own submission; on a group assignment their group's, with <see cref="Group"/>. <see cref="Text"/>: the online text as plain text (one line per paragraph).
/// <see cref="TextHasEmbeddedFiles"/>: it has images or other media (pasted on the website), which changing it from here would
/// drop, so the text is changed on Campus Virtual only; changing the files keeps it as it is. <see cref="TextHasFormatting"/>: it
/// has more than paragraphs and line breaks (bold, a list, a link): a changed text is saved without them, so say so before a save;
/// the text sent as it was read, or not at all, keeps them.</summary>
public sealed record CampusVirtualSubmission(CampusVirtualSubmissionStatus Status, bool CanEdit, bool CanSubmit, bool Locked, bool Graded,
    string? GradingStatus, DateTimeOffset? ModifiedAt, DateTimeOffset? ExtensionDueAt, string Text, bool TextHasEmbeddedFiles, bool TextHasFormatting,
    IReadOnlyList<CampusVirtualSubmittedFile> Files, CampusVirtualSubmissionGroup? Group)
{
    internal static CampusVirtualSubmission Of(SubmissionState s, CampusVirtualSubmissionGroup? group) => new(s.Status, s.CanEdit, s.CanSubmit, s.Locked,
        s.Graded, s.GradingStatus, s.ModifiedAt, s.ExtensionDueAt, s.Text, s.TextHasEmbeddedFiles, s.TextHasFormatting, s.Files, group);
}

/// <summary>Where the teacher's grade on the latest attempt is, as far as the student may know: <see cref="NotGraded"/>;
/// <see cref="InMarking"/> (a marking workflow: being marked or reviewed); <see cref="NotReleased"/> (graded, but Moodle shows
/// the student no grade yet: a marking workflow not released, or the grade hidden in the gradebook, maybe until a date);
/// <see cref="Graded"/> (shown: the feedback).</summary>
public enum CampusVirtualGradeState
{
    NotGraded,
    InMarking,
    NotReleased,
    Graded,
}

/// <summary>An assignment, the student's submission, and what they may do now (checked again at every write).
/// <see cref="Feedback"/>: the teacher's grade and feedback on the latest attempt, when Moodle shows the student any (for a
/// reopened assignment, the grade is the gradebook's: the last graded attempt's); <see cref="GradeState"/>: whether it is
/// graded when there is no feedback to show (not graded, being marked, or graded and not released);
/// <see cref="PreviousAttempts"/>: the earlier attempts of a reopened assignment, newest first, each with its own feedback.</summary>
public sealed record CampusVirtualAssignmentDetail(CampusVirtualAssignment Assignment, CampusVirtualSubmission Submission,
    CampusVirtualActions Actions, CampusVirtualAssignmentFeedback? Feedback, CampusVirtualGradeState GradeState,
    IReadOnlyList<CampusVirtualPreviousAttempt> PreviousAttempts);

/// <summary>
/// Campus Virtual through the API (CampusPulse-ro/api#86): the student's connection (<c>/me/campus-virtual</c>) and what
/// the apps show from it, read and written with the token the API keeps (<see cref="CampusVirtualConnections"/>), only
/// through <see cref="MoodleFunctions"/>' lists. Every endpoint needs an account (404 <c>account-gone</c>), counts
/// against the student's Campus Virtual bucket on top of the general limits, and answers 503
/// <c>campus-virtual-not-configured</c> on a server without a key. Without a connection, 409
/// <c>campus-virtual-not-connected</c>; when Campus Virtual refused the stored token (now or before), 409
/// <c>campus-virtual-reconnect</c>: the token is dropped and the refusal remembered until the student connects again. 502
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
            .WithMetadata(SaveSubmissionForm.Metadata)
            .Produces<CampusVirtualAssignmentDetail>()
            .WithWrites()
            .WithRequestTimeout(CampusVirtualSetup.UploadTimeoutPolicy);

        cv.MapPost("/courses/{courseId:long}/assignments/{assignmentId:long}/submission/submit-for-grading", SubmitForGrading)
            .WithName("SubmitCampusVirtualSubmissionForGrading")
            .WithWrites();

        cv.MapGet("/courses/{courseId:long}/assignments/{assignmentId:long}/comments", SubmissionComments.List)
            .WithName("GetCampusVirtualSubmissionComments")
            .WithHttpCaching(HttpCacheScope.PerStudent)
            .WithReads();

        cv.MapPost("/courses/{courseId:long}/assignments/{assignmentId:long}/comments", SubmissionComments.Add)
            .WithName("AddCampusVirtualSubmissionComment")
            .WithWrites();

        cv.MapDelete("/courses/{courseId:long}/assignments/{assignmentId:long}/comments/{commentId:long}", SubmissionComments.Delete)
            .WithName("DeleteCampusVirtualSubmissionComment")
            .WithWrites();

        return app;
    }

    internal static RouteHandlerBuilder WithReads(this RouteHandlerBuilder builder) => builder
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    internal static RouteHandlerBuilder WithWrites(this RouteHandlerBuilder builder) => builder
        .ProducesProblemWith(StatusCodes.Status400BadRequest, OpenApiProblems.CampusVirtualInvalidInputProblem)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.CampusVirtualNotAllowedProblem)
        .ProducesProblemWith(StatusCodes.Status422UnprocessableEntity, OpenApiProblems.CampusVirtualWriteRefusedProblem)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    /// <summary>The stored connection and where it stands (no call to Campus Virtual). A token that can't be decrypted
    /// here is dropped: <c>reconnect</c>.</summary>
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

        var (row, status) = await connections.FindAsync(userId, cancellationToken);
        return TypedResults.Ok(CampusVirtualStatus.Of(row, status));
    }

    /// <summary>
    /// Connects Campus Virtual with what the launch flow handed the client (<see cref="ConnectCampusVirtualRequest"/>).
    /// The token is checked with <c>core_webservice_get_site_info</c> and kept only when that Moodle account is the UPT
    /// account linked to this account: the same email (its own record, <c>core_user_get_users_by_field</c>), or, when
    /// Moodle gives none, the username rule (<see cref="CampusVirtualToken.IsUptAccount"/>). 409 <c>campus-virtual-needs-upt</c>
    /// without one, <c>campus-virtual-wrong-account</c> for another. 422 <c>campus-virtual-token-invalid</c> for a token
    /// that isn't one or that Moodle refuses. Connecting again replaces what was stored.
    /// </summary>
    internal static async Task<Results<Ok<CampusVirtualStatus>, ProblemHttpResult>> Connect(ConnectCampusVirtualRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, CampusVirtualRelease release, ILoggerFactory loggers, CancellationToken cancellationToken)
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

        var session = new MoodleSession(userId, token);
        JsonElement info;
        string? moodleEmail;
        try
        {
            info = await moodle.ReadAsync(session, MoodleFunctions.SiteInfo, null, cancellationToken);
            if (MoodleJson.Number(info, "userid") is not { } siteUserId || siteUserId <= 0 || MoodleJson.String(info, "username") is null)
            {
                return CampusVirtualProblems.TokenInvalid();
            }

            release.Seen(info);

            // The account's own email, to match the linked UPT account exactly (its username is the fallback).
            moodleEmail = await moodle.ReadOwnEmailAsync(session, siteUserId, cancellationToken);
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
        var moodleUserId = MoodleJson.Number(info, "userid")!.Value;
        var username = MoodleJson.String(info, "username")!;
        if (!CampusVirtualToken.IsUptAccount(username, moodleEmail, upt.Email))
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
        return TypedResults.Ok(CampusVirtualStatus.Of(row, CampusVirtualConnectionStatus.Connected));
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
    /// <see cref="MaxEvents"/>; an assignment's with the student's remembered extension (no call of its own). With the assignments that
    /// the timeline leaves out though they are ahead and not handed in (<see cref="CampusVirtualDeadlinesLeftOut"/>, api#250): those come on
    /// top of the <see cref="MaxEvents"/>, never after a full answer's last event.</summary>
    internal static Task<Results<Ok<IReadOnlyList<CampusVirtualDeadline>>, ProblemHttpResult>> Deadlines(DateTimeOffset? from,
        DateTimeOffset? to, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, CampusVirtualAssignmentExtensions extensions, CampusVirtualDeadlinesLeftOut leftOut,
        TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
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
            var timeline = Activities.ParseDeadlines(events);
            timeline = await leftOut.AddAsync(open, timeline, full: timeline.Count >= MaxEvents, start, end, cancellationToken);
            return TypedResults.Ok(await extensions.WithExtensionsAsync(open.Session.UserId, timeline, cancellationToken));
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
        MoodleClient moodle, CampusVirtualAssignmentExtensions extensions, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<CampusVirtualAssignment>>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await extensions.WithExtensionsAsync(open.Session.UserId, await ReadAssignmentsAsync(moodle, open, courseId,
                cancellationToken), cancellationToken)), cancellationToken);

    /// <summary>An assignment of a course, the student's submission, what they may do now, and the teacher's grade and
    /// feedback (<see cref="ReadDetailAsync"/>). 404 when the course has no such assignment for the student.</summary>
    internal static Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> Assignment(long courseId, long assignmentId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, CampusVirtualFiles files, CampusVirtualAssignmentExtensions extensions, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        UseAsync<CampusVirtualAssignmentDetail>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return NoAssignment();
            }

            return TypedResults.Ok(await ReadDetailAsync(moodle, open, rules, files, extensions, time.GetUtcNow(), cancellationToken));
        }, cancellationToken);

    /// <summary>Submits the saved draft for grading; after it the student can't change it (clients confirm twice). Sent
    /// only when a fresh read offers it (a draft, drafts on, Moodle's <c>cansubmit</c>; 409 <c>campus-virtual-not-allowed</c>)
    /// and, when the assignment has a statement, it was accepted (400 <c>campus-virtual-invalid-input</c>,
    /// <c>statement</c>). 409 <c>campus-virtual-submission-changed</c> when the draft isn't the one the student confirmed on.
    /// Answers the assignment read again.</summary>
    internal static Task<Results<Ok<CampusVirtualAssignmentDetail>, ProblemHttpResult>> SubmitForGrading(long courseId, long assignmentId,
        SubmitForGradingRequest request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, MoodleClient moodle, CampusVirtualFiles files, CampusVirtualAssignmentExtensions extensions,
        SubmissionLocks locks, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        UseAsync<CampusVirtualAssignmentDetail>(principal, db, configuration, connections, loggers, async open =>
        {
            if (request.Confirm == false)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]);
            }

            using var turn = await locks.EnterAsync(open.Session.UserId, assignmentId, cancellationToken);
            var rules = await FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return NoAssignment();
            }

            var before = await ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken);
            if (request.ModifiedAt is { } seen && before.ChangedSince(seen))
            {
                return CampusVirtualProblems.SubmissionChanged();
            }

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
            if (request.Confirm is null)
            {
                LogUnconfirmed(loggers.CreateLogger(LogCategory)); // none for a while: confirm can be required
            }

            return TypedResults.Ok(await ReadDetailAsync(moodle, open, rules, files, extensions, time.GetUtcNow(), cancellationToken));
        }, cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> with the student's connection, and turns Campus Virtual's failures into problems: no
    /// account 404, no key 503, no connection 409 <c>campus-virtual-not-connected</c>, a refused one 409
    /// <c>campus-virtual-reconnect</c>; a token Moodle refuses now is dropped (only that one: a token stored meanwhile
    /// stays) and answers the same; Moodle unreachable or answering an error 502; a write it refused 422. After a write that was
    /// made, any of these is 502 <c>campus-virtual-written</c> (CampusPulse-ro/api#176); any problem of a request that wrote more than
    /// once says <c>mayBeWritten</c> when an earlier write was made (CampusPulse-ro/api#182).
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

        var (connection, status) = await connections.OpenAsync(userId, cancellationToken);
        if (connection is not { } open)
        {
            return status == CampusVirtualConnectionStatus.Reconnect ? CampusVirtualProblems.Reconnect() : CampusVirtualProblems.NotConnected();
        }

        // The student uses the app: the poller looks more often for a while.
        await NotificationEndpoints.TouchAsync(db, userId, cancellationToken);
        var answer = await AnswerAsync(userId, open, connections, loggers, work);
        if (open.Session.Writing.MayBeWritten && answer.Result is ProblemHttpResult problem)
        {
            problem.ProblemDetails.Extensions[CampusVirtualProblems.MayBeWritten] = true;
        }

        return answer;
    }

    /// <summary><paramref name="work"/>'s answer, or the problem its failure is.</summary>
    private static async Task<Results<Ok<T>, ProblemHttpResult>> AnswerAsync<T>(Guid userId, OpenConnection open, CampusVirtualConnections connections,
        ILoggerFactory loggers, Func<OpenConnection, Task<Results<Ok<T>, ProblemHttpResult>>> work)
    {
        try
        {
            return await work(open);
        }
        catch (Exception e) when (open.Session.Writing.Made && e is MoodleTokenRefusedException or MoodleUnavailableException or MoodleErrorException
            or CampusVirtualNoAccessException or CampusVirtualNotFoundException)
        {
            if (e is MoodleTokenRefusedException)
            {
                await connections.RefuseAsync(userId, open.Row.Nonce!, CancellationToken.None);
                LogTokenRefused(loggers.CreateLogger(LogCategory));
            }

            LogWritten(loggers.CreateLogger(LogCategory), e.GetType().Name);
            return CampusVirtualProblems.Written();
        }
        catch (MoodleTokenRefusedException)
        {
            // Dropped even when the client went away meanwhile: the token is dead either way.
            await connections.RefuseAsync(userId, open.Row.Nonce!, CancellationToken.None);
            LogTokenRefused(loggers.CreateLogger(LogCategory));
            return CampusVirtualProblems.Reconnect();
        }
        catch (MoodleUnavailableException)
        {
            return open.Session.Writing.MayBeWritten ? CampusVirtualProblems.WriteUnknown() : CampusVirtualProblems.Unavailable();
        }
        catch (MoodleErrorException e)
        {
            return CampusVirtualProblems.Error(e);
        }
        catch (MoodleWriteRefusedException e)
        {
            return CampusVirtualProblems.WriteRefused(e);
        }
        catch (CampusVirtualNoAccessException e)
        {
            return CampusVirtualProblems.NoAccess(e.HistoryAvailable);
        }
        catch (CampusVirtualNotFoundException)
        {
            return CampusVirtualProblems.NotFound();
        }
        catch (CampusVirtualProblemException e)
        {
            return e.Problem;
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

    /// <summary>The submission with its files registered for the student (<see cref="CampusVirtualSubmittedFile.FileId"/>):
    /// the file proxy serves them, and a save may keep them. Its extension (or none) is remembered for the lists
    /// (<see cref="CampusVirtualAssignmentExtensions"/>).</summary>
    internal static async Task<SubmissionState> ReadSubmissionAsync(MoodleClient moodle, OpenConnection open, CampusVirtualAssignment rules,
        CampusVirtualFiles files, CampusVirtualAssignmentExtensions extensions, CancellationToken cancellationToken)
    {
        var state = await ReadSubmissionAsync(moodle, open, rules.Id, cancellationToken);
        await extensions.RecordAsync(open, rules, state.ExtensionDueAt, cancellationToken);
        var sources = state.Sources ?? [];
        var registered = state.Files.Select((f, i) => i < sources.Count && sources[i].Url is { } url
                ? f with { FileId = files.Register(open.Session.UserId, rules.CourseId, url, f.Name, f.MimeType, f.Bytes, sources[i].ModifiedAt)?.FileId }
                : f)
            .ToList();
        await files.SaveAsync(cancellationToken);
        return state with { Files = registered };
    }

    /// <summary>
    /// The assignment as the apps get it: the submission (its files registered, <see cref="ReadSubmissionAsync(MoodleClient,
    /// OpenConnection, CampusVirtualAssignment, CampusVirtualFiles, CancellationToken)"/>), what the student may do now, and
    /// the teacher's feedback (<see cref="AssignmentFeedback"/>) with its files registered too. When Moodle shows a grade,
    /// its numbers come from the course's grade report (one more read, only then): the same item the course's grades give,
    /// so they agree with Moodle's text even after an override in the gradebook. A report Moodle refuses leaves the
    /// numbers out, never the assignment.
    /// </summary>
    internal static async Task<CampusVirtualAssignmentDetail> ReadDetailAsync(MoodleClient moodle, OpenConnection open, CampusVirtualAssignment rules,
        CampusVirtualFiles files, CampusVirtualAssignmentExtensions extensions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = await ReadSubmissionAsync(moodle, open, rules, files, extensions, cancellationToken);
        CampusVirtualGradeValue? gradebook = null;
        if (state.Feedback?.GradeDisplay is not null && rules.Grading != CampusVirtualGrading.None)
        {
            try
            {
                gradebook = AssignmentFeedback.GradebookValue(await moodle.ReadAsync(open.Session, MoodleFunctions.GradeItems,
                    new MoodleParams().Add("courseid", rules.CourseId).Add("userid", open.Row.MoodleUserId), cancellationToken), rules);
            }
            catch (MoodleErrorException)
            {
                // Moodle's text without the numbers rather than no assignment (a course that shows students no grade report).
            }
        }

        var userId = open.Session.UserId;
        var feedback = AssignmentFeedback.Resolve(state.Feedback, rules, gradebook, files, userId);
        var previous = (state.PreviousAttempts ?? []).Select(a => AssignmentFeedback.ResolveAttempt(a, rules, files, userId)).ToList();
        await files.SaveAsync(cancellationToken);
        return Detail(rules, state, now, feedback, previous, rules.GroupWork ? await GroupAsync(moodle, open, rules, state.Group, cancellationToken) : null);
    }

    /// <summary>The group of a group assignment, with its name (one more read, only then); without it when Moodle doesn't say.</summary>
    private static async Task<CampusVirtualSubmissionGroup> GroupAsync(MoodleClient moodle, OpenConnection open, CampusVirtualAssignment rules,
        SubmissionGroup? group, CancellationToken cancellationToken)
    {
        string? name = null;
        if (group?.Id is { } id)
        {
            try
            {
                var groups = await moodle.ReadAsync(open.Session, MoodleFunctions.ActivityAllowedGroups, new MoodleParams().Add("cmid", rules.Cmid),
                    cancellationToken);
                name = MoodleJson.Array(groups, "groups").Where(g => MoodleJson.Number(g, "id") == id)
                    .Select(g => MoodleText.Formatted(MoodleJson.String(g, "name") ?? "")).FirstOrDefault(n => n.Length > 0);
            }
            catch (MoodleErrorException)
            {
                // Its work without its name rather than no assignment.
            }
        }

        // Nobody has started: Moodle says nothing about the group yet.
        return new CampusVirtualSubmissionGroup(name, group is { Id: null }, group?.WaitingFor ?? 0, group?.SubmittedByYou == true);
    }

    internal static CampusVirtualAssignmentDetail Detail(CampusVirtualAssignment rules, SubmissionState state, DateTimeOffset now,
        CampusVirtualAssignmentFeedback? feedback, IReadOnlyList<CampusVirtualPreviousAttempt> previous, CampusVirtualSubmissionGroup? group = null) =>
        new(rules with { ExtensionDue = state.ExtensionDueAt }, CampusVirtualSubmission.Of(state, group), Assignments.Allowed(rules, state, now), feedback,
            GradeStateOf(state.GradingStatus, feedback is not null), previous);

    /// <summary>
    /// The grade's state from Moodle's grading status (<c>lastattempt.gradingstatus</c>) and whether it showed the student
    /// feedback. Measured on the lab: a marking workflow's states (<c>notmarked</c>, <c>inmarking</c>, <c>readyforreview</c>,
    /// <c>inreview</c>, <c>readyforrelease</c>, <c>released</c>) come as they are, without feedback until released; a grade
    /// hidden in the gradebook is <c>graded</c> without feedback.
    /// </summary>
    public static CampusVirtualGradeState GradeStateOf(string? gradingStatus, bool feedbackShown) =>
        feedbackShown ? CampusVirtualGradeState.Graded
        : gradingStatus switch
        {
            "inmarking" or "readyforreview" or "inreview" => CampusVirtualGradeState.InMarking,
            "readyforrelease" or "released" or "graded" => CampusVirtualGradeState.NotReleased,
            _ => CampusVirtualGradeState.NotGraded,
        };

    internal static ProblemHttpResult NoAssignment() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No such assignment", detail: "The course has no such assignment for this student on Campus Virtual.");

    private static ProblemHttpResult NoActivity() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No such activity", detail: "The course has no such activity for this student on Campus Virtual.");

    [LoggerMessage(EventId = 861, Level = LogLevel.Information, Message = "Campus Virtual connected")]
    private static partial void LogConnected(ILogger logger);

    [LoggerMessage(EventId = 862, Level = LogLevel.Information,
        Message = "Campus Virtual connect refused: the token's Moodle account isn't the linked UPT account")]
    private static partial void LogWrongAccount(ILogger logger);

    [LoggerMessage(EventId = 866, Level = LogLevel.Information, Message = "Campus Virtual made a write, but the page wasn't read again: {Reason}")]
    private static partial void LogWritten(ILogger logger, string reason);

    [LoggerMessage(EventId = 865, Level = LogLevel.Information, Message = "Submitted for grading by an app that doesn't send confirm")]
    private static partial void LogUnconfirmed(ILogger logger);

    [LoggerMessage(EventId = 863, Level = LogLevel.Information, Message = "Campus Virtual refused a stored token: dropped")]
    private static partial void LogTokenRefused(ILogger logger);
}
