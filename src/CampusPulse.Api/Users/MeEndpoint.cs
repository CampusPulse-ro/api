using System.Security.Claims;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Auth;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Users;

/// <summary>A sign-in method linked to the account (today only <c>upt-microsoft</c>), with the email the provider
/// gives.</summary>
public sealed record IdentityResponse(string Provider, string? Email, DateTimeOffset LinkedAt);

/// <summary>Body of <c>GET /me</c> and <c>POST /me</c>, and <c>user</c> in every sign-in: the account.
/// <see cref="Email"/> is its verified email (null for an account made with UPT whose address another account has);
/// <see cref="UptLinked"/>: a UPT Microsoft account is linked. <see cref="EmailIsUpt"/>: the email is a UPT address
/// (<c>upt.ro</c> or a subdomain), whose codes Outlook tends to file as Junk: the app offers to change it to a personal
/// one (<c>/me/email/change/*</c>, #75). <see cref="Language"/>: the last one an app said it is in, which the notifications are written in
/// (null: none said, English); an app in another language says so (<c>PUT /me/language</c>).</summary>
public sealed record MeResponse(Guid Id, string? Email, string DisplayName, IReadOnlyList<IdentityResponse> Identities, bool UptLinked,
    bool EmailIsUpt, AppLanguage? Language = null)
{
    internal static async Task<MeResponse> OfAsync(CampusPulseDbContext db, User user, CancellationToken cancellationToken)
    {
        var identities = await db.UserIdentities.AsNoTracking().Where(i => i.UserId == user.Id).OrderBy(i => i.LinkedAt)
            .Select(i => new IdentityResponse(i.Provider, i.Email, i.LinkedAt)).ToListAsync(cancellationToken);
        // UPT linked as SignIn.HasUptAsync says, from the identities already read.
        return new MeResponse(user.Id, user.Email, user.DisplayName, identities,
            user.EntraObjectId is not null || identities.Any(i => i.Provider == UserIdentity.UptMicrosoft),
            user.Email is { } email && Emails.IsUpt(email), user.Language);
    }
}

/// <summary>Body of <c>PUT /me/language</c>: the app's language.</summary>
public sealed record LanguageRequest(AppLanguage Language);

/// <summary>
/// The signed-in student's own account, with either token (ours, or a UPT Entra token from an installed app version).
/// Reading it (<c>GET</c>) never creates it. With a UPT Entra token, <c>POST</c> creates it, as installed apps call it
/// right after an interactive sign-in; never on app start, or a second device that still holds tokens would silently
/// re-create an account the student deleted elsewhere. Our sign-ins create accounts in <c>/auth/*</c>.
/// </summary>
public static partial class MeEndpoint
{
    public const string LogCategory = "CampusPulse.Api.Users";

    public static IEndpointRouteBuilder MapMe(this IEndpointRouteBuilder app)
    {
        app.MapGet("/me", GetMe)
            .RequireAuthorization()
            .WithName("GetMe")
            .WithTags("Users")
            .WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapPost("/me", CreateMe)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("CreateMe")
            .WithTags("Users")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.EmailHintProblem)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapDelete("/me", DeleteMe)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("DeleteMe")
            .WithTags("Users")
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapPut("/me/language", SetLanguage)
            .RequireAuthorization()
            .WithName("SetMyLanguage")
            .WithTags("Users")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapUptLink();
        app.MapUptUnlink();
        app.MapSessions();
        app.MapAccountEmail();
        return app;
    }

    /// <summary>
    /// The signed-in student, or 404 when they have no account: never created, or deleted (maybe from another device,
    /// maybe by a DELETE overlapping this request). A client reads the 404 as "this account no longer exists" and signs
    /// out. Refreshes the last-seen time at most every few minutes, and with a UPT Entra token the name it carries.
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> GetMe(ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).FirstOrDefaultAsync(cancellationToken);
        var name = Caller.IsUpt(principal) ? UptClaims.From(principal).Name : null;
        if (user is null || !await TrySeen(db, user, name, time.GetUtcNow(), cancellationToken))
        {
            return NoAccount();
        }

        return TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
    }

    /// <summary>
    /// The language the student's app is in: notifications are written in it from now on (the inbox; and the pushes to a phone whose app
    /// didn't say its own with <c>POST /me/devices</c>). The last app to say one decides; items already in the inbox stay as they are.
    /// </summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> SetLanguage(LanguageRequest request, ClaimsPrincipal principal, CampusPulseDbContext db,
        CancellationToken cancellationToken) =>
        await Caller.Users(db, principal).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, request.Language), cancellationToken) > 0
            ? TypedResults.NoContent()
            : NoAccount();

    /// <summary>
    /// With a UPT Entra token (installed app versions): creates the student's account, or returns the one their UPT
    /// account has (201 when created, 200 when it existed), by the same rules as <c>POST /auth/microsoft</c>
    /// (<see cref="SignIn.UptAsync"/>): a UPT account the student unlinked from an account is never linked again by
    /// itself, here too: 409 <c>upt-previously-linked</c> (these versions can't reconnect it; the current app can). Two
    /// first calls at once make one account. With our token the account exists already: 200, or 404 once it is deleted.
    /// </summary>
    internal static async Task<Results<Created<MeResponse>, Ok<MeResponse>, ProblemHttpResult>> CreateMe(ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!Caller.IsUpt(principal))
        {
            var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            return user is null ? NoAccount() : TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
        }

        var result = await SignIn.UptAsync(db, UptClaims.From(principal), time.GetUtcNow(), createNew: false, cancellationToken);
        if (result.PreviouslyLinkedTo is { } previous)
        {
            return SignIn.PreviouslyLinked(previous);
        }

        var body = await MeResponse.OfAsync(db, result.User!, cancellationToken);
        return result.Created ? TypedResults.Created("/me", body) : TypedResults.Ok(body);
    }

    /// <summary>
    /// Deletes the signed-in student's account and everything stored about them, keeping only a count per UTC day
    /// (<see cref="AccountDeletion"/>). 204 also when there is nothing to delete, so a retry after a lost response is
    /// safe. The deleting client signs out right after: its access token stays valid until it expires, but finds no
    /// account, and its refresh tokens are gone.
    /// </summary>
    internal static async Task<NoContent> DeleteMe(ClaimsPrincipal principal, CampusPulseDbContext db,
        TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (await Caller.IdAsync(db, principal, cancellationToken) is { } userId
            && await db.DeleteAccountAsync(userId, day, cancellationToken))
        {
            LogAccountDeleted(loggers.CreateLogger(LogCategory));
        }

        return TypedResults.NoContent();
    }

    /// <summary>Records a request on a row this context loaded. False when the row was deleted after it was read (a
    /// DELETE /me overlapping this request): the update then matches no row, and the context is cleared so nothing of
    /// it is saved later.</summary>
    private static async Task<bool> TrySeen(CampusPulseDbContext db, User user, string? name, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!user.Seen(name, now))
        {
            return true;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>The signed-in student's account, or null when they have none (answer <see cref="NoAccount"/>). Read
    /// only (not tracked): callers use it to know who is asking.</summary>
    internal static Task<User?> FindUserAsync(CampusPulseDbContext db, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);

    /// <summary>404 <c>account-gone</c>: the token is valid but its account doesn't exist (deleted, maybe from another
    /// device, or never created). Not a session problem: the app says the account is gone, signs out and shows
    /// sign-in.</summary>
    internal static ProblemHttpResult NoAccount() => Problems.Of(StatusCodes.Status404NotFound, "account-gone", "No account",
        "This sign-in has no CampusPulse account: it was deleted or never created. Sign out; signing in again creates a new one.");

    // No identifier of any kind: the student is gone.
    [LoggerMessage(EventId = 20, Level = LogLevel.Information, Message = "Account deleted")]
    private static partial void LogAccountDeleted(ILogger logger);
}
