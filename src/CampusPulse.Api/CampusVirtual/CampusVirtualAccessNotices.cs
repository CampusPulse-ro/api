using System.Globalization;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Tells the student that CampusPulse's access to Campus Virtual ended (CampusPulse-ro/api#181): from then on grades, messages and
/// reminders stop, which nobody notices who doesn't open the app. An inbox item and one push for each end, whichever kinds the student
/// keeps on (none on: the inbox only), <see cref="After"/> after Campus Virtual refused it, whoever noticed (the poller, a request,
/// a key that can't read it), and in the morning when that is at night (<see cref="TellAt"/>): a student who connects again by then
/// hears nothing, and from then on the apps say so on their own screens. Nothing is announced beforehand: until a token ends Moodle hands out the same one, so there is nothing to do yet; the
/// date is in the connection's status (<see cref="CampusVirtualStatus.ExpiresAt"/>).
/// </summary>
public sealed class CampusVirtualAccessNotices(CampusPulseDbContext db, Notifier notifier, TimeProvider time)
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(10);

    /// <summary>From here until <see cref="Morning"/>, Romanian time, nobody is woken: an access ends at the minute of the day it
    /// began, and nothing can be fetched meanwhile anyway.</summary>
    public static readonly TimeOnly Night = new(22, 0);

    public static readonly TimeOnly Morning = new(8, 0);

    /// <summary>An access that ended longer ago than this is not told any more (a server that was off, the first run of this).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    /// <summary>What the notice opens: the screen to connect Campus Virtual.</summary>
    public const string Target = "connect";

    private const string Title = "Campus Virtual access ended";
    private const string Body = "Connect again to get your grades, messages and reminders. Campus Virtual asks for this every 12 weeks.";

    /// <summary>When an end Campus Virtual told at <paramref name="refusedAt"/> is told to the student.</summary>
    public static DateTimeOffset TellAt(DateTimeOffset refusedAt)
    {
        var at = refusedAt + After;
        var local = RomanianTime.Local(at);
        var clock = TimeOnly.FromDateTime(local);
        return clock >= Morning && clock < Night ? at
            : RomanianTime.Instant(DateOnly.FromDateTime(local).AddDays(clock >= Night ? 1 : 0), Morning);
    }

    /// <summary>Tells every student whose access ended and who wasn't told; how many.</summary>
    public async Task<int> TellAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var (endedBy, stale) = (now - After, now - StaleAfter);
        var ended = (await db.CampusVirtualConnections.AsNoTracking().Where(c => c.RefusedAt != null && c.RefusedAt <= endedBy && c.RefusedAt > stale)
            .Select(c => new { c.UserId, At = c.RefusedAt!.Value }).ToListAsync(cancellationToken)).Where(c => TellAt(c.At) <= now).ToList();
        if (ended.Count == 0)
        {
            return 0;
        }

        var users = ended.Select(c => c.UserId).ToList();
        var told = (await db.Notifications.AsNoTracking().Where(n => users.Contains(n.UserId) && n.SourceKey.StartsWith("access:"))
            .Select(n => new { n.UserId, n.SourceKey }).ToListAsync(cancellationToken)).Select(n => (n.UserId, n.SourceKey)).ToHashSet();
        var count = 0;
        foreach (var c in ended)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"access:ended:{c.At.ToUnixTimeSeconds()}");
            if (!told.Contains((c.UserId, key)))
            {
                await notifier.AddAsync(c.UserId, [new NewNotification(NotificationKind.CampusVirtual, key, null, Title, Body, Target, Title, Body, AnyKind: true)],
                    cancellationToken);
                count++;
            }
        }

        return count;
    }
}
