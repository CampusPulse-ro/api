using System.Globalization;
using CampusPulse.Api.Accounts.Email;
using CampusPulse.Api.Auth;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Accounts;

/// <summary>
/// One-time codes that prove an email address, for every flow that needs one: signing in by email
/// (<c>/auth/email/*</c>), reconnecting UPT to the account it was unlinked from (<c>/auth/microsoft/reconnect/*</c>),
/// adding an email to an account (<c>/me/email/*</c>) and changing it (<c>/me/email/change/*</c>). A code proves the address whatever it is asked for, so the flows
/// share one live code per address and its limits (<see cref="EmailSignInCode"/>): 10 minutes, 5 attempts, 3 codes per
/// 15 minutes and 10 a day. Logs outcomes only: never a code or an address.
/// </summary>
internal static partial class EmailCodes
{
    /// <summary>The 202 of every start: how long the code is valid, and when the app may offer to send another.</summary>
    internal static EmailStartResponse Started => new((int)EmailSignInCode.Lifetime.TotalSeconds, AuthEndpoints.ResendAfterSeconds);

    /// <summary>The network a request comes from, as codes are counted by (<see cref="EmailSignInCode"/>).</summary>
    private static string NetworkOf(HttpContext context) =>
        context.RequestServices.GetRequiredService<CampusPulseTokens>().NetworkMark(RateLimitSetup.AddressKey(context.Connection.RemoteIpAddress));

    /// <summary>One code email: the address (normalized), the email's language and purpose, and for
    /// <see cref="CodePurpose.ConfirmEmailChange"/> the address the account's email would change to (named, masked).</summary>
    internal sealed record CodeEmail(string Email, SignInLanguage Language, CodePurpose Purpose, string? ChangeTo = null);

    /// <summary>
    /// Issues a code to <paramref name="email"/> (normalized) and sends it: null once sent, else the answer. 429
    /// <c>too-many-codes</c> (with Retry-After) past the address's limits; 503 <c>email-unavailable</c> without a sender,
    /// or when sending fails: then the code is withdrawn (not counted) and the one it replaced works again.
    /// </summary>
    internal static Task<ProblemHttpResult?> SendAsync(CampusPulseDbContext db, IEmailSender sender, string email,
        SignInLanguage language, CodePurpose purpose, TimeProvider time, HttpContext context, ILogger logger,
        CancellationToken cancellationToken) =>
        SendAllAsync(db, sender, [new CodeEmail(email, language, purpose)], time, context, logger, cancellationToken);

    /// <summary>
    /// <see cref="SendAsync"/> for several addresses at once, all or nothing (#81). Every address's limits are checked
    /// first (rows locked in address order): a 429 at any issues no code (Retry-After the longest wait). Then the codes
    /// are issued in one transaction and the emails go out in parallel, so two take as long as the slower one. When any
    /// can't be sent, every code is withdrawn once the sends are done, and the ones they replaced work again; a
    /// failed email doesn't count against its address's limits, a delivered one still does (else failures elsewhere
    /// would let an address be sent mail without end). A delivered code works until then; used by then, it isn't
    /// withdrawn.
    /// </summary>
    internal static async Task<ProblemHttpResult?> SendAllAsync(CampusPulseDbContext db, IEmailSender sender, IReadOnlyList<CodeEmail> emails,
        TimeProvider time, HttpContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (!sender.IsConfigured)
        {
            return Unavailable("No email sender is configured on this server.");
        }

        var (now, network) = (time.GetUtcNow(), NetworkOf(context));
        var issued = new List<(CodeEmail Email, string Code, EmailSignInCode.Replaced Replaced)>();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var rows = new List<(CodeEmail Email, EmailSignInCode Row)>();
            foreach (var email in emails.OrderBy(e => e.Email, StringComparer.Ordinal))
            {
                rows.Add((email, (await LockAsync(db, email.Email, create: true, cancellationToken))!));
            }

            // All checked before any is issued: a refusal leaves nothing changed, in the database or in the context.
            if (rows.Select(r => r.Row.SendRefusal(network, now)).Max() is { } wait)
            {
                var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
                context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                return Problems.Of(StatusCodes.Status429TooManyRequests, "too-many-codes", "Too many codes for this address",
                    $"Try again in {seconds} s.");
            }

            foreach (var (email, row) in rows)
            {
                var code = EmailSignInCode.NewCode();
                issued.Add((email, code, row.Issue(code, network, now)));
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // Sent and, when that fails, withdrawn whether or not the client is still waiting: a code issued and counted
        // must not be left behind by a dropped connection. The sender's own timeout bounds it.
        var sent = await Task.WhenAll(issued.Select(i =>
            TrySendAsync(sender, SignInEmail.Compose(i.Email.Email, i.Code, i.Email.Language, i.Email.Purpose, i.Email.ChangeTo), logger)));
        if (sent.All(s => s))
        {
            foreach (var (email, _, _) in issued)
            {
                LogCodeSent(logger, email.Purpose);
            }

            return null;
        }

        // Each withdrawal is tried, whatever the others do: a database error on one mustn't leave the next code live.
        for (var i = 0; i < issued.Count; i++)
        {
            var (email, _, replaced) = issued[i];
            try
            {
                await WithdrawAsync(db, email.Email, now, replaced, delivered: sent[i], CancellationToken.None);
            }
            catch (Exception e)
            {
                LogWithdrawFailed(logger, email.Purpose, e.GetType().Name);
            }

            if (sent[i])
            {
                LogCodeWithdrawn(logger, email.Purpose);
            }
            else
            {
                LogCodeNotDelivered(logger, email.Purpose);
            }
        }

        return Unavailable("The email couldn't be sent. Try again later.");
    }

    /// <summary>Sends one email: false when the provider refused it or the sender failed in any way. Any sender fault is a
    /// failed send, so its code is withdrawn rather than left issued behind a 500. The exception's message isn't logged (a
    /// sender's may quote the address), its type and stack trace are.</summary>
    private static async Task<bool> TrySendAsync(IEmailSender sender, EmailMessage message, ILogger logger)
    {
        try
        {
            return await sender.SendAsync(message, CancellationToken.None);
        }
        catch (Exception e)
        {
            LogSenderFailed(logger, e.GetType().Name, e.StackTrace);
            return false;
        }
    }

    /// <summary>
    /// Checks <paramref name="code"/> (spaces in it ignored) against <paramref name="email"/>'s live code: null when it is
    /// right (the code is used up), else 400 <c>invalid-code</c> (wrong, expired or used; the attempt is counted) or 400
    /// <c>code-burned</c> (the 5th wrong attempt: ask for a new one).
    /// <para>Alone it commits in a transaction of its own and clears the context. Inside the caller's transaction it keeps
    /// the code row locked until the caller commits, so the change the code allows commits together with the code's use:
    /// an identical request waiting on the row then sees both (#71). The caller commits a refusal too (the attempt
    /// counts).</para>
    /// </summary>
    internal static async Task<ProblemHttpResult?> CheckAsync(CampusPulseDbContext db, string email, string? code, CodePurpose purpose,
        DateTimeOffset now, HttpContext context, ILogger logger, CancellationToken cancellationToken)
    {
        var alone = db.Database.CurrentTransaction is null;
        CodeCheck check;
        var transaction = alone ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            var row = await LockAsync(db, email, create: false, cancellationToken);
            check = row?.Check(EmailSignInCode.Clean(code), NetworkOf(context), now) ?? CodeCheck.Invalid;
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }

        if (alone)
        {
            db.ChangeTracker.Clear();
        }

        if (check == CodeCheck.Accepted)
        {
            return null;
        }

        LogCodeRefused(logger, purpose, check.ToString());
        return check == CodeCheck.Burned
            ? Problems.Of(StatusCodes.Status400BadRequest, "code-burned", "Too many wrong codes",
                "This code can't be used any more: ask for a new one.")
            : Problems.Of(StatusCodes.Status400BadRequest, "invalid-code", "Wrong or expired code",
                "Check the code in the latest email, or ask for a new one.");
    }

    /// <summary>
    /// Checks several codes at once, each against its own address's live code (spaces ignored), inside the caller's
    /// transaction: the rows are locked in address order, so two requests sharing addresses can't deadlock, and stay
    /// locked until the caller commits (as <see cref="CheckAsync"/> inside a transaction, #71). <b>All or nothing:</b>
    /// when every code is right, all are used up (each <see cref="CodeCheck.Accepted"/>); otherwise only the wrong ones
    /// are checked (their attempts count, the 5th burns them), and the right ones are left unused, reported
    /// <see cref="CodeCheck.Accepted"/>, so a typo in one doesn't cost the other. The caller commits either way.
    /// <c>Expired</c>: a refused code that had no live code to match (expired, used up, or none sent), so only a new one
    /// helps, as for a burned one (#77).
    /// </summary>
    internal static async Task<IReadOnlyList<(CodeCheck Check, bool Expired)>> CheckAllAsync(CampusPulseDbContext db,
        IReadOnlyList<(string Email, string? Code, CodePurpose Purpose)> codes, DateTimeOffset now, HttpContext context, ILogger logger,
        CancellationToken cancellationToken)
    {
        var rows = new Dictionary<string, EmailSignInCode?>(StringComparer.Ordinal);
        foreach (var email in codes.Select(c => c.Email).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            rows[email] = await LockAsync(db, email, create: false, cancellationToken);
        }

        var typed = codes.Select(c => (c.Email, Code: EmailSignInCode.Clean(c.Code), c.Purpose)).ToList();
        var network = NetworkOf(context);
        var right = typed.Select(c => rows[c.Email]?.Matches(c.Code, network, now) == true).ToList();
        var live = typed.Select(c => rows[c.Email]?.IsLive(now) == true).ToList();
        var allRight = right.All(r => r);
        var checks = typed.Select((c, i) => allRight || !right[i] ? rows[c.Email]?.Check(c.Code, network, now) ?? CodeCheck.Invalid : CodeCheck.Accepted)
            .ToList();
        await db.SaveChangesAsync(cancellationToken);
        for (var i = 0; i < checks.Count; i++)
        {
            if (checks[i] != CodeCheck.Accepted)
            {
                LogCodeRefused(logger, typed[i].Purpose, checks[i].ToString());
            }
        }

        return [.. checks.Select((check, i) => (check, check == CodeCheck.Invalid && !live[i]))];
    }

    internal static ProblemHttpResult InvalidEmail() => Problems.Of(StatusCodes.Status400BadRequest, "invalid-email",
        "Not an email address", "email must be a plain address like name@example.com.");

    private static ProblemHttpResult Unavailable(string detail) =>
        Problems.Of(StatusCodes.Status503ServiceUnavailable, "email-unavailable", "Email sign-in unavailable", detail);

    /// <summary>The address's code row, locked for this transaction; with <paramref name="create"/>, made first when
    /// missing (two first requests at once can't both insert).</summary>
    private static async Task<EmailSignInCode?> LockAsync(CampusPulseDbContext db, string email, bool create,
        CancellationToken cancellationToken)
    {
        if (create)
        {
            var none = Array.Empty<DateTimeOffset>();
            var epoch = DateTimeOffset.UnixEpoch;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO email_sign_in_codes (email, expires_at, attempts, created_at, sends)
                VALUES ({email}, {epoch}, 0, {epoch}, {none})
                ON CONFLICT (email) DO NOTHING
                """, cancellationToken);
        }

        return (await db.EmailSignInCodes.FromSql($"SELECT * FROM email_sign_in_codes WHERE email = {email} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
    }

    /// <summary>Takes back the code issued at <paramref name="issuedAt"/> and puts back the one it
    /// <paramref name="replaced"/>, unless a newer code replaced it meanwhile (or it was used); its send too, unless the
    /// email was <paramref name="delivered"/>.</summary>
    private static async Task WithdrawAsync(CampusPulseDbContext db, string email, DateTimeOffset issuedAt,
        EmailSignInCode.Replaced replaced, bool delivered, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(db, email, create: false, cancellationToken) is { } row && row.IssuedAt(issuedAt))
        {
            row.Withdraw(issuedAt, replaced, delivered);
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "Email code sent ({Purpose})")]
    private static partial void LogCodeSent(ILogger logger, CodePurpose purpose);

    [LoggerMessage(EventId = 108, Level = LogLevel.Error, Message = "The email sender failed: {Reason}\n{StackTrace}")]
    private static partial void LogSenderFailed(ILogger logger, string reason, string? stackTrace);

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning, Message = "Email code not delivered ({Purpose}; the code was withdrawn)")]
    private static partial void LogCodeNotDelivered(ILogger logger, CodePurpose purpose);

    [LoggerMessage(EventId = 114, Level = LogLevel.Information,
        Message = "Email code withdrawn ({Purpose}): delivered, but another email of the same request wasn't")]
    private static partial void LogCodeWithdrawn(ILogger logger, CodePurpose purpose);

    [LoggerMessage(EventId = 115, Level = LogLevel.Error, Message = "Email code not withdrawn ({Purpose}): {Reason}")]
    private static partial void LogWithdrawFailed(ILogger logger, CodePurpose purpose, string reason);

    [LoggerMessage(EventId = 102, Level = LogLevel.Information, Message = "Email code refused ({Purpose}): {Outcome}")]
    private static partial void LogCodeRefused(ILogger logger, CodePurpose purpose, string outcome);
}
