using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Users;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// "Remind me" for a quiz or a sign-up that hasn't opened (CampusPulse-ro/api#99; <see cref="CampusVirtualWatches"/>):
/// the student's watches, adding one (checked against a fresh read of Campus Virtual), removing one. The notices come
/// through the inbox and push (kinds <c>quizOpens</c>, <c>signupOpens</c>; the <c>reminders</c> setting).
/// </summary>
public static class WatchEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualWatches(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");
        cv.MapGet("/watches", List).WithName("GetCampusVirtualWatches").ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);
        cv.MapPost("/watches", Add).WithName("WatchCampusVirtualActivity").WithReads()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.CampusVirtualWatchProblem);
        cv.MapDelete("/watches", Remove).WithName("UnwatchCampusVirtualActivity").ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        return app;
    }

    /// <summary>The student's watches, the soonest opening first; a watch that notified stays a day (with
    /// <c>notifiedAt</c>). No call to Campus Virtual.</summary>
    internal static async Task<Results<Ok<CampusVirtualWatchList>, ProblemHttpResult>> List(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualWatches watches, CancellationToken cancellationToken) =>
        await Caller.IdAsync(db, principal, cancellationToken) is { } userId
            ? TypedResults.Ok(await watches.ListAsync(userId, cancellationToken))
            : MeEndpoint.NoAccount();

    /// <summary>
    /// Watches a quiz (<c>quizOpens</c>: a notice 10 minutes before it opens and one when it does) or a sign-up, a choice or
    /// group choice (<c>signupOpens</c>: a notice when it opens), after a fresh read says it is the student's and opens
    /// later. 404 when it isn't the student's or isn't of that kind; 409 <c>campus-virtual-watch-refused</c> when it is open
    /// already (<c>open</c>), closed (<c>closed</c>), or the student watches 50 (<c>limit</c>). Asking again answers the
    /// same watch.
    /// </summary>
    internal static Task<Results<Ok<CampusVirtualWatchItem>, ProblemHttpResult>> Add(CampusVirtualWatchRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualWatches watches,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        request is { Cmid: { } cmid, Kind: { } kind } && cmid > 0 && Enum.IsDefined(kind)
            ? CampusVirtualEndpoints.UseAsync<CampusVirtualWatchItem>(principal, db, configuration, connections, loggers,
                async open => TypedResults.Ok(await watches.AddAsync(open, cmid, kind, cancellationToken)), cancellationToken)
            : Task.FromResult<Results<Ok<CampusVirtualWatchItem>, ProblemHttpResult>>(Invalid());

    /// <summary>Stops watching <c>cmid</c> for <c>kind</c> (<c>quizOpens</c> or <c>signupOpens</c>, as the JSON names them; 204
    /// also when it wasn't watched). No call to Campus Virtual.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Remove(long? cmid, string? kind, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualWatches watches, CancellationToken cancellationToken)
    {
        // By name only, any case (the query has the JSON's camelCase names; a number isn't one).
        if (cmid is not > 0 || kind is not { Length: > 0 } || char.IsAsciiDigit(kind[0])
            || !Enum.TryParse<CampusVirtualWatchKind>(kind, ignoreCase: true, out var what) || !Enum.IsDefined(what))
        {
            return Invalid();
        }

        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await watches.RemoveAsync(userId, cmid.Value, what, cancellationToken);
        return TypedResults.NoContent();
    }

    private static ProblemHttpResult Invalid() => TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a watch",
        detail: "cmid is an activity's course module id; kind is quizOpens or signupOpens.");
}
