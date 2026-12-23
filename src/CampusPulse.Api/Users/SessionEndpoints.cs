using System.Security.Claims;
using CampusPulse.Api.Accounts;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.Users;

/// <summary>Body of <c>POST /me/sessions/sign-out-others</c>'s 200: how many sessions it ended.</summary>
public sealed record SignOutOthersResponse(int SignedOut);

/// <summary>The account's other sessions (<see cref="Sessions"/>): a lost phone, a lab PC left signed in.</summary>
public static partial class SessionEndpoints
{
    public static IEndpointRouteBuilder MapSessions(this IEndpointRouteBuilder app)
    {
        app.MapPost("/me/sessions/sign-out-others", SignOutOthers)
            .RequireAuthorization()
            .WithName("SignOutOtherDevices")
            .WithTags("Users")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);
        return app;
    }

    /// <summary>
    /// Ends every other session of the account, and answers how many there were: their access and refresh tokens are refused from
    /// now on, and the push devices they registered are forgotten. The session that asks stays. 409 <c>session-unknown</c> when
    /// its token doesn't say which session it is (a UPT Entra token, or one from before this existed): refresh, then ask again.
    /// Changing the account's email does the same by itself.
    /// </summary>
    internal static async Task<Results<Ok<SignOutOthersResponse>, ProblemHttpResult>> SignOutOthers(ClaimsPrincipal principal, CampusPulseDbContext db,
        EndedSessions ended, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (await Sessions.OfAsync(db, principal, cancellationToken) is not { } current)
        {
            return Problems.Of(StatusCodes.Status409Conflict, "session-unknown", "Which session is this?",
                "This access token doesn't say which session it belongs to: refresh (POST /auth/refresh), then ask again.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await Sessions.LockAccountAsync(db, userId, cancellationToken);
        var count = await Sessions.EndOthersAsync(db, ended, userId, current, time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogSignedOutOthers(loggers.CreateLogger(AuthEndpoints.LogCategory), count);
        return TypedResults.Ok(new SignOutOthersResponse(count));
    }

    [LoggerMessage(EventId = 116, Level = LogLevel.Information, Message = "Signed out {Count} other sessions of an account")]
    private static partial void LogSignedOutOthers(ILogger logger, int count);
}
