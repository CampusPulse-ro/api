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
/// one (<c>/me/email/change/*</c>, #75).</summary>
public sealed record MeResponse(Guid Id, string? Email, string DisplayName, IReadOnlyList<IdentityResponse> Identities, bool UptLinked,
    bool EmailIsUpt)
{
    internal static async Task<MeResponse> OfAsync(CampusPulseDbContext db, User user, CancellationToken cancellationToken)
    {
        var identities = await db.UserIdentities.AsNoTracking().Where(i => i.UserId == user.Id).OrderBy(i => i.LinkedAt)
            .Select(i => new IdentityResponse(i.Provider, i.Email, i.LinkedAt)).ToListAsync(cancellationToken);
        // UPT linked as SignIn.HasUptAsync says, from the identities already read.
        return new MeResponse(user.Id, user.Email, user.DisplayName, identities,
            user.EntraObjectId is not null || identities.Any(i => i.Provider == UserIdentity.UptMicrosoft),
            user.Email is { } email && Emails.IsUpt(email));
    }
}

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

        app.MapPost("/me/identities/upt-microsoft", LinkUpt)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("LinkUpt")
            .WithTags("Users")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapDelete("/me/identities/upt-microsoft", UnlinkUpt)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("UnlinkUpt")
            .WithTags("Users")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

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

    /// <summary>
    /// Links a UPT Microsoft account (its Entra access token in the body) to the signed-in account, and answers the
    /// account. 200 also when it was linked already. 409 <c>identity-in-use</c> when that UPT account belongs to another
    /// CampusPulse account (accounts aren't merged), 409 <c>already-linked</c> when this account has a different UPT
    /// account; 422 <c>microsoft-token-invalid</c>; 503 <c>microsoft-unavailable</c>. An account without a verified
    /// email gets the UPT account's, when it is a UPT address and no other account has it.
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> LinkUpt(MicrosoftTokenRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, EntraTokenValidator entra, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!await Caller.Users(db, principal).AnyAsync(cancellationToken))
        {
            return NoAccount();
        }

        var (check, token) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return AuthEndpoints.MicrosoftProblem(check);
        }

        var upt = UptClaims.From(token!);
        var now = time.GetUtcNow();
        // A unique key refuses the link when a request at the same moment got there first: the state is read again and
        // the checks below answer (this same link, made by a double tap, is a 200). Another account taking the address
        // means linking again without it. Should the clash persist, the key it hit says which conflict it is.
        var withEmail = true;
        for (var attempt = 1; ; attempt++)
        {
            var user = await Caller.Users(db, principal).FirstOrDefaultAsync(cancellationToken);
            if (user is null)
            {
                return NoAccount();
            }

            // Each answer rests on one row read once (READ COMMITTED: every query sees the latest commits, so two queries
            // can see different moments). A request linking the same UPT account at the same moment can only add "this
            // account has this UPT account", which each step answers with 200; a 409 always names a conflict that is in
            // the committed data (#71).
            var owner = await db.UserIdentities.Where(i => i.Provider == UserIdentity.UptMicrosoft && i.Subject == upt.Oid)
                .Select(i => (Guid?)i.UserId).SingleOrDefaultAsync(cancellationToken);
            if (owner == user.Id)
            {
                return TypedResults.Ok(await FreshMeAsync(db, user.Id, cancellationToken));
            }

            if (owner is not null
                || await db.Users.AnyAsync(u => u.EntraObjectId == upt.Oid && u.Id != user.Id, cancellationToken))
            {
                return IdentityInUse();
            }

            var mine = await db.UserIdentities.Where(i => i.UserId == user.Id && i.Provider == UserIdentity.UptMicrosoft)
                .Select(i => i.Subject).FirstOrDefaultAsync(cancellationToken);
            if (mine == upt.Oid)
            {
                return TypedResults.Ok(await FreshMeAsync(db, user.Id, cancellationToken)); // linked since the owner was read
            }

            // Another UPT account: an identity, or the previous release's entra_object_id without one.
            if ((mine ?? user.EntraObjectId) is { } other && other != upt.Oid)
            {
                return AlreadyLinked();
            }

            user.LinkUpt(upt.Oid);
            user.Seen(upt.Name, now);
            if (withEmail && user.Email is null && upt.VerifiedEmail is { } email && !await db.Users.AnyAsync(u => u.Email == email, cancellationToken))
            {
                user.VerifyEmail(email);
            }

            db.UserIdentities.Add(new UserIdentity(user.Id, UserIdentity.UptMicrosoft, upt.Oid, upt.Email, now));
            if (await db.UnlinkedIdentities.FindAsync([UserIdentity.UptMicrosoft, upt.Oid, user.Id], cancellationToken) is { } unlinked)
            {
                db.UnlinkedIdentities.Remove(unlinked); // linked again: no longer "unlinked from this account"
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                LogUptLinked(loggers.CreateLogger(LogCategory));
                return TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
            }
            catch (DbUpdateException e) when (SignIn.UniqueViolation(e) is { } key)
            {
                db.ChangeTracker.Clear();
                withEmail &= key != EmailKey;
                if (attempt == 3)
                {
                    return key == OneUptPerAccountKey ? AlreadyLinked() : IdentityInUse();
                }
            }
        }
    }

    /// <summary>Unlinks the account's UPT Microsoft account: 204, also when none was linked. 409
    /// <c>last-sign-in-method</c> when the account has no verified email, since it couldn't sign in again. The Campus
    /// Virtual connection, made as that UPT account, is forgotten with it. The unlink is
    /// remembered (<see cref="UnlinkedIdentity"/>): that UPT account is never linked to an account by itself again; signing
    /// in with it asks the student to reconnect it or to make a new account.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> UnlinkUpt(ClaimsPrincipal principal, CampusPulseDbContext db,
        TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return NoAccount();
        }

        var identity = await db.UserIdentities.SingleOrDefaultAsync(i => i.UserId == user.Id && i.Provider == UserIdentity.UptMicrosoft,
            cancellationToken);
        if (identity is null && user.EntraObjectId is null)
        {
            return TypedResults.NoContent();
        }

        if (user.Email is null)
        {
            return Problems.Of(StatusCodes.Status409Conflict, "last-sign-in-method", "UPT is the only way to sign in",
                "This account has no verified email, so it couldn't sign in without UPT. Sign in with an email code first.");
        }

        if (identity is not null)
        {
            db.UserIdentities.Remove(identity);
        }

        var subject = identity?.Subject ?? user.EntraObjectId!;
        var now = time.GetUtcNow();
        if (await db.UnlinkedIdentities.FindAsync([UserIdentity.UptMicrosoft, subject, user.Id], cancellationToken) is { } earlier)
        {
            earlier.Again(now);
        }
        else
        {
            db.UnlinkedIdentities.Add(new UnlinkedIdentity(UserIdentity.UptMicrosoft, subject, user.Id, now));
        }

        // Campus Virtual was connected as that UPT account (CampusPulse-ro/api#86): its token goes with it.
        if (await db.CampusVirtualConnections.FindAsync([user.Id], cancellationToken) is { } campusVirtual)
        {
            db.CampusVirtualConnections.Remove(campusVirtual);
        }

        user.UnlinkUpt();
        await db.SaveChangesAsync(cancellationToken);
        LogUptUnlinked(loggers.CreateLogger(LogCategory));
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

    /// <summary>The account as committed now: a request that finds its link already made by another one answers what
    /// that one wrote (the UPT email, the name).</summary>
    private static async Task<MeResponse> FreshMeAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await MeResponse.OfAsync(db, await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, cancellationToken), cancellationToken);

    /// <summary>The unique index on the account email, and the one that allows one UPT account per account.</summary>
    private const string EmailKey = "ix_users_verified_email";
    private const string OneUptPerAccountKey = "ix_user_identities_user_id_provider";

    private static ProblemHttpResult AlreadyLinked() => Problems.Of(StatusCodes.Status409Conflict, "already-linked",
        "Another UPT account is linked", "This account already has a UPT account. Unlink it first.");

    private static ProblemHttpResult IdentityInUse() => Problems.Of(StatusCodes.Status409Conflict, "identity-in-use",
        "UPT account in use", "This UPT account belongs to another CampusPulse account. Sign in with it there, or unlink it there first.");

    // No identifier of any kind: the student is gone.
    [LoggerMessage(EventId = 20, Level = LogLevel.Information, Message = "Account deleted")]
    private static partial void LogAccountDeleted(ILogger logger);

    [LoggerMessage(EventId = 21, Level = LogLevel.Information, Message = "UPT account linked")]
    private static partial void LogUptLinked(ILogger logger);

    [LoggerMessage(EventId = 22, Level = LogLevel.Information, Message = "UPT account unlinked")]
    private static partial void LogUptUnlinked(ILogger logger);
}
