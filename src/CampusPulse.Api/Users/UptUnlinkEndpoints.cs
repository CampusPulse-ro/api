using System.Security.Claims;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Accounts.Email;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Users;

/// <summary>Body of <c>POST /me/identities/upt-microsoft/unlink/start</c>: the language of the email with the code (default
/// English).</summary>
public sealed record UnlinkUptStartRequest(SignInLanguage Language = SignInLanguage.En);

/// <summary>Body of its 202: the code's lifetime, when another may be asked for, and where it went, masked.</summary>
public sealed record UnlinkUptStartResponse(int ExpiresInSeconds, int ResendAfterSeconds, string EmailHint);

/// <summary>Body of <c>POST /me/identities/upt-microsoft/unlink/verify</c>.</summary>
public sealed record UnlinkUptVerifyRequest(string Code);

/// <summary>
/// Unlinking the account's UPT Microsoft account. Normally <c>DELETE /me/identities/upt-microsoft</c> does it. For two weeks
/// after the account's email was changed, or added to an account that had none (<see cref="User.EmailRecentlyChanged"/>), UPT
/// may be the owner's only way back in, so it needs a code from the address the account had before: <c>DELETE</c> answers 409
/// <c>unlink-code-required</c>, and <c>unlink/start</c> and <c>unlink/verify</c> do it. The account's row is locked, as by an
/// email change, so the two at the same moment run one after the other.
/// </summary>
public static partial class UptUnlinkEndpoints
{
    public static IEndpointRouteBuilder MapUptUnlink(this IEndpointRouteBuilder app)
    {
        var upt = app.MapGroup("/me/identities/upt-microsoft").RequireAuthorization().WithTags("Users");

        upt.MapDelete("", Unlink)
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("UnlinkUpt")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.UnlinkUptProblem)
            .Produces(StatusCodes.Status401Unauthorized);

        upt.MapPost("/unlink/start", Start)
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .WithName("StartUnlinkUpt")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.UnlinkUptProblem)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        upt.MapPost("/unlink/verify", Verify)
            .WithName("VerifyUnlinkUpt")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.UnlinkUptProblem)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    /// <summary>Unlinks the account's UPT Microsoft account: 204, also when none was linked. 409
    /// <c>last-sign-in-method</c> when the account has no verified email, since it couldn't sign in again. 409
    /// <c>unlink-code-required</c> (with <c>emailHint</c>) while the account's email changed recently: send a code with
    /// <see cref="Start"/>, then <see cref="Verify"/>; 409 <c>unlink-too-soon</c> (with <c>availableAt</c>) when there is no
    /// address to send one to. The Campus Virtual connection, made as that UPT account, is forgotten with it. The unlink is
    /// remembered (<see cref="UnlinkedIdentity"/>): that UPT account is never linked to an account by itself again; signing
    /// in with it asks the student to reconnect it or to make a new account.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Unlink(ClaimsPrincipal principal, CampusPulseDbContext db,
        TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (user, identity) = await LockAsync(db, userId, cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (identity is null && user.EntraObjectId is null)
        {
            return TypedResults.NoContent();
        }

        var now = time.GetUtcNow();
        if (user.Email is null)
        {
            return LastSignInMethod();
        }

        if (user.EmailRecentlyChanged(now))
        {
            return user.EarlierEmail is { } earlier ? CodeRequired(earlier) : TooSoon(user.EarlierEmailUntil!.Value);
        }

        await RemoveAsync(db, user, identity, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogUptUnlinked(loggers.CreateLogger(MeEndpoint.LogCategory));
        return TypedResults.NoContent();
    }

    /// <summary>Emails the code <see cref="Verify"/> needs to the address the account had before its email changed: 202 with
    /// where it went, masked. 409 <c>unlink-code-not-needed</c> when none is (nothing linked, or the change isn't recent:
    /// <c>DELETE</c> does it), <c>unlink-too-soon</c> as <see cref="Unlink"/>; 429 <c>too-many-codes</c> / 503
    /// <c>email-unavailable</c> as for email sign-in.</summary>
    internal static async Task<Results<Accepted<UnlinkUptStartResponse>, ProblemHttpResult>> Start(UnlinkUptStartRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, IEmailSender sender, TimeProvider time, HttpContext context,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (!user.EmailRecentlyChanged(time.GetUtcNow()) || !await SignIn.HasUptAsync(db, user, cancellationToken))
        {
            return Problems.Of(StatusCodes.Status409Conflict, "unlink-code-not-needed", "No code is needed",
                "UPT can be unlinked without a code (DELETE /me/identities/upt-microsoft), or isn't linked.");
        }

        if (user.EarlierEmail is not { } earlier)
        {
            return TooSoon(user.EarlierEmailUntil!.Value);
        }

        return await EmailCodes.SendAsync(db, sender, earlier, request.Language, CodePurpose.UnlinkUpt, time, context,
            loggers.CreateLogger(AuthEndpoints.LogCategory), cancellationToken) is { } notSent
            ? notSent
            : TypedResults.Accepted((string?)null, new UnlinkUptStartResponse(EmailCodes.Started.ExpiresInSeconds,
                EmailCodes.Started.ResendAfterSeconds, Emails.Mask(earlier)));
    }

    /// <summary>Unlinks UPT with the code emailed to the address the account had before: 204, also when it is unlinked already
    /// (a double tap) or no code is needed any more. 400 <c>invalid-code</c> / <c>code-burned</c> as for email sign-in; the
    /// refusals of <see cref="Unlink"/>. The code's use and the unlink commit together.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Verify(UnlinkUptVerifyRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, HttpContext http, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var before = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (before is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (!before.EmailRecentlyChanged(time.GetUtcNow()))
        {
            return await Unlink(principal, db, time, loggers, cancellationToken);
        }

        if (!await SignIn.HasUptAsync(db, before, cancellationToken))
        {
            return TypedResults.NoContent();
        }

        if (before.EarlierEmail is not { } earlier)
        {
            return TooSoon(before.EarlierEmailUntil!.Value);
        }

        var now = time.GetUtcNow();
        // The code first, then the account, as an email change locks them.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await EmailCodes.CheckAsync(db, earlier, request.Code, CodePurpose.UnlinkUpt, now, http, loggers.CreateLogger(AuthEndpoints.LogCategory),
                cancellationToken) is { } wrong)
        {
            await transaction.CommitAsync(cancellationToken); // the attempt counts
            db.ChangeTracker.Clear();
            // A double tap: the other request held the code until it had unlinked UPT.
            return await StillLinkedAsync(db, before.Id, cancellationToken) ? wrong : TypedResults.NoContent();
        }

        var (user, identity) = await LockAsync(db, before.Id, cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (user.Email is null)
        {
            return LastSignInMethod();
        }

        if (user.EmailRecentlyChanged(now) && user.EarlierEmail != earlier)
        {
            return user.EarlierEmail is { } other ? CodeRequired(other) : TooSoon(user.EarlierEmailUntil!.Value); // changed meanwhile
        }

        if (identity is not null || user.EntraObjectId is not null)
        {
            await RemoveAsync(db, user, identity, now, cancellationToken);
            LogUptUnlinked(loggers.CreateLogger(MeEndpoint.LogCategory));
        }

        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static Task<bool> StillLinkedAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Id == userId && (u.EntraObjectId != null
            || db.UserIdentities.Any(i => i.UserId == u.Id && i.Provider == UserIdentity.UptMicrosoft)), cancellationToken);

    /// <summary>The account, its row locked until the transaction ends, and its UPT identity.</summary>
    private static async Task<(User? User, UserIdentity? Identity)> LockAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        var user = (await db.Users.FromSql($"SELECT * FROM users WHERE id = {userId} FOR UPDATE").ToListAsync(cancellationToken)).SingleOrDefault();
        return (user, user is null
            ? null
            : await db.UserIdentities.SingleOrDefaultAsync(i => i.UserId == userId && i.Provider == UserIdentity.UptMicrosoft, cancellationToken));
    }

    private static async Task RemoveAsync(CampusPulseDbContext db, User user, UserIdentity? identity, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (identity is not null)
        {
            db.UserIdentities.Remove(identity);
        }

        var subject = identity?.Subject ?? user.EntraObjectId!;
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
    }

    private static ProblemHttpResult LastSignInMethod() => Problems.Of(StatusCodes.Status409Conflict, "last-sign-in-method",
        "UPT is the only way to sign in", "This account has no verified email, so it couldn't sign in without UPT. Sign in with an email code first.");

    private static ProblemHttpResult CodeRequired(string earlier) => Problems.Of(StatusCodes.Status409Conflict, "unlink-code-required",
        "A code is needed", "This account's email changed recently, so unlinking UPT needs a code from the address it had before: "
        + "POST /me/identities/upt-microsoft/unlink/start sends it.", new Dictionary<string, object?> { ["emailHint"] = Emails.Mask(earlier) });

    private static ProblemHttpResult TooSoon(DateTimeOffset availableAt) => Problems.Of(StatusCodes.Status409Conflict, "unlink-too-soon",
        "Not yet", "This account's email was added recently, so UPT can't be unlinked for a few days.",
        new Dictionary<string, object?> { ["availableAt"] = availableAt });

    [LoggerMessage(EventId = 22, Level = LogLevel.Information, Message = "UPT account unlinked")]
    private static partial void LogUptUnlinked(ILogger logger);
}
