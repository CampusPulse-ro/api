using System.Security.Claims;
using System.Text.Json;
using CampusPulse.Api.Push;
using CampusPulse.Api.Users;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Push;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>An inbox item. <see cref="Target"/>: what it opens (<c>conversation:7</c>, <c>grades:3</c> (a course),
/// <c>discussion:13</c>, <c>quiz:119</c> and <c>choice:104</c> (an activity's panel, by cmid), <c>connect</c> (the screen to connect
/// Campus Virtual), <c>group</c> (the one to pick the study group), or a Campus Virtual address).</summary>
public sealed record NotificationItem(Guid Id, NotificationKind Kind, long? CourseId, string Title, string Body, string? Target,
    DateTimeOffset CreatedAt, bool Read);

/// <summary>The inbox, newest first, 50 a page; <see cref="More"/>: older items follow (ask with <c>before</c> = the last
/// item's id).</summary>
public sealed record NotificationPage(IReadOnlyList<NotificationItem> Items, int Unread, bool More);

/// <summary>Marks read: these ids, or every item (<see cref="All"/>).</summary>
public sealed record ReadNotificationsRequest(IReadOnlyList<Guid>? Ids = null, bool All = false);

/// <summary>Which kinds reach the student's phones as push notifications; the inbox has every kind. <see cref="Reminders"/>:
/// the openings the student asked to be reminded of (watches); absent in a <c>PUT</c>, it stays as it was.</summary>
public sealed record NotificationSettingsBody(bool Messages, bool Grades, bool Announcements, bool CampusVirtual, bool? Reminders = null);

/// <summary>The badges: unread conversations on Campus Virtual (at the last poll) and unread inbox items.</summary>
public sealed record CampusVirtualUnread(int Messages, int Notifications, DateTimeOffset? PolledAt);

/// <summary>Something the poller found: the inbox item, and the push (whose text may say more than the item keeps: a
/// message's text travels in the push only, never stored). <see cref="InboxOnly"/>: never pushed, whatever the settings.
/// <see cref="TrueUntil"/>: when what it says stops being true ("opens in 10 min": at the opening): it is pushed at high priority
/// (Android holds a normal one back on a sleeping phone), never delivered later, and takes the place of the one before it about
/// the same thing. <see cref="AnyKind"/>: about every kind (the access to Campus Virtual), so pushed while the student keeps any
/// on. The texts in both languages (<see cref="NotificationTexts"/>): the inbox keeps the student's, each phone gets its own. <see cref="Replaces"/>: the start of the source keys of earlier items about the same event, whose place this one takes in the
/// inbox and on the phones ("due Thursday", then "overdue").</summary>
public sealed record NewNotification(NotificationKind Kind, string SourceKey, long? CourseId, Words Title, Words Body, string? Target,
    Words PushTitle, Words PushBody, bool InboxOnly = false, DateTimeOffset? TrueUntil = null, bool AnyKind = false, string? Replaces = null)
{
    /// <summary>What a push takes the place of, on the phone: the one shown for the same target (Apple takes 64 bytes at most).</summary>
    public string? PushReplaces => TrueUntil is not null || (Replaces is not null && Target is { Length: > 0 and <= 64 }) ? Target : Replaces;
}

/// <summary>
/// Stores what the poller found in the student's inbox, once per <see cref="NewNotification.SourceKey"/>, and pushes the
/// new ones to the student's phones (Expo, the devices of <c>/me/devices</c>) for the kinds they keep on; a push that doesn't get
/// through is tried again (<see cref="PushRetries"/>).
/// </summary>
public sealed partial class Notifier(CampusPulseDbContext db, PushDelivery push, PushRetries retries, TimeProvider time, ILogger<Notifier> logger)
{
    public async Task<IReadOnlyList<Notification>> AddAsync(Guid userId, IReadOnlyList<NewNotification> found, CancellationToken cancellationToken)
    {
        if (found.Count == 0)
        {
            return [];
        }

        var keys = found.Select(f => f.SourceKey).Distinct().ToList();
        var known = await db.Notifications.AsNoTracking().Where(n => n.UserId == userId && keys.Contains(n.SourceKey)).Select(n => n.SourceKey)
            .ToListAsync(cancellationToken);
        // Of several about the same event found at once, the first: they come newest first.
        var fresh = found.Where(f => !known.Contains(f.SourceKey)).DistinctBy(f => f.SourceKey).DistinctBy(f => f.Replaces ?? f.SourceKey).ToList();
        if (fresh.Count == 0)
        {
            return [];
        }

        var now = time.GetUtcNow();
        // The inbox in the language of the student's last app, each phone in its own.
        var language = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Language).FirstOrDefaultAsync(cancellationToken);

        // A millisecond apart: the inbox is ordered by the instant (in the id), and they come newest first.
        var rows = fresh.Select((f, i) => new Notification(userId, f.Kind, f.SourceKey, f.CourseId, f.Title.In(language), f.Body.In(language), f.Target, now.AddMilliseconds(-i))).ToList();
        db.Notifications.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var (item, row) in fresh.Zip(rows).Where(p => p.First.Replaces is not null))
        {
            await db.Notifications.Where(n => n.UserId == userId && n.Id != row.Id && n.SourceKey.StartsWith(item.Replaces!)).ExecuteDeleteAsync(cancellationToken);
        }

        var settings = await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken)
            ?? new NotificationSettings(userId);
        var devices = await db.PushDevices.AsNoTracking().Where(d => d.UserId == userId).ToListAsync(cancellationToken);
        var messages = fresh.Zip(rows).Where(p => !p.First.InboxOnly && (p.First.AnyKind ? settings.PushesAny : settings.Pushes(p.First.Kind)) && !(p.First.TrueUntil <= now))
            .SelectMany(p => devices.Select(d => (Device: d, Item: p.Second.Id, Message: new PushMessage(d.Token, p.First.PushTitle.In(d.Language ?? language), p.First.PushBody.In(d.Language ?? language))
            {
                Data = new Dictionary<string, string>
                {
                    ["kind"] = JsonNamingPolicy.CamelCase.ConvertName(p.First.Kind.ToString()), // as the API's JSON names it
                    ["notificationId"] = p.Second.Id.ToString("D"),
                    ["target"] = p.First.Target ?? "",
                },
                HighPriority = p.First.Kind == NotificationKind.Message || p.First.TrueUntil is not null,
                TimeToLive = p.First.TrueUntil - now is { } left && left < TimeSpan.FromDays(1) ? left : TimeSpan.FromDays(1),
                ChannelId = d.ChannelFor(ChannelOf(p.First.Kind)),
                // The latest message of a conversation takes the place of the one before it.
                Thread = p.First.Kind == NotificationKind.Message ? p.First.Target : null,
            }.ReplacingOn(d, p.First.PushReplaces))))
            .ToList();
        var tickets = messages.Count > 0 ? await push.SendEachAsync([.. messages.Select(m => (m.Device, m.Message))], cancellationToken) : [];
        retries.Add(messages.Zip(tickets).Select(p => (p.First.Device, p.First.Item, p.First.Message, p.Second)));
        LogPushed(logger, userId, rows.Count, tickets.Count(t => t.Ok), tickets.Count(t => !t.Ok));
        return rows;
    }

    /// <summary>The Android channel of each kind.</summary>
    public static string ChannelOf(NotificationKind kind) => kind switch
    {
        NotificationKind.Message => PushChannels.Messages,
        NotificationKind.Grade => PushChannels.Grades,
        NotificationKind.Announcement => PushChannels.Courses,
        NotificationKind.QuizOpens or NotificationKind.SignupOpens => PushChannels.ActivityReminders,
        _ => PushChannels.CampusVirtual,
    };

    [LoggerMessage(EventId = 870, Level = LogLevel.Information, Message = "Notifications for {UserId}: {Added} new, {Pushed} pushed, {Refused} refused")]
    private static partial void LogPushed(ILogger logger, Guid userId, int added, int pushed, int refused);
}

/// <summary>
/// The notifications inbox and its settings (CampusPulse-ro/api#86, UX spec 09): what the poller found on Campus Virtual
/// (new messages, grades, announcements, Campus Virtual's own notifications), kept 90 days; which kinds are pushed; the
/// badges. Opening the inbox counts as using the app (the poller looks more often then).
/// </summary>
public static class NotificationEndpoints
{
    public const int PageSize = 50;

    public static IEndpointRouteBuilder MapNotifications(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/me").RequireAuthorization().WithTags("Notifications");
        me.MapGet("/notifications", Inbox).WithName("GetNotifications").ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);
        me.MapPost("/notifications/read", Read).WithName("ReadNotifications").ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        me.MapGet("/notification-settings", GetSettings).WithName("GetNotificationSettings").ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);
        me.MapPut("/notification-settings", PutSettings).WithName("SetNotificationSettings").ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);
        me.MapGet("/campus-virtual/unread", Unread).WithName("GetCampusVirtualUnread").WithTags("CampusVirtual")
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        return app;
    }

    /// <summary>Records that the student uses the app now (the poller's "active"), at most once a minute; in the
    /// database's own time.</summary>
    public static Task TouchAsync(CampusPulseDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campus_virtual_poll_states (user_id, active_at, unread_messages, grades_soon) VALUES ({userId}, now(), 0, false)
            ON CONFLICT (user_id) DO UPDATE SET active_at = EXCLUDED.active_at
            WHERE campus_virtual_poll_states.active_at IS NULL OR campus_virtual_poll_states.active_at < EXCLUDED.active_at - interval '1 minute'
            """, cancellationToken);

    /// <summary>Sets the Messages badge from Campus Virtual's own count (after a conversation is read).</summary>
    public static Task SetUnreadMessagesAsync(CampusPulseDbContext db, Guid userId, int unread, CancellationToken cancellationToken) =>
        db.CampusVirtualPollStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(u => u.SetProperty(s => s.UnreadMessages, unread), cancellationToken);

    private static NotificationItem Item(Notification n) => new(n.Id, n.Kind, n.CourseId, n.Title, n.Body, n.Target, n.CreatedAt, n.ReadAt is not null);

    internal static async Task<Results<Ok<NotificationPage>, ProblemHttpResult>> Inbox(Guid? before, ClaimsPrincipal principal,
        CampusPulseDbContext db, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await TouchAsync(db, userId, cancellationToken);
        var query = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (before is { } cursor)
        {
            // Ids are UUIDv7 of the creation time: their order is the inbox's.
            query = query.Where(n => n.Id.CompareTo(cursor) < 0);
        }

        var page = await query.OrderByDescending(n => n.Id).Take(PageSize + 1).ToListAsync(cancellationToken);
        var unread = await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, cancellationToken);
        return TypedResults.Ok(new NotificationPage([.. page.Take(PageSize).Select(Item)], unread, page.Count > PageSize));
    }

    internal static async Task<Results<NoContent, ProblemHttpResult>> Read(ReadNotificationsRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        var ids = request.Ids ?? [];
        if (!request.All && ids.Count is 0 or > 500)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Nothing to mark",
                detail: "ids lists 1 to 500 notification ids, or all is true.");
        }

        var now = time.GetUtcNow();
        await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null && (request.All || ids.Contains(n.Id)))
            .ExecuteUpdateAsync(u => u.SetProperty(n => n.ReadAt, now), cancellationToken);
        return TypedResults.NoContent();
    }

    internal static async Task<Results<Ok<NotificationSettingsBody>, ProblemHttpResult>> GetSettings(ClaimsPrincipal principal,
        CampusPulseDbContext db, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        var s = await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken) ?? new NotificationSettings(userId);
        return TypedResults.Ok(Body(s));
    }

    private static NotificationSettingsBody Body(NotificationSettings s) => new(s.Messages, s.Grades, s.Announcements, s.CampusVirtual, s.Reminders);

    internal static async Task<Results<Ok<NotificationSettingsBody>, ProblemHttpResult>> PutSettings(NotificationSettingsBody request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        var s = await db.NotificationSettings.FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (s is null)
        {
            s = new NotificationSettings(userId);
            db.NotificationSettings.Add(s);
        }

        s.Set(request.Messages, request.Grades, request.Announcements, request.CampusVirtual, request.Reminders);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(Body(s));
    }

    /// <summary>The badges, from the last poll and the inbox: no call to Campus Virtual.</summary>
    internal static async Task<Results<Ok<CampusVirtualUnread>, ProblemHttpResult>> Unread(ClaimsPrincipal principal, CampusPulseDbContext db,
        CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await TouchAsync(db, userId, cancellationToken);
        var state = await db.CampusVirtualPollStates.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        var unread = await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, cancellationToken);
        return TypedResults.Ok(new CampusVirtualUnread(state?.UnreadMessages ?? 0, unread, state?.MessagesAt));
    }
}
