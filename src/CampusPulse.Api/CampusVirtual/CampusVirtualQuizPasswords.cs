using System.Globalization;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The passwords of the quizzes students are taking in the app (<see cref="CampusVirtualQuizPassword"/>): Moodle asks for a
/// quiz's password on every call of an attempt, so it is kept, encrypted, from the start (or the student giving it again to
/// continue) until the attempt ends. Kept only after Moodle accepted it; never logged or returned. Expired rows go whenever
/// any password is looked up or stored.
/// </summary>
public sealed class CampusVirtualQuizPasswords(CampusPulseDbContext db, CampusVirtualConfiguration configuration, TimeProvider time)
{
    private const string Purpose = "campus-virtual quiz passwords v1";

    /// <summary>Kept this long past the attempt's end (and its grace period): Moodle's cron may take a while to close it.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromHours(1);

    /// <summary>Kept this long after it was last given, for an attempt nothing ends (no time limit, no close date); a student
    /// continuing after that gives it again.</summary>
    public static readonly TimeSpan Unbounded = TimeSpan.FromDays(14);

    private CampusVirtualKeyRing Keys => configuration.Keys ?? throw new InvalidOperationException("Campus Virtual isn't configured.");

    private static string Owner(Guid userId, long attemptId) =>
        string.Create(CultureInfo.InvariantCulture, $"{userId:D}\nquiz attempt {attemptId}");

    /// <summary>The password kept for the student's attempt, or null (none, or it can't be decrypted any more: then it
    /// goes).</summary>
    public async Task<string?> FindAsync(Guid userId, long attemptId, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        var row = await db.CampusVirtualQuizPasswords.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId && p.AttemptId == attemptId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var password = Keys.Open(Purpose, Owner(userId, attemptId), row.Password);
        if (password is null)
        {
            await DropAsync(userId, attemptId, cancellationToken);
        }

        return password;
    }

    /// <summary>Keeps (or replaces) the password Moodle just accepted for the student's attempt, until
    /// <paramref name="endsAt"/> and <paramref name="grace"/> (the attempt's end, when something ends it) plus
    /// <see cref="Margin"/>, else <see cref="Unbounded"/> from now. Nothing is kept when the connection went meanwhile.</summary>
    public async Task StoreAsync(Guid userId, long attemptId, string password, DateTimeOffset? endsAt, TimeSpan grace,
        CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        var now = time.GetUtcNow();
        var expires = endsAt is { } end && end + grace + Margin > now ? end + grace + Margin : now + Unbounded;
        var row = new CampusVirtualQuizPassword(userId, attemptId, Keys.Seal(Purpose, Owner(userId, attemptId), password), now, expires);
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO campus_virtual_quiz_passwords (user_id, attempt_id, ciphertext, nonce, key_version, created_at, expires_at)
                VALUES (@user, @attempt, @ciphertext, @nonce, @version, @created, @expires)
                ON CONFLICT (user_id, attempt_id) DO UPDATE SET ciphertext = excluded.ciphertext, nonce = excluded.nonce,
                    key_version = excluded.key_version, created_at = excluded.created_at, expires_at = excluded.expires_at
                """,
                [
                    new NpgsqlParameter("user", row.UserId), new NpgsqlParameter("attempt", row.AttemptId),
                    new NpgsqlParameter("ciphertext", row.Ciphertext), new NpgsqlParameter("nonce", row.Nonce),
                    new NpgsqlParameter("version", row.KeyVersion), new NpgsqlParameter("created", row.CreatedAt),
                    new NpgsqlParameter("expires", row.ExpiresAt),
                ],
                cancellationToken);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The student disconnected Campus Virtual meanwhile: nothing to keep it for.
        }
    }

    /// <summary>Forgets the password of the student's attempt (it ended, or Moodle no longer takes it).</summary>
    public Task DropAsync(Guid userId, long attemptId, CancellationToken cancellationToken) =>
        db.CampusVirtualQuizPasswords.Where(p => p.UserId == userId && p.AttemptId == attemptId).ExecuteDeleteAsync(cancellationToken);

    private Task PurgeAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.CampusVirtualQuizPasswords.Where(p => p.ExpiresAt < now).ExecuteDeleteAsync(cancellationToken);
    }
}
