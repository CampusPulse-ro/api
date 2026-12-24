using System.Security.Claims;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Accounts.Email;
using CampusPulse.Api.Auth;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Users;

/// <summary>Body of <c>POST /me/identities/upt-microsoft/link/start</c>: the language of the email with the code (default English).</summary>
public sealed record LinkUptStartRequest(SignInLanguage Language = SignInLanguage.En);

/// <summary>Body of its 202: the code's lifetime, when another may be asked for, and where it went, masked.</summary>
public sealed record LinkUptStartResponse(int ExpiresInSeconds, int ResendAfterSeconds, string EmailHint);

/// <summary>Body of <c>POST /me/identities/upt-microsoft/link/verify</c>: the UPT account's Entra access token, as for the link itself, and the
/// emailed code.</summary>
public sealed record LinkUptVerifyRequest(string AccessToken, string Code);

/// <summary>
/// Linking a UPT Microsoft account to the signed-in account, a second way to sign in to it. When the account has an email of its own, a code
/// sent there confirms it, as for a change of that email (CampusPulse-ro/api#263): <c>POST /me/identities/upt-microsoft</c> answers 409
/// <c>link-code-required</c>, and <c>link/start</c> and <c>link/verify</c> do it. No code when the session signed in with an email code within
/// <see cref="CodeCounts"/>, or when the UPT account's address is the account's own email. The account's address gets a notice of every link.
/// </summary>
public static partial class UptLinkEndpoints
{
    /// <summary>How long the code of an email sign-in also counts for a link in that session: the step after a first sign-in.</summary>
    public static readonly TimeSpan CodeCounts = TimeSpan.FromMinutes(15);

    public static IEndpointRouteBuilder MapUptLink(this IEndpointRouteBuilder app)
    {
        var upt = app.MapGroup("/me/identities/upt-microsoft").RequireAuthorization().WithTags("Users");

        upt.MapPost("", Link)
            .RequireRateLimiting(RateLimitSetup.AccountPolicy)
            .WithName("LinkUpt")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.LinkUptProblem)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        upt.MapPost("/link/start", Start)
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .WithName("StartLinkUpt")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        upt.MapPost("/link/verify", Verify)
            .WithName("VerifyLinkUpt")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status409Conflict, OpenApiProblems.LinkUptProblem)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    /// <summary>
    /// Links a UPT Microsoft account (its Entra access token in the body) to the signed-in account, and answers the
    /// account. 200 also when it was linked already. 409 <c>identity-in-use</c> when that UPT account belongs to another
    /// CampusPulse account (accounts aren't merged), 409 <c>already-linked</c> when this account has a different UPT
    /// account, 409 <c>link-code-required</c> (with <c>emailHint</c>) when a code from the account's email is needed:
    /// <see cref="Start"/>, then <see cref="Verify"/>; 422 <c>microsoft-token-invalid</c>; 503 <c>microsoft-unavailable</c>.
    /// An account without a verified email gets the UPT account's, when it is a UPT address and no other account has it.
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> Link(MicrosoftTokenRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, EntraTokenValidator entra, IEmailSender sender, TimeProvider time, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!await Caller.Users(db, principal).AnyAsync(cancellationToken))
        {
            return MeEndpoint.NoAccount();
        }

        var (check, token) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return AuthEndpoints.MicrosoftProblem(check);
        }

        var logger = loggers.CreateLogger(MeEndpoint.LogCategory);
        var linked = await LinkAsync(db, principal, UptClaims.From(token!), proven: null, time.GetUtcNow(), cancellationToken);
        return await AnswerAsync(linked, sender, logger);
    }

    /// <summary>Emails the code <see cref="Verify"/> needs to the account's email: 202 with where it went, masked. 409
    /// <c>link-code-not-needed</c> when none is (<see cref="Link"/> does it, or says why not); 429 <c>too-many-codes</c> / 503
    /// <c>email-unavailable</c> as for email sign-in.</summary>
    internal static async Task<Results<Accepted<LinkUptStartResponse>, ProblemHttpResult>> Start(LinkUptStartRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, IEmailSender sender, TimeProvider time, HttpContext context, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (user.Email is not { } email || await SignIn.HasUptAsync(db, user, cancellationToken)
            || await SignedInWithCodeAsync(db, principal, time.GetUtcNow(), cancellationToken))
        {
            return Problems.Of(StatusCodes.Status409Conflict, "link-code-not-needed", "No code is needed",
                "UPT can be linked without a code (POST /me/identities/upt-microsoft), or is linked already.");
        }

        return await EmailCodes.SendAsync(db, sender, email, request.Language, CodePurpose.LinkUpt, time, context,
            loggers.CreateLogger(AuthEndpoints.LogCategory), cancellationToken) is { } notSent
            ? notSent
            : TypedResults.Accepted((string?)null, new LinkUptStartResponse(EmailCodes.Started.ExpiresInSeconds,
                EmailCodes.Started.ResendAfterSeconds, Emails.Mask(email)));
    }

    /// <summary>Links the UPT account with the code emailed to the account's address, and answers as <see cref="Link"/>; 200 also when it is linked
    /// already (a double tap). 400 <c>invalid-code</c> / <c>code-burned</c> as for email sign-in. The code's use and the link commit together: a link
    /// that is refused (409) leaves the code usable.</summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> Verify(LinkUptVerifyRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, EntraTokenValidator entra, IEmailSender sender, TimeProvider time, HttpContext http, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        var (check, token) = await entra.ValidateAsync(request.AccessToken, cancellationToken);
        if (check != EntraCheck.Valid)
        {
            return AuthEndpoints.MicrosoftProblem(check);
        }

        var upt = UptClaims.From(token!);
        var now = time.GetUtcNow();
        var logger = loggers.CreateLogger(MeEndpoint.LogCategory);
        if (user.Email is not { } email || await OwnerAsync(db, upt.Oid, cancellationToken) == user.Id)
        {
            return await AnswerAsync(await LinkAsync(db, principal, upt, proven: null, now, cancellationToken), sender, logger);
        }

        Linked linked;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (await EmailCodes.CheckAsync(db, email, request.Code, CodePurpose.LinkUpt, now, http, loggers.CreateLogger(AuthEndpoints.LogCategory),
                    cancellationToken) is { } wrong)
            {
                await transaction.CommitAsync(cancellationToken); // the attempt counts
                db.ChangeTracker.Clear();
                // A double tap: the other request held the code until it had linked UPT.
                return await OwnerAsync(db, upt.Oid, cancellationToken) == user.Id
                    ? TypedResults.Ok(await FreshMeAsync(db, user.Id, cancellationToken))
                    : wrong;
            }

            linked = await LinkAsync(db, principal, upt, email, now, cancellationToken);
            if (linked.Me is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }

        return await AnswerAsync(linked, sender, logger);
    }

    /// <summary>What became of a link: the account (<see cref="Me"/>) or why not (<see cref="Refused"/>), and the notice of a new one.</summary>
    private sealed record Linked(MeResponse? Me, ProblemHttpResult? Refused = null, EmailMessage? Notice = null, bool New = false);

    /// <summary>Links <paramref name="upt"/> to the signed-in account. <paramref name="proven"/>: the address whose code the caller checked (null: none).</summary>
    private static async Task<Linked> LinkAsync(CampusPulseDbContext db, ClaimsPrincipal principal, UptClaims upt, string? proven, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A unique key refuses the link when a request at the same moment got there first: the state is read again and
        // the checks below answer (this same link, made by a double tap, is a 200). Another account taking the address
        // means linking again without it. Should the clash persist, the key it hit says which conflict it is.
        var withEmail = true;
        for (var attempt = 1; ; attempt++)
        {
            var user = await Caller.Users(db, principal).FirstOrDefaultAsync(cancellationToken);
            if (user is null)
            {
                return new(null, MeEndpoint.NoAccount());
            }

            // Each answer rests on one row read once (READ COMMITTED: every query sees the latest commits, so two queries
            // can see different moments). A request linking the same UPT account at the same moment can only add "this
            // account has this UPT account", which each step answers with 200; a 409 always names a conflict that is in
            // the committed data (#71).
            var owner = await OwnerAsync(db, upt.Oid, cancellationToken);
            if (owner == user.Id)
            {
                return new(await FreshMeAsync(db, user.Id, cancellationToken));
            }

            if (owner is not null
                || await db.Users.AnyAsync(u => u.EntraObjectId == upt.Oid && u.Id != user.Id, cancellationToken))
            {
                return new(null, IdentityInUse());
            }

            var mine = await db.UserIdentities.Where(i => i.UserId == user.Id && i.Provider == UserIdentity.UptMicrosoft)
                .Select(i => i.Subject).FirstOrDefaultAsync(cancellationToken);
            if (mine == upt.Oid)
            {
                return new(await FreshMeAsync(db, user.Id, cancellationToken)); // linked since the owner was read
            }

            // Another UPT account: an identity, or the previous release's entra_object_id without one.
            if ((mine ?? user.EntraObjectId) is { } other && other != upt.Oid)
            {
                return new(null, AlreadyLinked());
            }

            if (user.Email is { } own && own != proven && own != upt.VerifiedEmail && !await SignedInWithCodeAsync(db, principal, now, cancellationToken))
            {
                return new(null, CodeRequired(own)); // also when the account's email changed since the code was sent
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
                return new(await MeResponse.OfAsync(db, user, cancellationToken), New: true, Notice: user.Email is { } to
                    ? SignInEmail.SignInMethodAdded(to, upt.Email, user.Language == AppLanguage.Ro ? SignInLanguage.Ro : SignInLanguage.En)
                    : null);
            }
            catch (DbUpdateException e) when (SignIn.UniqueViolation(e) is { } key)
            {
                db.ChangeTracker.Clear();
                withEmail &= key != EmailKey;
                if (attempt == 3)
                {
                    return new(null, key == OneUptPerAccountKey ? AlreadyLinked() : IdentityInUse());
                }
            }
        }
    }

    /// <summary>The answer; for a new link, once it is committed, the notice first.</summary>
    private static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> AnswerAsync(Linked linked, IEmailSender sender, ILogger logger)
    {
        if (linked.New)
        {
            LogUptLinked(logger);
        }

        if (linked.Notice is { } notice)
        {
            await AccountNotices.SendAsync(sender, notice, "sign-in method added", logger);
        }

        return linked.Me is { } me ? TypedResults.Ok(me) : linked.Refused!;
    }

    /// <summary>Whether the session signed in with an email code within <see cref="CodeCounts"/>.</summary>
    private static async Task<bool> SignedInWithCodeAsync(CampusPulseDbContext db, ClaimsPrincipal principal, DateTimeOffset now, CancellationToken cancellationToken) =>
        await Sessions.OfAsync(db, principal, cancellationToken) is { } session
        && await db.RefreshTokens.Where(t => t.FamilyId == session && t.Method == SignIn.EmailMethod).MinAsync(t => (DateTimeOffset?)t.CreatedAt, cancellationToken)
            > now - CodeCounts;

    /// <summary>The account a UPT account is linked to.</summary>
    private static Task<Guid?> OwnerAsync(CampusPulseDbContext db, string oid, CancellationToken cancellationToken) =>
        db.UserIdentities.Where(i => i.Provider == UserIdentity.UptMicrosoft && i.Subject == oid).Select(i => (Guid?)i.UserId).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The account as committed now: a request that finds its link already made by another one answers what
    /// that one wrote (the UPT email, the name).</summary>
    private static async Task<MeResponse> FreshMeAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await MeResponse.OfAsync(db, await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, cancellationToken), cancellationToken);

    /// <summary>The unique index on the account email, and the one that allows one UPT account per account.</summary>
    private const string EmailKey = "ix_users_verified_email";
    private const string OneUptPerAccountKey = "ix_user_identities_user_id_provider";

    private static ProblemHttpResult CodeRequired(string email) => Problems.Of(StatusCodes.Status409Conflict, "link-code-required",
        "A code is needed", "Linking a UPT account needs a code from this account's email: POST /me/identities/upt-microsoft/link/start sends it.",
        new Dictionary<string, object?> { ["emailHint"] = Emails.Mask(email) });

    private static ProblemHttpResult AlreadyLinked() => Problems.Of(StatusCodes.Status409Conflict, "already-linked",
        "Another UPT account is linked", "This account already has a UPT account. Unlink it first.");

    private static ProblemHttpResult IdentityInUse() => Problems.Of(StatusCodes.Status409Conflict, "identity-in-use",
        "UPT account in use", "This UPT account belongs to another CampusPulse account. Sign in with it there, or unlink it there first.");

    [LoggerMessage(EventId = 21, Level = LogLevel.Information, Message = "UPT account linked")]
    private static partial void LogUptLinked(ILogger logger);
}
