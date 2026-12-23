using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Timetable;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Choices, group choices (lab slots) and sign-ups through the API (CampusPulse-ro/api#86; <see cref="CampusVirtualChoices"/>).
/// Errors as the other Campus Virtual endpoints; a write Campus Virtual wouldn't take is 409 <c>campus-virtual-not-allowed</c>
/// (with <c>reason</c>), a place taken meanwhile 409 <c>campus-virtual-choice-full</c>.
/// </summary>
public static class ChoiceEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualChoices(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("/choices/{cmid:long}", Choice).WithName("GetCampusVirtualChoice").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPut("/choices/{cmid:long}/answer", Answer).WithName("AnswerCampusVirtualChoice").WithWrites();
        cv.MapDelete("/choices/{cmid:long}/answer", Remove).WithName("RemoveCampusVirtualChoiceAnswer").WithWrites();
        cv.MapGet("/signups", Signups).WithName("GetCampusVirtualSignups").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        return app;
    }

    /// <summary>A choice or group choice: window, settings, options (capacity, taken, full, the student's own, the slot its
    /// name gives and the student's classes at that time), and what the student may do now.</summary>
    internal static async Task<Results<Ok<CampusVirtualChoice>, ProblemHttpResult>> Choice(long cmid, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChoices choices,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var student = await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken);
        return await CampusVirtualEndpoints.UseAsync<CampusVirtualChoice>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await choices.ChoiceAsync(open, await choices.FindAsync(open, cmid, cancellationToken), student, cancellationToken)),
            cancellationToken);
    }

    /// <summary>Answers the choice (a group choice: joins that group), when a fresh read says it is open, the options are
    /// the choice's and not full, as many as it takes (one for a group choice), and an answer may be changed. Answers the
    /// choice read again.</summary>
    internal static async Task<Results<Ok<CampusVirtualChoice>, ProblemHttpResult>> Answer(long cmid, CampusVirtualChoiceAnswer request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualChoices choices, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var student = await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken);
        return await CampusVirtualEndpoints.UseAsync<CampusVirtualChoice>(principal, db, configuration, connections, loggers, async open =>
        {
            var (choice, refusal) = await choices.AnswerAsync(open, cmid, request.OptionIds ?? [], student, cancellationToken);
            return choice is not null ? TypedResults.Ok(choice) : refusal!.ToProblem();
        }, cancellationToken);
    }

    /// <summary>Withdraws the student's answer (a group choice: leaves that group), when a fresh read says it is open,
    /// answered, and may be changed. Answers the choice read again.</summary>
    internal static async Task<Results<Ok<CampusVirtualChoice>, ProblemHttpResult>> Remove(long cmid, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChoices choices,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var student = await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken);
        return await CampusVirtualEndpoints.UseAsync<CampusVirtualChoice>(principal, db, configuration, connections, loggers, async open =>
        {
            var (choice, refusal) = await choices.RemoveAsync(open, cmid, student, cancellationToken);
            return choice is not null ? TypedResults.Ok(choice) : refusal!.ToProblem();
        }, cancellationToken);
    }

    /// <summary>The open and upcoming sign-ups (choices and group choices) of the student's current courses, or of
    /// <c>course</c>. <paramref name="fresh"/> false, for a screen that opens: as read in the last ten minutes (<c>asOf</c>), much faster. Without
    /// it, or true (pull to refresh): read now. Free places are the sign-up's own (<c>GET …/choices/{cmid}</c>), always read now.</summary>
    internal static Task<Results<Ok<CampusVirtualSignups>, ProblemHttpResult>> Signups(long? course, bool? fresh, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChoices choices,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualSignups>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await choices.SignupsAsync(open, course, fresh ?? true, cancellationToken)), cancellationToken);
}
