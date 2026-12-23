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

/// <summary>Body of <c>POST /me/email/start</c> and <c>POST /me/email/change/start</c>: the address to add (or to change
/// to), and the language of the email with the code (default English).</summary>
public sealed record AddEmailStartRequest(string Email, SignInLanguage Language = SignInLanguage.En);

/// <summary>Body of <c>POST /me/email/change/verify</c>: the new address, the code emailed to it, the code emailed to the
/// account's current address (<see cref="CurrentCode"/>, needed when <c>change/start</c> said
/// <c>currentCodeRequired</c>), and the language of the notice sent to the old address (default English).</summary>
public sealed record ChangeEmailVerifyRequest(string Email, string Code, string? CurrentCode = null, SignInLanguage Language = SignInLanguage.En);

/// <summary>One wrong code in a refused <c>POST /me/email/change/verify</c> (<c>wrongCodes</c>): its request field
/// (<c>code</c> or <c>currentCode</c>), whether it is <see cref="Burned"/> (5 wrong tries) or <see cref="Expired"/> (no
/// code to match any more: it expired, was used, or none was sent). Either way only new codes help, so the app offers to
/// send them; when both are false it was mistyped: type it again.</summary>
public sealed record WrongCode(string Field, bool Burned, bool Expired);

/// <summary>Body of <c>POST /me/email/change/start</c>'s 202: the codes' lifetime, when another may be asked for, and
/// <see cref="CurrentCodeRequired"/>: a code went to the account's current address too, and verify needs it
/// (<c>currentCode</c>), because the account has no UPT account linked, or only one linked recently.</summary>
public sealed record ChangeEmailStartResponse(int ExpiresInSeconds, int ResendAfterSeconds, bool CurrentCodeRequired);

/// <summary>
/// The account's verified email, confirmed with the same code as email sign-in (<see cref="EmailCodes"/>: its rules and
/// limits, one live code per address).
/// <list type="bullet">
/// <item><b>Adding</b> one (<c>/me/email/*</c>) to an account that has none: one made with UPT whose address another
/// account had, or one that isn't a UPT address (#65). Without one such an account can only sign in with UPT, so it
/// can never unlink it.</item>
/// <item><b>Changing</b> it (<c>/me/email/change/*</c>, #75): codes to UPT's Outlook land in Junk, so a student may
/// replace their UPT address with a personal one; every code goes there from then on, the old address is remembered
/// (<see cref="PreviousEmail"/>) and gets a notice. A code from the new address always; from the current one too when
/// no linked UPT account stands for the owner (<see cref="SignIn.ChangeNeedsCurrentCodeAsync"/>): without one, a session
/// someone took could move the account for good (email sign-in to the old address answers
/// <c>account-uses-another-email</c>, and there is no UPT way back). With one, the owner gets back in through UPT, and the
/// current address is often UPT's own, where codes land in Junk; so for two weeks after the change UPT is unlinked only with
/// a code from the address the account had before (<see cref="UptUnlinkEndpoints"/>).</item>
/// </list>
/// </summary>
public static partial class AccountEmailEndpoints
{
    public static IEndpointRouteBuilder MapAccountEmail(this IEndpointRouteBuilder app)
    {
        var email = app.MapGroup("/me/email").RequireAuthorization().WithTags("Users");

        // Each start emails an address the caller names: the per-network email limit, as for /auth/email/start.
        email.MapPost("/start", Start)
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .WithName("StartAddEmail")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        email.MapPost("/verify", Verify)
            .WithName("VerifyAddEmail")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        email.MapPost("/change/start", StartChange)
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .WithName("StartChangeEmail")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        email.MapPost("/change/verify", VerifyChange)
            .WithName("VerifyChangeEmail")
            .ProducesProblemWith(StatusCodes.Status400BadRequest, OpenApiProblems.WrongCodesProblem)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    /// <summary>
    /// Emails a code to the address to add: 202. 400 <c>invalid-email</c>; 409 <c>email-already-verified</c> when the
    /// account has an email (change it with <see cref="StartChange"/>); 409 <c>email-in-use</c> when another account has this one (it would need merging, which
    /// isn't offered); 429 <c>too-many-codes</c> / 503 <c>email-unavailable</c> as for email sign-in.
    /// </summary>
    internal static async Task<Results<Accepted<EmailStartResponse>, ProblemHttpResult>> Start(AddEmailStartRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, IEmailSender sender, TimeProvider time, HttpContext context,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (await RefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        return await EmailCodes.SendAsync(db, sender, Emails.Normalize(request.Email), request.Language, CodePurpose.AddEmail, time, context,
            loggers.CreateLogger(AuthEndpoints.LogCategory), cancellationToken) is { } notSent
            ? notSent
            : TypedResults.Accepted((string?)null, EmailCodes.Started);
    }

    /// <summary>
    /// Adds the address with the code emailed to it, and answers the account (200 <see cref="MeResponse"/>; also when this
    /// address was added already, so a retry is safe). 400 <c>invalid-code</c> / <c>code-burned</c> as for email sign-in,
    /// and the refusals of <see cref="Start"/>.
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> Verify(EmailVerifyRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, HttpContext http, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (Emails.IsValid(request.Email) && user.Email == Emails.Normalize(request.Email))
        {
            return TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
        }

        if (await RefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        var email = Emails.Normalize(request.Email);
        var logger = loggers.CreateLogger(AuthEndpoints.LogCategory);
        // The code's use and the new email commit together, so a double tap's other request, waiting on the code, finds
        // the address added (#71).
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await EmailCodes.CheckAsync(db, email, request.Code, CodePurpose.AddEmail, time.GetUtcNow(), http, logger, cancellationToken) is { } wrong)
        {
            await transaction.CommitAsync(cancellationToken); // the attempt counts
            db.ChangeTracker.Clear();
            var current = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            return current?.Email == email ? TypedResults.Ok(await MeResponse.OfAsync(db, current, cancellationToken)) : wrong;
        }

        var account = await db.Users.SingleOrDefaultAsync(u => u.Id == user.Id, cancellationToken);
        if (account is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (account.Email is not null && account.Email != email)
        {
            return EmailAlreadyVerified(); // another address was added at the same moment
        }

        var uptEmail = await db.UserIdentities.Where(i => i.UserId == account.Id && i.Provider == UserIdentity.UptMicrosoft)
            .Select(i => i.Email).FirstOrDefaultAsync(cancellationToken);
        account.AddEmail(email, uptEmail, time.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (SignIn.IsUniqueViolation(e))
        {
            return EmailInUse(); // another account got it at the same moment
        }

        LogEmailAdded(logger);
        return TypedResults.Ok(await MeResponse.OfAsync(db, account, cancellationToken));
    }

    /// <summary>
    /// Emails a code to the address to change the account's email to, and, when no linked UPT account stands for the owner
    /// (<see cref="SignIn.ChangeNeedsCurrentCodeAsync"/>), one to its current address (naming the new address masked), both at once and all or nothing: 202 with
    /// <see cref="ChangeEmailStartResponse.CurrentCodeRequired"/>. 400 <c>invalid-email</c>; 409 <c>no-email</c> when the
    /// account has none (add one with <see cref="Start"/>); 409 <c>email-unchanged</c> when it is the account's address
    /// already; 409 <c>email-in-use</c> when another account has it; 429 <c>too-many-codes</c> / 503
    /// <c>email-unavailable</c> as for email sign-in, for either address.
    /// </summary>
    internal static async Task<Results<Accepted<ChangeEmailStartResponse>, ProblemHttpResult>> StartChange(AddEmailStartRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, IEmailSender sender, TimeProvider time, HttpContext context,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (Emails.IsValid(request.Email) && user.Email == Emails.Normalize(request.Email))
        {
            return EmailUnchanged();
        }

        if (await ChangeRefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        var email = Emails.Normalize(request.Email);
        var logger = loggers.CreateLogger(AuthEndpoints.LogCategory);
        var currentRequired = await SignIn.ChangeNeedsCurrentCodeAsync(db, user, time.GetUtcNow(), cancellationToken);
        List<EmailCodes.CodeEmail> codes = [new(email, request.Language, CodePurpose.ChangeEmail)];
        if (currentRequired)
        {
            codes.Add(new(user.Email!, request.Language, CodePurpose.ConfirmEmailChange, ChangeTo: email));
        }

        // Both at once, all or nothing (#81): a 429 at either address issues neither; a failed send withdraws both.
        return await EmailCodes.SendAllAsync(db, sender, codes, time, context, logger, cancellationToken) is { } notSent
            ? notSent
            : TypedResults.Accepted((string?)null,
                new ChangeEmailStartResponse(EmailCodes.Started.ExpiresInSeconds, EmailCodes.Started.ResendAfterSeconds, currentRequired));
    }

    /// <summary>
    /// Makes the address the account's email with the code emailed to it (and, when start said so, the one emailed to the
    /// current address), and answers the account (200 <see cref="MeResponse"/>; also when it is the account's address
    /// already, so a retry is safe). The codes' use and the change commit together, with the account's row locked, so a
    /// double tap's other request finds the change made, and two changes at once run one after the other. The codes are
    /// used only when all are right (<see cref="EmailCodes.CheckAllAsync"/>). The account's other sessions end with the change
    /// (<see cref="Sessions.EndOthersAsync"/>). Then a notice goes to the old address
    /// (<see cref="SignInEmail.EmailChanged"/>): when it can't be sent, the change stands.
    /// <para>400 <c>current-code-required</c> without <c>currentCode</c> when it is needed. A wrong code is a 400 naming
    /// the first wrong one, <c>invalid-code</c> / <c>code-burned</c> (the new address's) or <c>invalid-current-code</c> /
    /// <c>current-code-burned</c>, with <c>wrongCodes</c> giving every wrong one's field and whether it is burned or
    /// expired (<see cref="WrongCode"/>); a
    /// right one stays usable. 409 <c>email-changed</c> when the account's email changed since the current code was
    /// sent. And the refusals of <see cref="StartChange"/>.</para>
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> VerifyChange(ChangeEmailVerifyRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, EndedSessions ended, IEmailSender sender, TimeProvider time, HttpContext http, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (Emails.IsValid(request.Email) && user.Email == Emails.Normalize(request.Email))
        {
            return TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
        }

        if (await ChangeRefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        var email = Emails.Normalize(request.Email);
        var current = user.Email!; // ChangeRefusalAsync: the account has one
        var currentRequired = await SignIn.ChangeNeedsCurrentCodeAsync(db, user, time.GetUtcNow(), cancellationToken);
        if (currentRequired && string.IsNullOrWhiteSpace(request.CurrentCode))
        {
            return CurrentCodeRequired();
        }

        var logger = loggers.CreateLogger(AuthEndpoints.LogCategory);
        string oldEmail;
        User account;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            List<(string, string?, CodePurpose)> codes = [(email, request.Code, CodePurpose.ChangeEmail)];
            if (currentRequired)
            {
                codes.Add((current, request.CurrentCode, CodePurpose.ConfirmEmailChange));
            }

            var checks = await EmailCodes.CheckAllAsync(db, codes, time.GetUtcNow(), http, logger, cancellationToken);
            if (checks.Any(c => c.Check != CodeCheck.Accepted))
            {
                await transaction.CommitAsync(cancellationToken); // the attempts count
                db.ChangeTracker.Clear();
                // A double tap: the other request held the codes until it had made the change (#71).
                var fresh = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
                return fresh?.Email == email ? TypedResults.Ok(await MeResponse.OfAsync(db, fresh, cancellationToken)) : WrongCodes(checks);
            }

            // Locked after the codes (as add-email updates it): a second change waits here and replaces this one's address.
            var locked = (await db.Users.FromSql($"SELECT * FROM users WHERE id = {user.Id} FOR UPDATE").ToListAsync(cancellationToken))
                .SingleOrDefault();
            if (locked is null)
            {
                return MeEndpoint.NoAccount();
            }

            if (locked.Email is not { } previous)
            {
                return NoEmail();
            }

            if (previous == email)
            {
                await transaction.CommitAsync(cancellationToken);
                return TypedResults.Ok(await MeResponse.OfAsync(db, locked, cancellationToken));
            }

            if (!currentRequired && await SignIn.ChangeNeedsCurrentCodeAsync(db, locked, time.GetUtcNow(), cancellationToken))
            {
                return CurrentCodeRequired(); // UPT was unlinked at the same moment (rolled back: the code stays usable)
            }

            if (currentRequired && previous != current)
            {
                return EmailChanged(); // the current code proved an address that isn't the account's any more (rolled back)
            }

            var changedAt = time.GetUtcNow();
            locked.ChangeEmail(email, changedAt);
            // The old address stays the account's in one way (PreviousEmail): back to an old one, it is current again.
            await db.PreviousEmails.Where(p => p.UserId == locked.Id && p.Email == email).ExecuteDeleteAsync(cancellationToken);
            if (await db.PreviousEmails.FindAsync([locked.Id, previous], cancellationToken) is { } before)
            {
                before.Again(changedAt);
            }
            else
            {
                db.PreviousEmails.Add(new PreviousEmail(locked.Id, previous, changedAt));
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await Sessions.EndOthersAsync(db, ended, locked.Id, await Sessions.OfAsync(db, principal, cancellationToken), changedAt, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException e) when (SignIn.IsUniqueViolation(e))
            {
                return EmailInUse(); // another account got it at the same moment
            }

            oldEmail = previous;
            account = locked;
        }

        LogEmailChanged(logger);
        await NotifyOldAddressAsync(sender, oldEmail, email, request.Language, logger);
        return TypedResults.Ok(await MeResponse.OfAsync(db, account, cancellationToken));
    }

    /// <summary>Tells the old address where the account's codes go now. Best effort, after the change has committed and
    /// whether or not the client still waits: a failure is logged (never the address) and the change stands.</summary>
    private static async Task NotifyOldAddressAsync(IEmailSender sender, string oldEmail, string newEmail, SignInLanguage language,
        ILogger logger)
    {
        bool sent;
        try
        {
            sent = sender.IsConfigured && await sender.SendAsync(SignInEmail.EmailChanged(oldEmail, newEmail, language), CancellationToken.None);
        }
        catch (Exception e)
        {
            LogNoticeFailed(logger, e.GetType().Name);
            return;
        }

        if (!sent)
        {
            LogNoticeFailed(logger, "not sent");
        }
    }

    private static async Task<ProblemHttpResult?> RefusalAsync(CampusPulseDbContext db, User user, string email,
        CancellationToken cancellationToken) =>
        user.Email is not null ? EmailAlreadyVerified() : await AddressRefusalAsync(db, user, email, cancellationToken);

    private static async Task<ProblemHttpResult?> ChangeRefusalAsync(CampusPulseDbContext db, User user, string email,
        CancellationToken cancellationToken) =>
        user.Email is null ? NoEmail() : await AddressRefusalAsync(db, user, email, cancellationToken);

    /// <summary>400 <c>invalid-email</c>, or 409 <c>email-in-use</c> when another account has the address.</summary>
    private static async Task<ProblemHttpResult?> AddressRefusalAsync(CampusPulseDbContext db, User user, string email,
        CancellationToken cancellationToken)
    {
        if (!Emails.IsValid(email))
        {
            return EmailCodes.InvalidEmail();
        }

        // Another account's, not this one's: a double tap's other request may have just added it here (#71).
        var normalized = Emails.Normalize(email);
        return await db.Users.AnyAsync(u => u.Email == normalized && u.Id != user.Id, cancellationToken) ? EmailInUse() : null;
    }

    private static ProblemHttpResult EmailAlreadyVerified() => Problems.Of(StatusCodes.Status409Conflict, "email-already-verified",
        "This account has an email", "This account has an email already. To replace it, use /me/email/change.");

    private static ProblemHttpResult NoEmail() => Problems.Of(StatusCodes.Status409Conflict, "no-email",
        "This account has no email", "This account has no email to change. Add one with /me/email/start.");

    private static ProblemHttpResult CurrentCodeRequired() => Problems.Of(StatusCodes.Status400BadRequest, "current-code-required",
        "The code from the current address is needed",
        "This account has no UPT account linked, or only one linked recently, so changing its email needs the code sent to its "
        + "current address too (currentCode).");

    private static ProblemHttpResult EmailChanged() => Problems.Of(StatusCodes.Status409Conflict, "email-changed",
        "The account's email changed meanwhile", "The account's email changed since the codes were sent. Start again.");

    /// <summary>The 400 of a wrong code at <see cref="VerifyChange"/>: the type names the first wrong one (the new
    /// address's, then the current one's); <c>wrongCodes</c> gives every wrong one's field and whether it is burned or
    /// expired, so the app can say which to retype and when to send new codes (#77).</summary>
    private static ProblemHttpResult WrongCodes(IReadOnlyList<(CodeCheck Check, bool Expired)> checks)
    {
        string[] fields = ["code", "currentCode"];
        var wrong = checks.Select((c, i) => (c.Check, c.Expired, field: fields[i])).Where(c => c.Check != CodeCheck.Accepted).ToList();
        var (first, _, field) = wrong[0];
        var current = field == "currentCode";
        var extensions = new Dictionary<string, object?>
        {
            ["wrongCodes"] = wrong.Select(w => new WrongCode(w.field, w.Check == CodeCheck.Burned, w.Expired)).ToArray(),
        };
        return first == CodeCheck.Burned
            ? Problems.Of(StatusCodes.Status400BadRequest, current ? "current-code-burned" : "code-burned", "Too many wrong codes",
                current
                    ? "The code sent to the current address can't be used any more: start again for new codes."
                    : "This code can't be used any more: ask for a new one.", extensions)
            : Problems.Of(StatusCodes.Status400BadRequest, current ? "invalid-current-code" : "invalid-code", "Wrong or expired code",
                current
                    ? "Check the code in the latest email to the current address, or start again."
                    : "Check the code in the latest email, or ask for a new one.", extensions);
    }

    private static ProblemHttpResult EmailUnchanged() => Problems.Of(StatusCodes.Status409Conflict, "email-unchanged",
        "This is the account's email", "This address is the account's email already.");

    private static ProblemHttpResult EmailInUse() => Problems.Of(StatusCodes.Status409Conflict, "email-in-use",
        "Another account has this email", "Another CampusPulse account signs in with this address. Use another one.");

    [LoggerMessage(EventId = 106, Level = LogLevel.Information, Message = "A verified email was added to an account")]
    private static partial void LogEmailAdded(ILogger logger);

    [LoggerMessage(EventId = 107, Level = LogLevel.Information, Message = "An account's email was changed")]
    private static partial void LogEmailChanged(ILogger logger);

    [LoggerMessage(EventId = 112, Level = LogLevel.Warning, Message = "The email-changed notice to the old address wasn't sent: {Reason}")]
    private static partial void LogNoticeFailed(ILogger logger, string reason);
}
