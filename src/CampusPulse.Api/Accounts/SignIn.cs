using CampusPulse.Api.Auth;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CampusPulse.Api.Accounts;

/// <summary>Body of every sign-in and of <c>POST /auth/refresh</c>: our access token (15 min) and refresh token (60 days,
/// replaced on every refresh), and the account (<c>GET /me</c>'s body). <see cref="IsNew"/>: this sign-in created it.</summary>
public sealed record TokenResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    bool IsNew,
    MeResponse User);

/// <summary>How an email sign-in came out: the account (and whether it was made now), or, when that account's email was
/// changed away from the address, the account (<see cref="UsesAnotherEmail"/>; no account is chosen).</summary>
public sealed record EmailSignIn(User? User, bool Created, User? UsesAnotherEmail);

/// <summary>How a UPT sign-in came out: the account (and whether it was made now), or, when the UPT account was unlinked
/// from an account and isn't linked now, that account (<see cref="PreviouslyLinkedTo"/>; no account is chosen).</summary>
public sealed record UptSignIn(User? User, bool Created, User? PreviouslyLinkedTo);

/// <summary>
/// Finding, linking and creating accounts when someone signs in, and the tokens a sign-in gets. Email addresses are
/// compared normalized (trimmed, lowercase); both an address confirmed with a code and a UPT account's address count as
/// verified, so an address joins the two.
/// </summary>
public static class SignIn
{
    public const string EmailMethod = "email";

    /// <summary>
    /// The account of a UPT (Entra) sign-in. Every UPT sign-in maps to a CampusPulse account (Sebastian, #65: "our app
    /// only works with our account alone or both, no UPT-alone account"). In order:
    /// <list type="number">
    /// <item>the account its <c>upt-microsoft</c> identity points at, or one the previous release made for it (no
    /// identity yet: one is added);</item>
    /// <item>when the student unlinked it from an account (<see cref="UnlinkedIdentity"/>): nothing is linked by itself
    /// ("if a user chose to cut it off then I see no point in trying to link it again until they decide"):
    /// <see cref="UptSignIn.PreviouslyLinkedTo"/> names that account, and the client offers to reconnect it or to make a
    /// new account;</item>
    /// <item>an account whose verified email is the UPT account's, or was until the student changed it (#75), without a
    /// UPT account of its own (linked automatically: both addresses are verified; only a UPT address counts,
    /// <see cref="UptClaims.VerifiedEmail"/>);</item>
    /// <item>else a new account, with the UPT address unless another account has it.</item>
    /// </list>
    /// <paramref name="createNew"/> (the student chose a new account after step 2's answer) skips steps 2 and 3; it means
    /// nothing otherwise, so a stray one can't split a student into a second account. Two first sign-ins at once make one
    /// account: the unique keys refuse the second, which then finds the first's.
    /// </summary>
    public static async Task<UptSignIn> UptAsync(CampusPulseDbContext db, UptClaims upt, DateTimeOffset now, bool createNew,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var identity = await db.UserIdentities
                    .SingleOrDefaultAsync(i => i.Provider == UserIdentity.UptMicrosoft && i.Subject == upt.Oid, cancellationToken);
                if (identity is not null)
                {
                    var linked = await db.Users.SingleAsync(u => u.Id == identity.UserId, cancellationToken);
                    if (identity.Refresh(upt.Email) | linked.Seen(upt.Name, now))
                    {
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    return new UptSignIn(linked, false, null);
                }

                var verified = upt.VerifiedEmail;
                var existing = await db.Users.FirstOrDefaultAsync(u => u.EntraObjectId == upt.Oid, cancellationToken);
                if (existing is null)
                {
                    var previous = await PreviousAccountAsync(db, upt.Oid, cancellationToken);
                    if (previous is not null && !createNew)
                    {
                        return new UptSignIn(null, false, previous);
                    }

                    if (previous is null && verified is { } email)
                    {
                        existing = await db.Users.FirstOrDefaultAsync(u => u.Email == email
                                && !db.UserIdentities.Any(i => i.UserId == u.Id && i.Provider == UserIdentity.UptMicrosoft), cancellationToken)
                            ?? await MovedFrom(db, email)
                                .Where(u => !db.UserIdentities.Any(i => i.UserId == u.Id && i.Provider == UserIdentity.UptMicrosoft))
                                .FirstOrDefaultAsync(cancellationToken);
                    }
                }

                var created = existing is null;
                var emailFree = verified is not null && !await db.Users.AnyAsync(u => u.Email == verified, cancellationToken);
                User user;
                if (existing is null)
                {
                    user = User.FromUpt(upt.Oid, emailFree ? verified : null, upt.Name, now);
                    db.Users.Add(user);
                }
                else
                {
                    user = existing;
                    user.LinkUpt(upt.Oid);
                    user.Seen(upt.Name, now);
                    if (emailFree)
                    {
                        user.VerifyEmail(verified!);
                    }
                }

                db.UserIdentities.Add(new UserIdentity(user.Id, UserIdentity.UptMicrosoft, upt.Oid, upt.Email, now));
                await db.SaveChangesAsync(cancellationToken);
                return new UptSignIn(user, created, null);
            }
            catch (DbUpdateException e) when (attempt < 3 && IsUniqueViolation(e))
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>The account a UPT account was last unlinked from (it still exists: the record goes with the account),
    /// or null. Only an account with a verified email can have unlinked UPT, so it has one.</summary>
    public static Task<User?> PreviousAccountAsync(CampusPulseDbContext db, string oid, CancellationToken cancellationToken) =>
        (from unlinked in db.UnlinkedIdentities
         join user in db.Users on unlinked.UserId equals user.Id
         where unlinked.Provider == UserIdentity.UptMicrosoft && unlinked.Subject == oid && user.Email != null
         orderby unlinked.UnlinkedAt descending
         select user).FirstOrDefaultAsync(cancellationToken);

    /// <summary>409 <c>account-uses-another-email</c>: <paramref name="account"/>'s email was changed away from the address.
    /// <c>emailHint</c> is its email now, masked (the code proved the caller holds the old address); <c>uptLinked</c>: it
    /// has a UPT account linked, so the client offers "or Continue with UPT" too (#77), else only the email.</summary>
    public static async Task<ProblemHttpResult> UsesAnotherEmailAsync(CampusPulseDbContext db, User account, CancellationToken cancellationToken)
    {
        var uptLinked = await HasUptAsync(db, account, cancellationToken);
        return Problems.Of(StatusCodes.Status409Conflict, "account-uses-another-email", "This account signs in with another email",
            uptLinked
                ? "The CampusPulse account of this address now signs in with another email, or with UPT."
                : "The CampusPulse account of this address now signs in with another email. Sign in with that one.",
            new Dictionary<string, object?> { ["emailHint"] = Emails.Mask(account.Email ?? ""), ["uptLinked"] = uptLinked });
    }

    /// <summary>True when <paramref name="user"/> has a UPT account linked: an identity, or the previous release's
    /// <c>entra_object_id</c> (a UPT sign-in reaches the account either way). The one definition of "UPT linked", as
    /// <c>uptLinked</c> in <c>Me</c> and in the 409 above.</summary>
    public static async Task<bool> HasUptAsync(CampusPulseDbContext db, User user, CancellationToken cancellationToken) =>
        user.EntraObjectId is not null
        || await db.UserIdentities.AnyAsync(i => i.UserId == user.Id && i.Provider == UserIdentity.UptMicrosoft, cancellationToken);

    /// <summary>True when changing <paramref name="user"/>'s email needs the code from its current address too: no UPT account is
    /// linked, or its link doesn't stand for the owner (<see cref="UserIdentity.StandsForOwner"/>). A link of the previous
    /// release (<c>entra_object_id</c> without an identity) is an old one.</summary>
    public static async Task<bool> ChangeNeedsCurrentCodeAsync(CampusPulseDbContext db, User user, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var link = await db.UserIdentities.AsNoTracking().FirstOrDefaultAsync(i => i.UserId == user.Id && i.Provider == UserIdentity.UptMicrosoft,
            cancellationToken);
        return link is null ? user.EntraObjectId is null : !link.StandsForOwner(user, now);
    }

    /// <summary>409 <c>upt-previously-linked</c>: the UPT account was unlinked from <paramref name="previous"/>, so it isn't
    /// linked by itself. <c>emailHint</c> is that account's email, masked; the client offers to reconnect it
    /// (<c>/auth/microsoft/reconnect/*</c>) or to make a new account (<c>createNew</c>).</summary>
    public static ProblemHttpResult PreviouslyLinked(User previous) => Problems.Of(StatusCodes.Status409Conflict, "upt-previously-linked",
        "This UPT account was unlinked from an account",
        "You unlinked this UPT account from your CampusPulse account. Reconnect it (a code goes to that account's email) or make a new account.",
        new Dictionary<string, object?> { ["emailHint"] = Emails.Mask(previous.Email ?? "") });

    /// <summary>
    /// The account of an email sign-in (the code was right), and whether it was created now. In order:
    /// <list type="number">
    /// <item>the account with that verified email;</item>
    /// <item>one without an email whose linked UPT account has it (a UPT address only): it becomes the account's
    /// email;</item>
    /// <item>an account whose email was changed away from it (<see cref="PreviousEmail"/>, #75): nothing is signed in
    /// or made, <see cref="EmailSignIn.UsesAnotherEmail"/> names it, as it signs in with its new email (or with UPT). So
    /// a code to an old address never makes a second, empty account, and every code goes to the address the student
    /// chose;</item>
    /// <item>an account with another email whose linked UPT account has it (made with a personal email, UPT linked
    /// later);</item>
    /// <item>else a new account.</item>
    /// </list>
    /// </summary>
    public static async Task<EmailSignIn> EmailAsync(CampusPulseDbContext db, string email, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var uptOwners = db.Users.Where(u => db.UserIdentities.Any(i => i.UserId == u.Id && i.Email == email)).OrderBy(u => u.CreatedAt);
                var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, cancellationToken);
                if (user is null && Emails.IsUpt(email))
                {
                    user = await uptOwners.Where(u => u.Email == null).FirstOrDefaultAsync(cancellationToken);
                }

                if (user is null && await MovedFrom(db, email).FirstOrDefaultAsync(cancellationToken) is { } moved)
                {
                    return new EmailSignIn(null, false, moved);
                }

                if (user is null && Emails.IsUpt(email))
                {
                    user = await uptOwners.FirstOrDefaultAsync(cancellationToken);
                }

                if (user is not null)
                {
                    user.VerifyEmail(email);
                    user.Seen(null, now);
                    await db.SaveChangesAsync(cancellationToken);
                    return new EmailSignIn(user, false, null);
                }

                user = User.FromEmail(email, now);
                db.Users.Add(user);
                await db.SaveChangesAsync(cancellationToken);
                return new EmailSignIn(user, true, null);
            }
            catch (DbUpdateException e) when (attempt < 3 && IsUniqueViolation(e))
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>The accounts whose email was changed away from <paramref name="email"/>, the latest first.</summary>
    private static IQueryable<User> MovedFrom(CampusPulseDbContext db, string email) =>
        from previous in db.PreviousEmails
        join user in db.Users on previous.UserId equals user.Id
        where previous.Email == email
        orderby previous.ChangedAt descending
        select user;

    /// <summary>A new session for <paramref name="user"/>: a refresh token family started by <paramref name="method"/>,
    /// and its first access token.</summary>
    public static async Task<TokenResponse> StartSessionAsync(CampusPulseDbContext db, CampusPulseTokens tokens, User user,
        string method, bool isNew, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (row, refreshToken) = RefreshToken.Start(user.Id, method, now);
        db.RefreshTokens.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        var (accessToken, accessExpiresAt) = tokens.Issue(user.Id, method, row.TokenHash);
        return new TokenResponse(accessToken, accessExpiresAt, refreshToken, row.ExpiresAt, isNew,
            await MeResponse.OfAsync(db, user, cancellationToken));
    }

    /// <summary>How a refresh came out.</summary>
    public enum RefreshResult
    {
        Refreshed,

        /// <summary>Unknown, expired or revoked.</summary>
        Invalid,

        /// <summary>Already replaced: it was copied, and its whole family is now revoked.</summary>
        Reused,

        /// <summary>The student ended its session (<see cref="RefreshToken.SignedOut"/>).</summary>
        SignedOut,
    }

    /// <summary>Replaces <paramref name="presented"/> with the next token of its family. A token that was already
    /// replaced revokes the family (whoever holds the newest one is signed out too), unless its replacement is unused and the
    /// client may not have it (<see cref="RefreshToken.MayRetry"/>): the answer got lost, whenever that was, or the client sent
    /// two refreshes at once. It then gets the replacement's tokens again. The account's row and then
    /// the token's are locked, in the order <c>DELETE /me</c> locks them (so the two can't deadlock), and two refreshes of
    /// one token run one after the other. A retry gets the replacement the first refresh made (it is derived from the
    /// presented token, <see cref="CampusPulseTokens.NextRefreshToken"/>), so a family never has two live tokens and every
    /// answer the client may keep holds the live one.</summary>
    public static async Task<(RefreshResult Result, TokenResponse? Response)> RefreshAsync(CampusPulseDbContext db, CampusPulseTokens tokens,
        EndedSessions ended, string presented, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hash = RefreshToken.HashOf(presented);
        var userId = await db.RefreshTokens.Where(t => t.TokenHash == hash).Select(t => (Guid?)t.UserId).SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
        {
            return (RefreshResult.Invalid, null);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = (await db.Users.FromSql($"SELECT * FROM users WHERE id = {userId} FOR UPDATE").ToListAsync(cancellationToken)).SingleOrDefault();
        var row = user is null
            ? null
            : (await db.RefreshTokens.FromSql($"SELECT * FROM refresh_tokens WHERE token_hash = {hash} FOR UPDATE")
                .ToListAsync(cancellationToken)).SingleOrDefault();
        if (user is null || row is null)
        {
            return (RefreshResult.Invalid, null);
        }

        var refreshToken = tokens.NextRefreshToken(presented);
        RefreshToken next;
        if (row.ReplacedByHash is not null)
        {
            // A retry gets the same replacement again, as long as it is the one derived from this token (a token rotated
            // before replacements were derived, or under another signing key, isn't), still unused, and not known received.
            var replacement = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == row.ReplacedByHash, cancellationToken);
            if (!row.MayRetry(replacement, now) || replacement!.TokenHash != RefreshToken.HashOf(refreshToken))
            {
                if (await SignedOutAsync(db, row, cancellationToken))
                {
                    return (RefreshResult.SignedOut, null);
                }

                await Sessions.EndAsync(db, ended, [row.FamilyId], now, signedOut: false, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return (RefreshResult.Reused, null);
            }

            next = replacement;
        }
        else if (!row.Usable(now))
        {
            return (await SignedOutAsync(db, row, cancellationToken) ? RefreshResult.SignedOut : RefreshResult.Invalid, null);
        }
        else
        {
            next = row.Rotate(refreshToken, now);
            db.RefreshTokens.Add(next);
        }

        user.Seen(null, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var (accessToken, accessExpiresAt) = tokens.Issue(user.Id, row.Method, next.TokenHash);
        return (RefreshResult.Refreshed, new TokenResponse(accessToken, accessExpiresAt, refreshToken, next.ExpiresAt, IsNew: false,
            await MeResponse.OfAsync(db, user, cancellationToken)));
    }

    /// <summary>Whether the student ended the session of <paramref name="token"/>, whichever of its tokens this is.</summary>
    private static Task<bool> SignedOutAsync(CampusPulseDbContext db, RefreshToken token, CancellationToken cancellationToken) =>
        db.RefreshTokens.AnyAsync(t => t.FamilyId == token.FamilyId && t.SignedOut, cancellationToken);

    /// <summary>Signs a session out: ends that of <paramref name="presented"/>, if it is one of ours.</summary>
    public static async Task SignOutAsync(CampusPulseDbContext db, EndedSessions ended, string presented, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var hash = RefreshToken.HashOf(presented);
        var session = await db.RefreshTokens.Where(t => t.TokenHash == hash).Select(t => new { t.UserId, t.FamilyId }).SingleOrDefaultAsync(cancellationToken);
        if (session is null)
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await Sessions.LockAccountAsync(db, session.UserId, cancellationToken);
        await Sessions.EndAsync(db, ended, [session.FamilyId], now, signedOut: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static bool IsUniqueViolation(DbUpdateException e) => UniqueViolation(e) is not null;

    /// <summary>The unique constraint or index <paramref name="e"/> broke, or null when it isn't a unique
    /// violation.</summary>
    internal static string? UniqueViolation(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } p ? p.ConstraintName ?? "" : null;
}
