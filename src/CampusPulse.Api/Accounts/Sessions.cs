using System.Security.Claims;
using CampusPulse.Api.Auth;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CampusPulse.Api.Accounts;

/// <summary>
/// The refresh tokens of sessions that ended a moment ago, so that the access tokens handed out with them are refused at once
/// rather than work until they expire (15 minutes): those are checked without the database. In memory, for as long as such an
/// access token can live; one process serves an environment, and after a restart the refresh token is refused all the same.
/// </summary>
public sealed class EndedSessions(IMemoryCache cache)
{
    /// <summary>How long an access token can still be accepted after it was issued (its life and the clock skew).</summary>
    public static readonly TimeSpan Remembered = CampusPulseTokens.AccessTokenLifetime + TimeSpan.FromMinutes(2);

    public void Add(IEnumerable<string> refreshTokenHashes)
    {
        foreach (var hash in refreshTokenHashes)
        {
            cache.Set((nameof(EndedSessions), hash), true, Remembered);
        }
    }

    public bool Has(ClaimsPrincipal principal) =>
        CampusPulseTokens.RefreshTokenOf(principal) is { } hash && cache.TryGetValue((nameof(EndedSessions), hash), out _);
}

/// <summary>
/// An account's sessions: one per sign-in on a device, a family of refresh tokens (<see cref="RefreshToken.FamilyId"/>). Ending
/// one (<see cref="EndAsync"/>), whatever the reason, revokes its live token, refuses its access tokens
/// (<see cref="EndedSessions"/>) and forgets the push device it registered (CampusPulse-ro/api#167).
/// </summary>
public static class Sessions
{
    /// <summary>The session a request belongs to: that of the refresh token its access token came with. Null for a UPT Entra
    /// token.</summary>
    public static async Task<Guid?> OfAsync(CampusPulseDbContext db, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        CampusPulseTokens.RefreshTokenOf(principal) is { } hash
            ? await db.RefreshTokens.Where(t => t.TokenHash == hash).Select(t => (Guid?)t.FamilyId).FirstOrDefaultAsync(cancellationToken)
            : null;

    /// <summary>Locks the account's row for the transaction, as a refresh does: a session can't get a new token while it is being
    /// ended.</summary>
    public static Task LockAccountAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {userId} FOR UPDATE", cancellationToken);

    /// <summary>Ends the account's sessions but <paramref name="current"/> (null: all of them); how many there were. In a
    /// transaction that holds the account (<see cref="LockAccountAsync"/>). Push devices registered before they knew their
    /// session go too: any of them may be the lost phone's, and an app registers again when it starts.</summary>
    public static async Task<int> EndOthersAsync(CampusPulseDbContext db, EndedSessions ended, Guid userId, Guid? current, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var others = await db.RefreshTokens.Where(t => t.UserId == userId && t.FamilyId != current && t.RevokedAt == null && t.ExpiresAt > now)
            .Select(t => t.FamilyId).Distinct().ToListAsync(cancellationToken);
        await EndAsync(db, ended, others, now, signedOut: true, cancellationToken);
        await db.PushDevices.Where(d => d.UserId == userId && d.SessionId == null).ExecuteDeleteAsync(cancellationToken);
        return others.Count;
    }

    /// <param name="signedOut">The student ended them (<see cref="RefreshToken.SignedOut"/>): a refresh says so.</param>
    public static async Task EndAsync(CampusPulseDbContext db, EndedSessions ended, IReadOnlyCollection<Guid> sessions, DateTimeOffset now, bool signedOut,
        CancellationToken cancellationToken)
    {
        if (sessions.Count == 0)
        {
            return;
        }

        // Access tokens still alive came with the live token, or with one replaced since they were issued.
        var recent = now - EndedSessions.Remembered;
        var hashes = await db.RefreshTokens.Where(t => sessions.Contains(t.FamilyId) && (t.RevokedAt == null || t.RevokedAt > recent))
            .Select(t => t.TokenHash).ToListAsync(cancellationToken);
        await db.RefreshTokens.Where(t => sessions.Contains(t.FamilyId) && t.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.SignedOut, signedOut), cancellationToken);
        await db.PushDevices.Where(d => d.SessionId != null && sessions.Contains(d.SessionId.Value)).ExecuteDeleteAsync(cancellationToken);
        ended.Add(hashes);
    }

    /// <summary>Forgets the push devices of sessions that have no live token any more (expired unused: nothing ended them).</summary>
    public static Task<int> ForgetDevicesAsync(CampusPulseDbContext db, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.PushDevices.Where(d => d.SessionId != null
                && !db.RefreshTokens.Any(t => t.FamilyId == d.SessionId && t.RevokedAt == null && t.ExpiresAt > now))
            .ExecuteDeleteAsync(cancellationToken);
}
