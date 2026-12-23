using CampusPulse.Domain.Push;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Push;

/// <summary>
/// The notification pushes that didn't get through to the push service, tried again while they are worth it
/// (CampusPulse-ro/api#179): after half a minute, then twice as long each time, up to five minutes, for at most
/// <see cref="Longest"/>. One the service certainly didn't take is tried until then; one it may have taken (a timeout) at most
/// <see cref="MaxUncertain"/> times, and only when a second copy takes the place of the first on the phone
/// (<see cref="PushMessage.Repeatable"/>). Only to a phone that is still that student's, and only while its inbox item is unread: one
/// read in the app meanwhile (or gone) needs no push any more. In memory: a message's text is stored
/// nowhere, and a restart forgets them (the inbox has them all). Class reminders have their own
/// (<see cref="Reminders.ClassReminderSender"/>).
/// </summary>
public sealed partial class PushRetries(IServiceScopeFactory scopes, TimeProvider time, ILogger<PushRetries> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan First = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Longest = TimeSpan.FromHours(2);
    public const int MaxUncertain = 3;

    /// <summary>The most kept: past it new ones aren't (an outage of hours with many students).</summary>
    public const int MaxKept = 5000;

    private sealed record Waiting(Guid DeviceId, Guid UserId, Guid NotificationId, PushMessage Message, DateTimeOffset Until, DateTimeOffset Next, int Tries, int Uncertain);

    private readonly Lock _lock = new();
    private List<Waiting> _waiting = [];

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _waiting.Count;
            }
        }
    }

    /// <summary>Whether a message may be sent again after <paramref name="error"/>: it certainly wasn't taken, or it may have been and a
    /// second copy does no harm.</summary>
    public static bool MayRetry(PushMessage message, string? error) =>
        PushDelivery.CertainlyNotSent(error) || (message.Repeatable && PushDelivery.IsServiceFailure(error));

    /// <summary>Keeps those of <paramref name="sent"/> that may be tried again, each with its inbox item.</summary>
    public void Add(IEnumerable<(PushDevice Device, Guid NotificationId, PushMessage Message, PushTicket Ticket)> sent)
    {
        var now = time.GetUtcNow();
        Keep(sent.Where(s => !s.Ticket.Ok && MayRetry(s.Message, s.Ticket.Error)).Select(s => new Waiting(s.Device.Id, s.Device.UserId, s.NotificationId, s.Message,
            now + (s.Message.TimeToLive is { } worth && worth < Longest ? worth : Longest), now + First, 1,
            PushDelivery.CertainlyNotSent(s.Ticket.Error) ? 0 : 1)));
    }

    private void Keep(IEnumerable<Waiting> more)
    {
        lock (_lock)
        {
            _waiting.AddRange(more.Take(Math.Max(0, MaxKept - _waiting.Count)));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, e.GetType().Name, e);
            }
        }
    }

    /// <summary>Sends those whose turn it is; how many got through.</summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        List<Waiting> due;
        lock (_lock)
        {
            due = [.. _waiting.Where(w => w.Next <= now && w.Until > now)];
            _waiting = [.. _waiting.Where(w => w.Next > now && w.Until > now)];
        }

        var through = 0;
        foreach (var batch in due.Chunk(ExpoPushSender.SendBatchSize))
        {
            through += await SendAsync(batch, now, cancellationToken);
        }

        if (due.Count > 0)
        {
            LogTried(logger, due.Count, through, Count);
        }

        return through;
    }

    private async Task<int> SendAsync(Waiting[] batch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        var (ids, items) = (batch.Select(w => w.DeviceId).Distinct().ToList(), batch.Select(w => w.NotificationId).Distinct().ToList());
        var devices = await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);
        var unread = (await db.Notifications.AsNoTracking().Where(n => items.Contains(n.Id) && n.ReadAt == null).Select(n => n.Id).ToListAsync(cancellationToken))
            .ToHashSet();
        var toSend = batch.Where(w => unread.Contains(w.NotificationId) && devices.TryGetValue(w.DeviceId, out var d) && d.UserId == w.UserId
            && d.Token == w.Message.To).ToList();
        var tickets = await scope.ServiceProvider.GetRequiredService<PushDelivery>().SendEachAsync(
            [.. toSend.Select(w => (devices[w.DeviceId], w.Message with { TimeToLive = w.Until - now }))], cancellationToken);
        Keep(toSend.Zip(tickets).Where(p => !p.Second.Ok && MayRetry(p.First.Message, p.Second.Error))
            .Select(p => p.First with
            {
                Next = now + (First * Math.Pow(2, p.First.Tries) is var wait && wait < LongestWait ? wait : LongestWait),
                Tries = p.First.Tries + 1,
                Uncertain = p.First.Uncertain + (PushDelivery.CertainlyNotSent(p.Second.Error) ? 0 : 1),
            })
            .Where(w => w.Uncertain <= MaxUncertain));
        return tickets.Count(t => t.Ok);
    }

    [LoggerMessage(EventId = 45, Level = LogLevel.Information, Message = "Pushes tried again: {Tried}, {Accepted} accepted, {Waiting} still waiting")]
    private static partial void LogTried(ILogger logger, int tried, int accepted, int waiting);

    [LoggerMessage(EventId = 46, Level = LogLevel.Warning, Message = "Trying pushes again failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason, Exception exception);
}
