using CampusPulse.Api.Accounts;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A student's usable connection: the session to call Moodle with, and the stored row it came from.</summary>
public sealed record OpenConnection(MoodleSession Session, CampusVirtualConnection Row);

/// <summary>
/// The students' stored Campus Virtual tokens (CampusPulse-ro/api#86): encrypted on the way in, decrypted only to call
/// Moodle, never returned or logged. A row that can't be decrypted (its key version left the key file, or it was copied
/// from another account) is forgotten, as is one Moodle refused; changes that race (another device connecting at the same
/// moment) are written only to the row they were read from, by its nonce.
/// </summary>
public sealed partial class CampusVirtualConnections(CampusPulseDbContext db, CampusVirtualConfiguration configuration, TimeProvider time,
    IOptions<CampusVirtualOptions> options, ILogger<CampusVirtualConnections> logger)
{
    private CampusVirtualKeyRing Keys => configuration.Keys ?? throw new InvalidOperationException("Campus Virtual isn't configured.");

    /// <summary>The student's connection, or null when nothing usable is stored. Refreshes when it was last used (at most
    /// every few minutes), and moves a row encrypted with an older key to the current one.</summary>
    public async Task<OpenConnection?> OpenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var row = await db.CampusVirtualConnections.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var token = Keys.Unprotect(userId, new ProtectedToken(row.Ciphertext, row.Nonce, row.KeyVersion));
        if (token is null)
        {
            LogUndecryptable(logger, row.KeyVersion);
            await ForgetAsync(userId, row.Nonce, CancellationToken.None);
            return null;
        }

        var nonce = row.Nonce;
        if (row.KeyVersion != Keys.CurrentVersion)
        {
            var again = Keys.Protect(userId, token);
            await db.CampusVirtualConnections.Where(c => c.UserId == userId && c.Nonce == nonce).ExecuteUpdateAsync(s => s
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

        return new OpenConnection(new MoodleSession(userId, token), row);
    }

    /// <summary>Forgets the row that had <paramref name="nonce"/> (Moodle refused its token, or it can't be decrypted).
    /// A row stored since (a new connection from another device) stays.</summary>
    public Task ForgetAsync(Guid userId, byte[] nonce, CancellationToken cancellationToken) =>
        db.CampusVirtualConnections.Where(c => c.UserId == userId && c.Nonce == nonce).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Forgets the student's connection, whatever it is. True when there was one.</summary>
    public async Task<bool> DisconnectAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.CampusVirtualConnections.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>The stored connection when it can be used (decrypts here), else null; an undecryptable one is
    /// forgotten.</summary>
    public async Task<CampusVirtualConnection?> FindAsync(Guid userId, CancellationToken cancellationToken)
    {
        var row = await db.CampusVirtualConnections.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (row is not null && Keys.Unprotect(userId, new ProtectedToken(row.Ciphertext, row.Nonce, row.KeyVersion)) is null)
        {
            LogUndecryptable(logger, row.KeyVersion);
            await ForgetAsync(userId, row.Nonce, CancellationToken.None);
            return null;
        }

        return row;
    }

    /// <summary>
    /// Stores <paramref name="token"/> (already checked with Moodle) as the student's connection. The same token again
    /// (another device, or the launch run again: Moodle hands out one token per student until it expires) keeps its time
    /// of connection and expiry; a new one starts its own, expiring at the latest a token lifetime from now. Null when the
    /// account is gone.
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
            else if (Keys.Unprotect(userId, new ProtectedToken(row.Ciphertext, row.Nonce, row.KeyVersion)) == token)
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
        Message = "A Campus Virtual token can't be decrypted (key version {KeyVersion}): forgotten, the student connects again")]
    private static partial void LogUndecryptable(ILogger logger, int keyVersion);
}
