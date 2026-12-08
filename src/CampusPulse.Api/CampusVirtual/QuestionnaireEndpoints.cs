using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Where a page save goes: on to the next page (every required question answered) or back to the previous one.</summary>
public enum CampusVirtualQuestionnaireMove
{
    Next,
    Previous,
}

/// <summary>Body of <c>POST …/questionnaires/{cmid}/pages/{page}</c>: the page's answers (they replace what was saved on it)
/// and where to go.</summary>
public sealed record CampusVirtualQuestionnairePageSave(IReadOnlyList<CampusVirtualQuestionnaireAnswer>? Answers, CampusVirtualQuestionnaireMove Move);

/// <summary>Body of <c>POST …/questionnaires/{cmid}/submit</c>: the last page's number and answers, and <see cref="Confirm"/>
/// (the client's second confirmation step: a submitted response can't be changed).</summary>
public sealed record CampusVirtualQuestionnaireSubmit(int Page, IReadOnlyList<CampusVirtualQuestionnaireAnswer>? Answers, bool Confirm = false);

/// <summary>
/// Questionnaires through the API (CampusPulse-ro/api#103; <see cref="CampusVirtualQuestionnaires"/>). Errors as the other
/// Campus Virtual endpoints, plus: 409 <c>campus-virtual-not-allowed</c> with Moodle's own notice (closed, not open yet,
/// answered already) or why a page can't move that way; 409 <c>campus-virtual-questionnaire-unsupported</c> for a page the
/// API can't read (answer on Campus Virtual); 400 <c>campus-virtual-invalid-input</c> for answers that don't fit (each with
/// its <c>questionId</c>); 422 <c>campus-virtual-write-refused</c> when Moodle refused the page with its notice (nothing
/// saved). Pages aren't cached: they change with every save.
/// </summary>
public static class QuestionnaireEndpoints
{
    /// <summary>The largest body of a page save or a submit: a page of essays (well under nginx's 1 MB for ordinary calls).</summary>
    public const long MaxAnswersBodyBytes = 512 * 1024;

    public static IEndpointRouteBuilder MapCampusVirtualQuestionnaires(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");
        var answers = new RequestSizeLimitAttribute(MaxAnswersBodyBytes);
        const string Questionnaire = "/questionnaires/{cmid:long}";
        cv.MapGet(Questionnaire, Get).WithName("GetCampusVirtualQuestionnaire").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet(Questionnaire + "/pages/{page:int}", Page).WithName("GetCampusVirtualQuestionnairePage").WithReads();
        cv.MapPost(Questionnaire + "/pages/{page:int}", Save).WithName("SaveCampusVirtualQuestionnairePage").WithMetadata(answers).WithWrites();
        cv.MapPost(Questionnaire + "/submit", Submit).WithName("SubmitCampusVirtualQuestionnaire").WithMetadata(answers).WithWrites();
        cv.MapGet(Questionnaire + "/submissions/{submissionId:long}", Review).WithName("GetCampusVirtualQuestionnaireSubmission")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        return app;
    }

    /// <summary>The questionnaire: intro, whether the student may answer now and Moodle's reason when not, whether a response
    /// is in progress, the responses they submitted.</summary>
    internal static Task<Results<Ok<CampusVirtualQuestionnaire>, ProblemHttpResult>> Get(long cmid, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuestionnaires questionnaires, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuestionnaire>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await questionnaires.QuestionnaireAsync(open, await questionnaires.FindAsync(open, cmid, cancellationToken),
                cancellationToken)), cancellationToken);

    /// <summary>Page <paramref name="page"/> (from 1) with its questions and the answers saved so far. 404 for a page the
    /// questionnaire doesn't have.</summary>
    internal static Task<Results<Ok<CampusVirtualQuestionnairePage>, ProblemHttpResult>> Page(long cmid, int page, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuestionnaires questionnaires, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuestionnairePage>(principal, db, configuration, connections, loggers, async open =>
        {
            if (page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await questionnaires.PageAsync(open, await questionnaires.FindAsync(open, cmid, cancellationToken), page,
                cancellationToken));
        }, cancellationToken);

    /// <summary>Saves the page's answers (they replace what was saved on it) and moves to the next page (every required
    /// question answered) or the previous one. Answers the page Moodle moved to.</summary>
    internal static Task<Results<Ok<CampusVirtualQuestionnairePage>, ProblemHttpResult>> Save(long cmid, int page,
        CampusVirtualQuestionnairePageSave request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, CampusVirtualQuestionnaires questionnaires, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuestionnairePage>(principal, db, configuration, connections, loggers, async open =>
        {
            if (page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await questionnaires.SaveAsync(open, await questionnaires.FindAsync(open, cmid, cancellationToken), page,
                request.Answers ?? [], request.Move == CampusVirtualQuestionnaireMove.Next, cancellationToken));
        }, cancellationToken);

    /// <summary>Saves the last page and submits the response (with <c>confirm</c>; it can't be undone). Answers the
    /// questionnaire read again.</summary>
    internal static Task<Results<Ok<CampusVirtualQuestionnaire>, ProblemHttpResult>> Submit(long cmid, CampusVirtualQuestionnaireSubmit request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuestionnaires questionnaires, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuestionnaire>(principal, db, configuration, connections, loggers, async open =>
        {
            if (!request.Confirm)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]);
            }

            if (request.Page < 1)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await questionnaires.SubmitAsync(open, await questionnaires.FindAsync(open, cmid, cancellationToken),
                request.Page, request.Answers ?? [], cancellationToken));
        }, cancellationToken);

    /// <summary>One of the student's submitted responses with every answer, when the questionnaire lets them read it back.</summary>
    internal static Task<Results<Ok<CampusVirtualQuestionnaireReview>, ProblemHttpResult>> Review(long cmid, long submissionId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualQuestionnaires questionnaires, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuestionnaireReview>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await questionnaires.ReviewAsync(open, await questionnaires.FindAsync(open, cmid, cancellationToken), submissionId,
                cancellationToken)), cancellationToken);
}
