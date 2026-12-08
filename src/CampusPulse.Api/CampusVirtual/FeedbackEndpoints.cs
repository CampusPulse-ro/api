using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Where a feedback page save goes: on to the next page (every required item answered) or back.</summary>
public enum CampusVirtualFeedbackMove
{
    Next,
    Previous,
}

/// <summary>Body of <c>POST …/feedbacks/{cmid}/pages/{page}</c>: the page's answers (they replace what was saved on it) and
/// where to go.</summary>
public sealed record CampusVirtualFeedbackPageSave(IReadOnlyList<CampusVirtualFeedbackAnswer>? Answers, CampusVirtualFeedbackMove Move);

/// <summary>Body of <c>POST …/feedbacks/{cmid}/submit</c>: the last page's number and answers, and <see cref="Confirm"/>
/// (the client's second confirmation step: submitted answers can't be changed).</summary>
public sealed record CampusVirtualFeedbackSubmit(int Page, IReadOnlyList<CampusVirtualFeedbackAnswer>? Answers, bool Confirm = false);

/// <summary>
/// Feedback activities through the API (CampusPulse-ro/api#103; <see cref="CampusVirtualFeedbacks"/>). Errors as the other
/// Campus Virtual endpoints, plus: 409 <c>campus-virtual-not-allowed</c> (<c>reason</c>: not open, closed, submitted) or why
/// a page can't move that way; 409 <c>campus-virtual-feedback-unsupported</c> for an item the API doesn't know (answer on
/// Campus Virtual); 400 <c>campus-virtual-invalid-input</c> for answers that don't fit (each with its <c>questionId</c>: the
/// item); 422 <c>campus-virtual-write-refused</c> when Moodle didn't take the page (nothing saved). Pages aren't cached: they
/// change with every save.
/// </summary>
public static class FeedbackEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualFeedbacks(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");
        var answers = new RequestSizeLimitAttribute(QuestionnaireEndpoints.MaxAnswersBodyBytes);
        const string Feedback = "/feedbacks/{cmid:long}";
        cv.MapGet(Feedback, Get).WithName("GetCampusVirtualFeedback").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet(Feedback + "/pages/{page:int}", Page).WithName("GetCampusVirtualFeedbackPage").WithReads();
        cv.MapPost(Feedback + "/pages/{page:int}", Save).WithName("SaveCampusVirtualFeedbackPage").WithMetadata(answers).WithWrites();
        cv.MapPost(Feedback + "/submit", Submit).WithName("SubmitCampusVirtualFeedback").WithMetadata(answers).WithWrites();
        return app;
    }

    /// <summary>The activity: intro, settings, window, whether the student may answer now (and why not), whether they
    /// submitted and when, whether answers are saved on its pages.</summary>
    internal static Task<Results<Ok<CampusVirtualFeedback>, ProblemHttpResult>> Get(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualFeedbacks feedbacks, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualFeedback>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await feedbacks.FeedbackAsync(open, await feedbacks.FindAsync(open, cmid, cancellationToken), cancellationToken)),
            cancellationToken);

    /// <summary>Page <paramref name="page"/> (from 1) with its items and the answers saved so far. 404 for a page the activity
    /// doesn't have.</summary>
    internal static Task<Results<Ok<CampusVirtualFeedbackPage>, ProblemHttpResult>> Page(long cmid, int page, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualFeedbacks feedbacks,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualFeedbackPage>(principal, db, configuration, connections, loggers, async open =>
        {
            if (page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await feedbacks.PageAsync(open, await feedbacks.FindAsync(open, cmid, cancellationToken), page, cancellationToken));
        }, cancellationToken);

    /// <summary>Saves the page's answers (they replace what was saved on it) and moves to the next page with items (every
    /// required item answered; not from the last page: submit it) or back. Answers the page Moodle moved to.</summary>
    internal static Task<Results<Ok<CampusVirtualFeedbackPage>, ProblemHttpResult>> Save(long cmid, int page, CampusVirtualFeedbackPageSave request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualFeedbacks feedbacks, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualFeedbackPage>(principal, db, configuration, connections, loggers, async open =>
        {
            if (page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await feedbacks.SaveAsync(open, await feedbacks.FindAsync(open, cmid, cancellationToken), page, request.Answers ?? [],
                request.Move == CampusVirtualFeedbackMove.Next, cancellationToken));
        }, cancellationToken);

    /// <summary>Saves the last page and submits the answers (with <c>confirm</c>; it can't be undone). Answers the activity
    /// read again and the page Moodle shows after submitting.</summary>
    internal static Task<Results<Ok<CampusVirtualFeedbackSubmitted>, ProblemHttpResult>> Submit(long cmid, CampusVirtualFeedbackSubmit request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualFeedbacks feedbacks, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualFeedbackSubmitted>(principal, db, configuration, connections, loggers, async open =>
        {
            if (!request.Confirm)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]);
            }

            if (request.Page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await feedbacks.SubmitAsync(open, await feedbacks.FindAsync(open, cmid, cancellationToken), request.Page,
                request.Answers ?? [], cancellationToken));
        }, cancellationToken);
}
