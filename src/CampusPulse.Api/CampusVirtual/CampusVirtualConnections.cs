using CampusPulse.Api.Accounts;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Where a student's Campus Virtual connection stands: <see cref="Connected"/> (a token that works, as far as
/// the API knows), <see cref="NotConnected"/> (never connected, or the student disconnected or unlinked UPT), or
/// <see cref="Reconnect"/> (Campus Virtual refused the token, usually because it expired: the apps say "your access
/// expired, connect again").</summary>
public enum CampusVirtualConnectionStatus
{
    Connected,
    NotConnected,
    Reconnect,
}

/// <summary>A student's usable connection: the session to call Moodle with, and the stored row it came from.</summary>
public sealed record OpenConnection(MoodleSession Session, CampusVirtualConnection Row)
{
    /// <summary>The same connection used with nobody looking (the poller, the watches): no writes, no reads with a side effect
    /// (<see cref="MoodleSession.Background"/>). Its calls go last (<see cref="CampusVirtualTurns"/>), unless
    /// <paramref name="lane"/> says otherwise: a watch the student waits for.</summary>
    public OpenConnection InBackground(CampusVirtualLane lane = CampusVirtualLane.Background) =>
        this with { Session = Session with { Background = true, Lane = lane } };
}

/// <summary>
/// The students' stored Campus Virtual tokens (CampusPulse-ro/api#86): encrypted on the way in, decrypted only to call
/// Moodle, never returned or logged. A token Moodle refused, or that can't be decrypted any more (its key version left the
/// key file, or the row was copied from another account), is dropped and the row kept as the mark that it was refused
/// (<see cref="CampusVirtualConnection.RefusedAt"/>). Changes that race (another device connecting at the same moment) are
/// written only to the row they were read from, by its nonce.
/// </summary>
public sealed partial class CampusVirtualConnections(CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualKept kept, TimeProvider time,
    IOptions<CampusVirtualOptions> options, ILogger<CampusVirtualConnections> logger)
{
    private CampusVirtualKeyRing Keys => configuration.Keys ?? throw new InvalidOperationException("Campus Virtual isn't configured.");

    /// <summary>The student's connection when it can be used (else null, with why). Refreshes when it was last used (at
    /// most every few minutes), and moves a token encrypted with an older key to the current one.</summary>
    public async Task<(OpenConnection? Open, CampusVirtualConnectionStatus Status)> OpenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var (row, token, status) = await ReadAsync(userId, cancellationToken);
        if (row is null || token is null)
        {
            return (null, status);
        }

        var stored = row.Token!;
        if (stored.KeyVersion != Keys.CurrentVersion)
        {
            var again = Keys.Protect(userId, token);
            await db.CampusVirtualConnections.Where(c => c.UserId == userId && c.Nonce == stored.Nonce).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Ciphertext, again.Ciphertext).SetProperty(c => c.Nonce, again.Nonce)
                .SetProperty(c => c.KeyVersion, again.KeyVersion), cancellationToken);
            row.Reencrypted(again);
        }

        var now = time.GetUtcNow();
        if (row.Used(now))
        {
            await db.CampusVirtualConnections.Where(c => c.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, now),
                cancellationToken);
        }

        return (new OpenConnection(new MoodleSession(userId, token, row.MoodleUserId), row), CampusVirtualConnectionStatus.Connected);
    }

    /// <summary>The stored row and where it stands, without calling Campus Virtual: a token that can't be decrypted here is
    /// dropped (<see cref="CampusVirtualConnectionStatus.Reconnect"/>).</summary>
    public async Task<(CampusVirtualConnection? Row, CampusVirtualConnectionStatus Status)> FindAsync(Guid userId,
        CancellationToken cancellationToken)
    {
        var (row, _, status) = await ReadAsync(userId, cancellationToken);
        return (row, status);
    }

    private async Task<(CampusVirtualConnection? Row, string? Token, CampusVirtualConnectionStatus Status)> ReadAsync(Guid userId,
        CancellationToken cancellationToken)
    {
        var row = await db.CampusVirtualConnections.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (row is null)
        {
            return (null, null, CampusVirtualConnectionStatus.NotConnected);
        }

        if (row.Token is not { } stored)
        {
            return (row, null, CampusVirtualConnectionStatus.Reconnect);
        }

        if (Keys.Unprotect(userId, stored) is { } token)
        {
            return (row, token, CampusVirtualConnectionStatus.Connected);
        }

        LogUndecryptable(logger, stored.KeyVersion);
        await RefuseAsync(userId, stored.Nonce, CancellationToken.None);
        row.Refused(time.GetUtcNow());
        return (row, null, CampusVirtualConnectionStatus.Reconnect);
    }

    /// <summary>Drops the token whose nonce is <paramref name="nonce"/> (Moodle refused it, or it can't be decrypted) and
    /// marks the connection refused. A token stored since (a new connection from another device) stays.</summary>
    public Task RefuseAsync(Guid userId, byte[] nonce, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.CampusVirtualConnections.Where(c => c.UserId == userId && c.Nonce == nonce).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Ciphertext, (byte[]?)null).SetProperty(c => c.Nonce, (byte[]?)null).SetProperty(c => c.KeyVersion, (int?)null)
            .SetProperty(c => c.ExpiresAt, (DateTimeOffset?)null).SetProperty(c => c.RefusedAt, now), cancellationToken);
    }

    /// <summary>Forgets the student's connection, token or refusal mark alike (the student disconnected). True when there
    /// was one.</summary>
    public async Task<bool> DisconnectAsync(Guid userId, CancellationToken cancellationToken)
    {
        var had = await db.CampusVirtualConnections.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken) > 0;
        kept.ForgetAll(userId);
        return had;
    }

    /// <summary>
    /// Stores <paramref name="token"/> (already checked with Moodle) as the student's connection. The same token again
    /// (another device, or the launch run again: Moodle hands out one token per student until it expires) keeps its time
    /// of connection and expiry; a new one starts its own, expiring at the latest a token lifetime from now, and clears a
    /// refusal. Null when the account is gone.
    /// </summary>
    public async Task<CampusVirtualConnection?> StoreAsync(Guid userId, string token, MoodleAccount account, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var now = time.GetUtcNow();
            var expiresAt = now.AddDays(options.Value.TokenLifetimeDays);
            var encrypted = Keys.Protect(userId, token);
            var row = await db.CampusVirtualConnections.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (row is null)
            {
                row = new CampusVirtualConnection(userId, encrypted, account, expiresAt, now);
                db.CampusVirtualConnections.Add(row);
            }
            else if (row.Token is { } stored && Keys.Unprotect(userId, stored) == token)
            {
                row.Reconnected(encrypted, account, now);
            }
            else
            {
                row.NewToken(encrypted, account, expiresAt, now);
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                kept.ForgetAll(userId);
                return row;
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
            {
                db.ChangeTracker.Clear();
                return null; // the account was deleted meanwhile
            }
            catch (DbUpdateException e) when (attempt < 3 && (e is DbUpdateConcurrencyException || SignIn.IsUniqueViolation(e)))
            {
                // Another request connected (or disconnected) at the same moment: read it again.
                db.ChangeTracker.Clear();
            }
        }
    }

    [LoggerMessage(EventId = 870, Level = LogLevel.Warning,
        Message = "A Campus Virtual token can't be decrypted (key version {KeyVersion}): dropped, the student connects again")]
    private static partial void LogUndecryptable(ILogger logger, int keyVersion);
}
