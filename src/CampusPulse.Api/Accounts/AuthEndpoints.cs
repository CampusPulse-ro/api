using CampusPulse.Api.Accounts.Email;
using CampusPulse.Api.Auth;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CampusPulse.Api.Accounts;

/// <summary>Body of <c>POST /auth/email/start</c>: the address, and the language of the email (the app's).</summary>
public sealed record EmailStartRequest(string Email, SignInLanguage Language);

/// <summary>Body of <c>POST /auth/email/start</c>'s 202: how long the code is valid, and when the app may offer to send
/// another.</summary>
public sealed record EmailStartResponse(int ExpiresInSeconds, int ResendAfterSeconds);

/// <summary>Body of <c>POST /auth/email/verify</c>.</summary>
public sealed record EmailVerifyRequest(string Email, string Code);

/// <summary>Body of <c>POST /me/identities/upt-microsoft</c>: a UPT Entra access token for this API
/// (<c>api://&lt;client-id&gt;/access_as_user</c>), as the apps get today.</summary>
public sealed record MicrosoftTokenRequest(string AccessToken);

/// <summary>Body of <c>POST /auth/microsoft</c>: the UPT Entra access token, and <see cref="CreateNew"/>: true after a
/// <c>409 upt-previously-linked</c>, when the student chose a new account over reconnecting the old one.</summary>
public sealed record MicrosoftSignInRequest(string AccessToken, bool CreateNew = false);

/// <summary>Body of <c>POST /auth/microsoft/reconnect/start</c>: the UPT Entra access token, and the language of the
/// email with the code (default English).</summary>
public sealed record MicrosoftReconnectStartRequest(string AccessToken, SignInLanguage Language = SignInLanguage.En);

/// <summary>Body of <c>POST /auth/microsoft/reconnect/start</c>'s 202: the code's lifetime, when another may be asked
/// for, and where it went (<see cref="EmailHint"/>, masked: <c>s***@gmail.com</c>).</summary>
public sealed record MicrosoftReconnectStartResponse(int ExpiresInSeconds, int ResendAfterSeconds, string EmailHint);

/// <summary>Body of <c>POST /auth/microsoft/reconnect/verify</c>: the UPT Entra access token and the code emailed to the
/// account it was unlinked from.</summary>
public sealed record MicrosoftReconnectVerifyRequest(string AccessToken, string Code);

/// <summary>Body of <c>POST /auth/refresh</c> and <c>POST /auth/sign-out</c>.</summary>
public sealed record RefreshTokenRequest(string RefreshToken);

/// <summary>
/// Signing in (CampusPulse-ro/api#63): with an email and a one-time code, or with UPT Microsoft; then refreshing and
/// signing out. No caller token needed. Errors are ProblemDetails whose <c>type</c> says which (<see cref="Problems"/>).
/// Logs counts and outcomes only: never a code, a token or an address.
/// </summary>
public static partial class AuthEndpoints
{
    public const string LogCategory = "CampusPulse.Api.Accounts";

    public static readonly int ResendAfterSeconds = 60;

    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/auth").AllowAnonymous().WithTags("Sign-in");

        auth.MapPost("/email/start", StartEmail)
            .WithName("StartEmailSignIn")
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/email/verify", VerifyEmail)
            .WithName("VerifyEmailSignIn")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.AccountUsesAnotherEmailProblem)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/microsoft", SignInWithMicrosoft)
            .WithName("SignInWithMicrosoft")
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.EmailHintProblem)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/microsoft/reconnect/start", StartUptReconnect)
            .WithName("StartUptReconnect")
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/microsoft/reconnect/verify", VerifyUptReconnect)
            .WithName("VerifyUptReconnect")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/refresh", Refresh)
            .WithName("RefreshSession")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/sign-out", SignOut)
            .WithName("SignOut");

        return app;
    }

    /// <summary>
    /// Sends a sign-in code to the address: 202 whether or not an account has it (signing in creates one, so the answer
    /// says nothing about who is registered). A new code replaces the last one. Limits: 3 codes per address per 15
    /// minutes and 10 per day (429 with Retry-After, type <c>too-many-codes</c>), and per client IP (the
    /// <c>email-start</c> rate limit). 503 <c>email-unavailable</c> when no email can be sent.
    /// </summary>
    internal static async Task<Results<Accepted<EmailStartResponse>, ProblemHttpResult>> StartEmail(EmailStartRequest request,
        CampusPulseDbContext db, IEmailSender sender, CampusPulseTokens tokens, TimeProvider time, HttpContext context,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!Emails.IsValid(request.Email))
        {
            return EmailCodes.InvalidEmail();
        }

        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        return await EmailCodes.SendAsync(db, sender, Emails.Normalize(request.Email), request.Language, CodePurpose.SignIn, time, context,
            loggers.CreateLogger(LogCategory), cancellationToken) is { } refused
            ? refused
            : TypedResults.Accepted((string?)null, EmailCodes.Started);
    }

    /// <summary>
    /// Signs in with the code sent to the address: the account with that verified email, else one whose linked UPT
    /// account has it, else a new one (<c>isNew</c>); see <see cref="SignIn.EmailAsync"/>. 400 <c>invalid-code</c> when it
    /// is wrong or expired (the attempt is counted); after 5 wrong attempts the code is burned: 400 <c>code-burned</c>, ask
    /// for a new one. 409 <c>account-uses-another-email</c> (with <c>emailHint</c> and <c>uptLinked</c>) when an account's
    /// email was changed away from the address: no session, no new account.
    /// </summary>
    internal static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> VerifyEmail(EmailVerifyRequest request,
        CampusPulseDbContext db, CampusPulseTokens tokens, TimeProvider time, HttpContext http, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!Emails.IsValid(request.Email))
        {
            return EmailCodes.InvalidEmail();
        }

        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        var email = Emails.Normalize(request.Email);
        var now = time.GetUtcNow();
        var logger = loggers.CreateLogger(LogCategory);
        if (await EmailCodes.CheckAsync(db, email, request.Code, CodePurpose.SignIn, now, http, logger, cancellationToken) is { } refused)
        {
            return refused;
        }

        var result = await SignIn.EmailAsync(db, email, now, cancellationToken);
        if (result.UsesAnotherEmail is { } account)
        {
            LogEmailSignInRefused(logger);
            return await SignIn.UsesAnotherEmailAsync(db, account, cancellationToken);
        }

        LogEmailSignedIn(logger, result.Created);
        return TypedResults.Ok(await SignIn.StartSessionAsync(db, tokens, result.User!, SignIn.EmailMethod, result.Created, now,
            cancellationToken));
    }

    /// <summary>
    /// Signs in with a UPT Entra access token, checked exactly as the Entra bearer scheme checks one
    /// (<see cref="SignIn.UptAsync"/>): the account that UPT account is linked to; else, when it was unlinked from an
    /// account, 409 <c>upt-previously-linked</c> with that account's masked email (<c>emailHint</c>): the student
    /// reconnects it (<c>/auth/microsoft/reconnect/*</c>) or asks again with <c>createNew</c>; else an account with the
    /// same verified UPT address (linked automatically), else a new one. 422 <c>microsoft-token-invalid</c>; 503
    /// <c>microsoft-unavailable</c> when UPT sign-in isn't configured or Microsoft's keys can't be loaded.
    /// </summary>
    internal static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> SignInWithMicrosoft(MicrosoftSignInRequest request,
        CampusPulseDbContext db, CampusPulseTokens tokens, EntraTokenValidator entra, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        var (check, principal) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return MicrosoftProblem(check);
        }

        var now = time.GetUtcNow();
        var result = await SignIn.UptAsync(db, UptClaims.From(principal!), now, request.CreateNew, cancellationToken);
        if (result.PreviouslyLinkedTo is { } previous)
        {
            return SignIn.PreviouslyLinked(previous);
        }

        LogUptSignedIn(loggers.CreateLogger(LogCategory), result.Created);
        return TypedResults.Ok(await SignIn.StartSessionAsync(db, tokens, result.User!, UserIdentity.UptMicrosoft, result.Created, now,
            cancellationToken));
    }

    /// <summary>
    /// The first step of reconnecting a UPT account to the account it was unlinked from (after a
    /// <c>409 upt-previously-linked</c>): emails a code to that account's verified email, with the same rules and limits
    /// as email sign-in. 202 with where it went, masked. 409 <c>nothing-to-reconnect</c> when the UPT account is linked
    /// (sign in with it) or wasn't unlinked from any account (sign in normally); 422 <c>microsoft-token-invalid</c>.
    /// </summary>
    internal static async Task<Results<Accepted<MicrosoftReconnectStartResponse>, ProblemHttpResult>> StartUptReconnect(
        MicrosoftReconnectStartRequest request, CampusPulseDbContext db, IEmailSender sender, CampusPulseTokens tokens,
        EntraTokenValidator entra, TimeProvider time, HttpContext context, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        var (check, principal) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return MicrosoftProblem(check);
        }

        var upt = UptClaims.From(principal!);
        if (await ReconnectTargetAsync(db, upt.Oid, cancellationToken) is not { } target)
        {
            return NothingToReconnect();
        }

        return await EmailCodes.SendAsync(db, sender, target.Email!, request.Language, CodePurpose.ReconnectUpt, time, context,
            loggers.CreateLogger(LogCategory), cancellationToken) is { } refused
            ? refused
            : TypedResults.Accepted((string?)null, new MicrosoftReconnectStartResponse(EmailCodes.Started.ExpiresInSeconds,
                EmailCodes.Started.ResendAfterSeconds, Emails.Mask(target.Email!)));
    }

    /// <summary>
    /// Reconnects a UPT account to the account it was unlinked from with the code emailed there, and signs in as that
    /// account (200 <see cref="TokenResponse"/>). The code's use and the link commit together, so a double tap's other
    /// request, waiting on the code, finds UPT linked and signs in too; so does one for a UPT account already linked (its
    /// token signs in as POST /auth/microsoft would). 400 <c>invalid-code</c> / <c>code-burned</c> as for email sign-in;
    /// 409 <c>nothing-to-reconnect</c> when it was never unlinked; 409 <c>already-linked</c> when that account has linked
    /// another UPT account meanwhile; 422 <c>microsoft-token-invalid</c>.
    /// </summary>
    internal static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> VerifyUptReconnect(MicrosoftReconnectVerifyRequest request,
        CampusPulseDbContext db, CampusPulseTokens tokens, EntraTokenValidator entra, TimeProvider time, HttpContext http, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        var (check, principal) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return MicrosoftProblem(check);
        }

        var upt = UptClaims.From(principal!);
        var now = time.GetUtcNow();
        if (await LinkedAccountAsync(db, upt.Oid, cancellationToken) is { } linked)
        {
            return TypedResults.Ok(await SignIn.StartSessionAsync(db, tokens, linked, UserIdentity.UptMicrosoft, isNew: false, now, cancellationToken));
        }

        if (await ReconnectTargetAsync(db, upt.Oid, cancellationToken) is not { } target)
        {
            return NothingToReconnect();
        }

        if (await db.UserIdentities.AnyAsync(i => i.UserId == target.Id && i.Provider == UserIdentity.UptMicrosoft && i.Subject != upt.Oid,
                cancellationToken))
        {
            return ReconnectAlreadyLinked();
        }

        var logger = loggers.CreateLogger(LogCategory);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (await EmailCodes.CheckAsync(db, target.Email!, request.Code, CodePurpose.ReconnectUpt, now, http, logger, cancellationToken) is { } refused)
            {
                await transaction.CommitAsync(cancellationToken); // the attempt counts
                db.ChangeTracker.Clear();

                // A double tap: the other request held the code until it had linked UPT back (#71).
                return await LinkedAccountAsync(db, upt.Oid, cancellationToken) is { } reconnected
                    ? TypedResults.Ok(await SignIn.StartSessionAsync(db, tokens, reconnected, UserIdentity.UptMicrosoft, isNew: false, now,
                        cancellationToken))
                    : refused;
            }

            // Linked again, and no longer "unlinked from this account", with the code's use: a clash or a deleted account
            // rolls all three back (the code stays usable).
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == target.Id, cancellationToken);
            if (user is null)
            {
                return NothingToReconnect(); // deleted meanwhile
            }

            user.LinkUpt(upt.Oid);
            user.Seen(upt.Name, now);
            db.UserIdentities.Add(new UserIdentity(user.Id, UserIdentity.UptMicrosoft, upt.Oid, upt.Email, now));
            await db.UnlinkedIdentities.Where(u => u.Provider == UserIdentity.UptMicrosoft && u.Subject == upt.Oid && u.UserId == user.Id)
                .ExecuteDeleteAsync(cancellationToken);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return NothingToReconnect(); // the account was deleted meanwhile
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
            {
                return NothingToReconnect(); // the account was deleted meanwhile
            }
            catch (DbUpdateException e) when (SignIn.UniqueViolation(e) is { } key)
            {
                // Linked somewhere at the same moment: this account to another UPT account, or this UPT account elsewhere.
                return key == "ix_user_identities_user_id_provider" ? ReconnectAlreadyLinked() : NothingToReconnect();
            }

            LogUptReconnected(logger);
            return TypedResults.Ok(await SignIn.StartSessionAsync(db, tokens, user, UserIdentity.UptMicrosoft, isNew: false, now, cancellationToken));
        }
    }

    /// <summary>The account a UPT account is linked to now (its identity, or the previous release's
    /// <c>entra_object_id</c>), or null.</summary>
    private static async Task<User?> LinkedAccountAsync(CampusPulseDbContext db, string oid, CancellationToken cancellationToken) =>
        await (from identity in db.UserIdentities
               join user in db.Users on identity.UserId equals user.Id
               where identity.Provider == UserIdentity.UptMicrosoft && identity.Subject == oid
               select user).FirstOrDefaultAsync(cancellationToken)
        ?? await db.Users.FirstOrDefaultAsync(u => u.EntraObjectId == oid, cancellationToken);

    private static ProblemHttpResult ReconnectAlreadyLinked() => Problems.Of(StatusCodes.Status409Conflict, "already-linked",
        "Another UPT account is linked", "That account has linked another UPT account since. Sign in with your email instead.");

    /// <summary>The account a UPT account may be reconnected to: the one it was last unlinked from, when it is linked
    /// to none now.</summary>
    private static async Task<User?> ReconnectTargetAsync(CampusPulseDbContext db, string oid, CancellationToken cancellationToken) =>
        await db.UserIdentities.AnyAsync(i => i.Provider == UserIdentity.UptMicrosoft && i.Subject == oid, cancellationToken)
        || await db.Users.AnyAsync(u => u.EntraObjectId == oid, cancellationToken)
            ? null
            : await SignIn.PreviousAccountAsync(db, oid, cancellationToken);

    private static ProblemHttpResult NothingToReconnect() => Problems.Of(StatusCodes.Status409Conflict, "nothing-to-reconnect",
        "Nothing to reconnect", "This UPT account is linked to an account, or was never unlinked from one: sign in with it instead.");

    /// <summary>A new access token and a new refresh token for a refresh token, which stops working. 401
    /// <c>refresh-invalid</c> when it is unknown, expired, revoked or already used (then its whole session is revoked):
    /// the app signs out. 401 <c>session-ended</c> when the student ended the session, from another device say (api#265): the app does
    /// what it does at a sign-out. Refresh one at a time: two refreshes with one token count as reuse.</summary>
    internal static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> Refresh(RefreshTokenRequest request,
        CampusPulseDbContext db, CampusPulseTokens tokens, EndedSessions ended, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!tokens.IsConfigured)
        {
            return SignInUnavailable();
        }

        var (result, response) = string.IsNullOrWhiteSpace(request.RefreshToken)
            ? (SignIn.RefreshResult.Invalid, (TokenResponse?)null)
            : await SignIn.RefreshAsync(db, tokens, ended, request.RefreshToken.Trim(), time.GetUtcNow(), cancellationToken);
        if (result == SignIn.RefreshResult.Reused)
        {
            LogRefreshReused(loggers.CreateLogger(LogCategory));
        }

        return response is not null
            ? TypedResults.Ok(response)
            : result == SignIn.RefreshResult.SignedOut
                ? Problems.Of(StatusCodes.Status401Unauthorized, "session-ended", "Signed out", "This session was signed out, here or from another device. Sign in again.")
                : Problems.Of(StatusCodes.Status401Unauthorized, "refresh-invalid", "Session ended", "Sign in again.");
    }

    /// <summary>Ends the refresh token's session (its whole family): 204, also for a token that is unknown or already
    /// revoked. The access token stays valid until it expires (15 min).</summary>
    internal static async Task<NoContent> SignOut(RefreshTokenRequest request, CampusPulseDbContext db, EndedSessions ended, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            await SignIn.SignOutAsync(db, ended, request.RefreshToken.Trim(), time.GetUtcNow(), cancellationToken);
        }

        return TypedResults.NoContent();
    }

    internal static ProblemHttpResult MicrosoftProblem(EntraCheck check) => check == EntraCheck.Unavailable
        ? Problems.Of(StatusCodes.Status503ServiceUnavailable, "microsoft-unavailable", "UPT sign-in unavailable",
            "Signing in with UPT doesn't work on this server right now. Try again later, or use your email.")
        : Problems.Of(StatusCodes.Status422UnprocessableEntity, "microsoft-token-invalid", "Microsoft token refused",
            "The token isn't a UPT access token for this app. Sign in with Microsoft again.");

    private static ProblemHttpResult SignInUnavailable() => Problems.Of(StatusCodes.Status503ServiceUnavailable, "sign-in-unavailable",
        "Sign-in unavailable", "This server can't issue sessions (Auth__SigningKey isn't set).");

    [LoggerMessage(EventId = 103, Level = LogLevel.Information, Message = "Signed in with an email code (new account: {NewAccount})")]
    private static partial void LogEmailSignedIn(ILogger logger, bool newAccount);

    [LoggerMessage(EventId = 113, Level = LogLevel.Information,
        Message = "Email sign-in refused: the address's account changed its email")]
    private static partial void LogEmailSignInRefused(ILogger logger);

    [LoggerMessage(EventId = 104, Level = LogLevel.Information, Message = "Signed in with UPT (new account: {NewAccount})")]
    private static partial void LogUptSignedIn(ILogger logger, bool newAccount);

    [LoggerMessage(EventId = 105, Level = LogLevel.Warning, Message = "A refresh token was used again: its session was revoked")]
    private static partial void LogRefreshReused(ILogger logger);

    [LoggerMessage(EventId = 109, Level = LogLevel.Information, Message = "UPT reconnected to the account it was unlinked from")]
    private static partial void LogUptReconnected(ILogger logger);
}
