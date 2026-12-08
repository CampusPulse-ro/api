using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Quizzes through the API (CampusPulse-ro/api#86; <see cref="CampusVirtualQuizzes"/>): the quiz panel and a finished
/// attempt's review. Errors as the other Campus Virtual endpoints.
/// </summary>
public static class QuizEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualQuizzes(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("/quizzes/{cmid:long}", Quiz).WithName("GetCampusVirtualQuiz").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet("/quizzes/{cmid:long}/attempts/{attemptId:long}/review", Review).WithName("GetCampusVirtualQuizReview")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapCampusVirtualQuizAttempts();
        return app;
    }

    /// <summary>A quiz: window, rules, where an attempt is taken, whether one may start now, the attempts (with whether
    /// their review is open), the best grade and the teacher's feedback for it.</summary>
    internal static Task<Results<Ok<CampusVirtualQuiz>, ProblemHttpResult>> Quiz(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualQuizzes quizzes, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuiz>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await quizzes.QuizAsync(open, await quizzes.FindAsync(open, cmid, cancellationToken), cancellationToken)),
            cancellationToken);

    /// <summary>A finished attempt's review: each question's text, the student's response, its state and mark, the
    /// feedback and the right answer, as the quiz's review options allow (409 <c>campus-virtual-review-unavailable</c>
    /// when they don't now).</summary>
    internal static Task<Results<Ok<CampusVirtualQuizReview>, ProblemHttpResult>> Review(long cmid, long attemptId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualQuizzes quizzes,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualQuizReview>(principal, db, configuration, connections, loggers, async open =>
        {
            var review = await quizzes.ReviewAsync(open, await quizzes.FindAsync(open, cmid, cancellationToken), attemptId, cancellationToken);
            return review is null ? CampusVirtualProblems.ReviewUnavailable() : TypedResults.Ok(review);
        }, cancellationToken);
}
