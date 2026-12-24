using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using CampusPulse.Api.Push;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The poller's checks.</summary>
[Flags]
public enum PollChecks
{
    None = 0,
    Messages = 1,
    Popups = 2,
    Announcements = 4,
    Grades = 8,
    Counts = 16,
    Quizzes = 32,
    All = Messages | Popups | Announcements | Grades | Counts | Quizzes,
}

/// <summary>How often the poller looks (UX spec 09 §9.5), while the student uses the app (any CampusPulse request in the last
/// <see cref="ActiveMinutes"/>) and otherwise. The <c>CampusVirtual:Poller</c> section.</summary>
public sealed class CampusVirtualPollerOptions
{
    public const string Section = "CampusVirtual:Poller";

    public bool Enabled { get; set; } = true;

    public int TickSeconds { get; set; } = 15;

    public int ActiveMinutes { get; set; } = 15;

    public int MessagesActiveSeconds { get; set; } = 60;

    public int MessagesIdleMinutes { get; set; } = 10;

    public int PopupsActiveMinutes { get; set; } = 2;

    public int PopupsIdleMinutes { get; set; } = 15;

    public int AnnouncementsActiveMinutes { get; set; } = 15;

    public int AnnouncementsIdleMinutes { get; set; } = 60;

    public int GradesActiveMinutes { get; set; } = 60;

    public int GradesIdleMinutes { get; set; } = 180;

    public int CountsHours { get; set; } = 6;

    /// <summary>How often the student's upcoming quizzes are looked for (api#101: followed for an inbox-only "opens soon").</summary>
    public int QuizzesHours { get; set; } = 6;

    /// <summary>At most this many students a tick; the rest wait for the next (the latest first: <see cref="Lateness"/>).</summary>
    public int MaxStudentsPerTick { get; set; } = 30;

    /// <summary>How many students are polled at once, and as many whose watches are read.</summary>
    public int StudentsAtOnce { get; set; } = 4;

    /// <summary>How often the watches (api#99) are looked at, on a timer of their own.</summary>
    public int WatchTickSeconds { get; set; } = 10;

    /// <summary>At most this many watches are read in a round; when more are due, the next round follows at once.</summary>
    public int MaxWatchesPerTick { get; set; } = 20;

    /// <summary>How late a student's poll is for how often it should be (1: just due; the messages check, the most frequent),
    /// so that one who uses the app isn't behind everyone who doesn't. A student never polled goes first.</summary>
    public double Lateness(CampusVirtualPollState? state, DateTimeOffset now) => state?.MessagesAt is { } last
        ? (now - last) / (IsActive(state, now) ? TimeSpan.FromSeconds(MessagesActiveSeconds) : TimeSpan.FromMinutes(MessagesIdleMinutes))
        : double.MaxValue;

    private bool IsActive(CampusVirtualPollState? state, DateTimeOffset now) =>
        state?.ActiveAt is { } at && now - at <= TimeSpan.FromMinutes(ActiveMinutes);

    /// <summary>The checks due for a student now.</summary>
    public PollChecks Due(CampusVirtualPollState? state, DateTimeOffset now)
    {
        var active = IsActive(state, now);
        bool Old(DateTimeOffset? last, TimeSpan every) => last is null || now - last >= every;
        var checks = PollChecks.None;
        if (Old(state?.MessagesAt, active ? TimeSpan.FromSeconds(MessagesActiveSeconds) : TimeSpan.FromMinutes(MessagesIdleMinutes)))
        {
            checks |= PollChecks.Messages;
        }

        if (Old(state?.PopupsAt, TimeSpan.FromMinutes(active ? PopupsActiveMinutes : PopupsIdleMinutes)))
        {
            checks |= PollChecks.Popups;
        }

        if (Old(state?.AnnouncementsAt, TimeSpan.FromMinutes(active ? AnnouncementsActiveMinutes : AnnouncementsIdleMinutes)))
        {
            checks |= PollChecks.Announcements;
        }

        if (state?.GradesSoon == true || Old(state?.GradesAt, TimeSpan.FromMinutes(active ? GradesActiveMinutes : GradesIdleMinutes)))
        {
            checks |= PollChecks.Grades;
        }

        if (Old(state?.CountsAt, TimeSpan.FromHours(CountsHours)))
        {
            checks |= PollChecks.Counts;
        }

        if (Old(state?.QuizzesAt, TimeSpan.FromHours(QuizzesHours)))
        {
            checks |= PollChecks.Quizzes;
        }

        return checks;
    }
}

/// <summary>
/// One poll of one student's Campus Virtual (CampusPulse-ro/api#86, UX spec 09 §9.5), turning what is new into inbox items
/// and pushes (<see cref="Notifier"/>): messages from others since the last poll (not in muted conversations), new
/// announcements, Campus Virtual's own new notifications (not those about a discussion already announced; a grade one
/// brings the grades check forward), changed grades, and the per-course counts (assignments handed in, quizzes attempted).
/// Everything goes through the global cap on calls to Campus Virtual. It never reads a discussion's posts (that would mark
/// them read) and changes nothing on Campus Virtual. Only what is newer than the student's connection notifies: the first
/// polls take the rest as seen. <b>What a check found is told together with being taken as seen</b>, however the poll ends (a later
/// check fails, the API stops): what is seen and not told would never be (CampusPulse-ro/api#177).
/// </summary>
public sealed partial class CampusVirtualPolling(CampusPulseDbContext db, CampusVirtualConnections connections, MoodleClient moodle,
    CampusVirtualCourseLists lists, CampusVirtualCourses courses, CampusVirtualForums forums, CampusVirtualWatches watches, Notifier notifier, CampusVirtualRelease release,
    CampusVirtualDeadlinesLeftOut leftOut, TimeProvider time, ILogger<CampusVirtualPolling> logger)
{
    public const int Conversations = 20;

    public async Task<PollChecks> PollAsync(Guid userId, PollChecks checks, CancellationToken cancellationToken)
    {
        var (connection, _) = await connections.OpenAsync(userId, cancellationToken);
        if (connection is null)
        {
            return PollChecks.None;
        }

        var open = connection.InBackground(); // nobody is looking: nothing that records a view, no writes (api#112)

        // The student's own requests may make the row at the same moment (NotificationEndpoints.TouchAsync): made here the
        // same way, never inserted through the change tracker.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campus_virtual_poll_states (user_id, unread_messages, grades_soon) VALUES ({userId}, 0, false)
            ON CONFLICT (user_id) DO NOTHING
            """, cancellationToken);
        var state = await db.CampusVirtualPollStates.SingleAsync(s => s.UserId == userId, cancellationToken);

        var done = PollChecks.None;
        var found = new List<NewNotification>();
        var graded = new List<CampusVirtualPopup>();
        var gradeItems = new Dictionary<long, (long CourseId, long ItemId)>();
        try
        {
            if (checks.HasFlag(PollChecks.Announcements))
            {
                state.AnnouncementsAt = time.GetUtcNow();
                found.AddRange(await AnnouncementsAsync(open, state, cancellationToken));
                done |= PollChecks.Announcements;
            }

            if (checks.HasFlag(PollChecks.Messages))
            {
                state.MessagesAt = time.GetUtcNow();
                found.AddRange(await MessagesAsync(open, state, cancellationToken));
                done |= PollChecks.Messages;
            }

            if (checks.HasFlag(PollChecks.Popups))
            {
                state.PopupsAt = time.GetUtcNow();
                found.AddRange(await PopupsAsync(open, state, found, graded, cancellationToken));
                done |= PollChecks.Popups;
            }

            if (checks.HasFlag(PollChecks.Grades) || state.GradesSoon)
            {
                await BeganAsync(state, s => s.GradesAt, cancellationToken);
                state.GradesSoon = false;
                await GradesAsync(open, state, gradeItems, cancellationToken); // tells each course's as it goes
                done |= PollChecks.Grades;
            }

            if (checks.HasFlag(PollChecks.Counts))
            {
                await BeganAsync(state, s => s.CountsAt, cancellationToken);
                await CountsAsync(open, found, cancellationToken);
                done |= PollChecks.Counts;
            }

            if (checks.HasFlag(PollChecks.Quizzes))
            {
                state.QuizzesAt = time.GetUtcNow();
                await UpcomingQuizzesAsync(open, cancellationToken);
                done |= PollChecks.Quizzes;
            }

            if (done != PollChecks.None && release.TakeTurn())
            {
                release.Seen(await moodle.ReadAsync(open.Session, MoodleFunctions.SiteInfo, null, cancellationToken)); // once a day, whoever's poll it is
            }
        }
        catch (MoodleTokenRefusedException)
        {
            await connections.RefuseAsync(userId, open.Row.Nonce!, CancellationToken.None);
        }
        catch (Exception e) when (e is MoodleUnavailableException or MoodleErrorException or MoodleWriteRefusedException)
        {
            LogFailed(logger, userId, e.GetType().Name);
        }
        finally
        {
            found.AddRange(await FeedbackAsync(userId, graded, gradeItems, CancellationToken.None));

            // The inbox items and what the checks took as seen, saved together (the notifier saves this same context).
            await notifier.AddAsync(userId, found, CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return done;
    }

    /// <summary>Writes that a check begins, before it reads. A request of the student's asks for the check again by clearing that time (a hand-in, a new
    /// course): the save at the poll's end leaves it cleared, since what the poll read may be of before (api#264).</summary>
    private async Task BeganAsync(CampusVirtualPollState state, Expression<Func<CampusVirtualPollState, DateTimeOffset?>> check, CancellationToken cancellationToken)
    {
        DateTimeOffset? now = time.GetUtcNow();
        await db.CampusVirtualPollStates.Where(s => s.UserId == state.UserId).ExecuteUpdateAsync(u => u.SetProperty(check, now), cancellationToken);
        var written = db.Entry(state).Property(check);
        (written.OriginalValue, written.CurrentValue, written.IsModified) = (now, now, false);
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>Unread conversations whose last message, from someone else, came after the last poll (and after the student
    /// connected); the unread count for the badge. A message's text goes in the push only. The counts are asked first, and the
    /// conversations only when something is unread: Moodle counts both with the same conditions (4.5 and 5.2), so with nothing
    /// unread no conversation in the list would be told (api#228).</summary>
    private async Task<IReadOnlyList<NewNotification>> MessagesAsync(OpenConnection open, CampusVirtualPollState state, CancellationToken cancellationToken)
    {
        var me = open.Row.MoodleUserId;
        var seen = state.MessagesSeenUntil ?? open.Row.ConnectedAt;
        state.MessagesSeenUntil = seen;

        // The badge: Campus Virtual's own count of unread conversations (the first page below may not hold them all).
        state.UnreadMessages = Chats.UnreadCounts(await moodle.ReadAsync(open.Session, MoodleFunctions.UnreadConversationCounts,
            new MoodleParams().Add("userid", me), cancellationToken)).Total;
        if (state.UnreadMessages == 0)
        {
            return [];
        }

        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.Conversations, new MoodleParams().Add("userid", me).Add("limitfrom", 0)
            .Add("limitnum", Conversations).Add("mergeself", true), cancellationToken);
        var newest = seen;
        var unread = 0;
        var found = new List<NewNotification>();
        foreach (var c in MoodleJson.Array(body, "conversations"))
        {
            var count = MoodleJson.Number(c, "unreadcount") ?? 0;
            unread += count > 0 ? 1 : 0;

            // A conversation without messages (a group no one wrote in yet) has no last one: default, not an Object.
            var last = MoodleJson.Array(c, "messages").OrderByDescending(m => MoodleJson.Number(m, "timecreated") ?? 0).FirstOrDefault();
            if (count == 0 || MoodleJson.Bool(c, "ismuted") == true || last.ValueKind != JsonValueKind.Object
                || MoodleJson.Number(last, "useridfrom") is not { } from || from == me || MoodleJson.Time(last, "timecreated") is not { } at || at <= seen)
            {
                continue;
            }

            newest = Max(newest, at);
            var id = MoodleJson.Number(c, "id") ?? 0;
            var sender = MoodleJson.Array(c, "members").Where(m => MoodleJson.Number(m, "id") == from)
                .Select(m => MoodleText.Formatted(MoodleJson.String(m, "fullname") ?? "")).FirstOrDefault() ?? "";
            var group = Chats.KindOf(MoodleJson.Number(c, "type")) == ChatConversationKind.Group ? MoodleText.Formatted(MoodleJson.String(c, "name") ?? "") : "";
            var title = group.Length > 0 ? $"{sender} · {group}".Trim(' ', '·') : sender;
            var text = Chats.Text(MoodleJson.String(last, "text") ?? "");
            found.Add(new NewNotification(NotificationKind.Message, $"message:{id}:{MoodleJson.Number(last, "id")}", null, title, group,
                $"conversation:{id}", title, text.Length <= 180 ? text : string.Concat(text.AsSpan(0, 179), "…")));
        }

        // A message that came between the two answers is told now: the badge has it too.
        state.UnreadMessages = Math.Max(state.UnreadMessages, unread);
        state.MessagesSeenUntil = newest;
        return found;
    }

    /// <summary>Announcements posted since the last poll (the feed reads discussions, never their posts).</summary>
    private async Task<IReadOnlyList<NewNotification>> AnnouncementsAsync(OpenConnection open, CampusVirtualPollState state, CancellationToken cancellationToken)
    {
        var feed = await forums.AnnouncementsAsync(open, null, fresh: true, cancellationToken);
        var seen = state.AnnouncementsSeenUntil ?? open.Row.ConnectedAt;
        var found = feed.Items.Where(a => a.PostedAt > seen).Select(Announcement).ToList();
        state.AnnouncementsSeenUntil = feed.Items.Select(a => a.PostedAt).OfType<DateTimeOffset>().Append(seen).Max();
        return found;
    }

    /// <summary>Campus Virtual's own notifications newer than the last seen (the first poll takes them all as seen). A
    /// grading one (an assignment's feedback, a quiz graded) brings the grades check forward instead, which tells the grade
    /// itself; a receipt for the student's own hand-in and a forum one about a discussion already announced are left
    /// out.</summary>
    private async Task<IReadOnlyList<NewNotification>> PopupsAsync(OpenConnection open, CampusVirtualPollState state, IReadOnlyList<NewNotification> already,
        List<CampusVirtualPopup> graded, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.PopupNotifications, new MoodleParams().Add("useridto", open.Row.MoodleUserId)
            .Add("newestfirst", true).Add("limit", 20).Add("offset", 0), cancellationToken);
        var items = MoodleJson.Array(body, "notifications").Where(n => MoodleJson.Number(n, "id") is not null).ToList();
        var newest = items.Select(n => MoodleJson.Number(n, "id")!.Value).DefaultIfEmpty(state.PopupsSeenUntil ?? 0).Max();
        if (state.PopupsSeenUntil is not { } seen)
        {
            state.PopupsSeenUntil = newest;
            return [];
        }

        var found = new List<NewNotification>();
        foreach (var popup in items.Where(n => MoodleJson.Number(n, "id") > seen && MoodleJson.Bool(n, "read") != true).Select(CampusVirtualPopup.Of))
        {
            if (popup.Kind == PopupKind.Grading)
            {
                state.GradesSoon = true;
                graded.Add(popup);
                continue;
            }

            if (popup.Kind == PopupKind.OwnReceipt)
            {
                continue;
            }

            var course = popup.Kind is PopupKind.Other or PopupKind.DueInAWeek ? null : await CourseAsync(open, popup, cancellationToken);
            if (popup is { Kind: PopupKind.ForumPost, DiscussionId: { } discussion } && CampusVirtualNotices.IsFirstPost(popup, course) != false)
            {
                var key = $"announcement:{discussion}";
                if (already.Concat(found).Any(f => f.SourceKey == key)
                    || await db.Notifications.AnyAsync(x => x.UserId == open.Session.UserId && x.SourceKey == key, cancellationToken))
                {
                    continue;
                }

                if (course is not null && await AnnouncementAsync(open, course.Id, discussion, cancellationToken) is { } announcement)
                {
                    found.Add(announcement); // read before the announcements check came to it: told as that would, once
                    continue;
                }
            }

            if (popup is { Kind: PopupKind.QuizOpens, Cmid: { } quiz, At: { } opens } && await db.Notifications.AnyAsync(x => x.UserId == open.Session.UserId
                    && (x.SourceKey == CampusVirtualWatches.NoticeKey(quiz, "soon", opens) || x.SourceKey == CampusVirtualWatches.NoticeKey(quiz, "open", opens)), cancellationToken))
            {
                continue; // ours is there already
            }

            if (CampusVirtualNotices.Of(popup, course, time.GetUtcNow()) is { } notice)
            {
                found.Add(notice);
            }
        }

        state.PopupsSeenUntil = Math.Max(seen, newest);
        return found;
    }

    /// <summary>The course a notification is about: from its own data, a watch, or Campus Virtual (one read); null when none says.</summary>
    private async Task<NoticeCourse?> CourseAsync(OpenConnection open, CampusVirtualPopup popup, CancellationToken cancellationToken)
    {
        var id = popup.CourseId;
        if (id is null && popup.Cmid is { } cmid)
        {
            id = await db.CampusVirtualWatches.AsNoTracking().Where(w => w.UserId == open.Session.UserId && w.Cmid == cmid).Select(w => (long?)w.CourseId)
                .FirstOrDefaultAsync(cancellationToken);
            try
            {
                id ??= MoodleJson.Object(await moodle.ReadAsync(open.Session, MoodleFunctions.CourseModule, new MoodleParams().Add("cmid", cmid),
                    cancellationToken), "cm") is { } cm ? MoodleJson.Number(cm, "course") : null;
            }
            catch (MoodleErrorException)
            {
                // Gone or hidden since: told without its course.
            }
        }

        return id is { } courseId ? await CourseAsync(open.Session.UserId, courseId, cancellationToken) : null;
    }

    private async Task<NoticeCourse> CourseAsync(Guid userId, long courseId, CancellationToken cancellationToken) =>
        await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == userId && c.CourseId == courseId)
            .Select(c => new NoticeCourse(courseId, c.FullName, c.ShortName)).FirstOrDefaultAsync(cancellationToken) ?? new NoticeCourse(courseId, "", "");

    /// <summary>The discussion as an announcement, when its course's news forum has it.</summary>
    private async Task<NewNotification?> AnnouncementAsync(OpenConnection open, long courseId, long discussionId, CancellationToken cancellationToken)
    {
        try
        {
            var feed = await forums.AnnouncementsAsync(open, courseId, fresh: true, cancellationToken);
            return feed.Items.FirstOrDefault(a => a.DiscussionId == discussionId) is { } found ? Announcement(found) : null;
        }
        catch (Exception e) when (e is MoodleErrorException or CampusVirtualNotFoundException)
        {
            return null;
        }
    }

    private static NewNotification Announcement(CampusVirtualAnnouncement a) => new(NotificationKind.Announcement, $"announcement:{a.DiscussionId}", a.CourseId,
        a.CourseName, a.Subject, $"discussion:{a.DiscussionId}", $"{a.CourseName}: {a.Subject}", a.AuthorName.Length > 0 ? $"{a.AuthorName}: {a.Excerpt}" : a.Excerpt);

    /// <summary>What Campus Virtual said was graded and no grade was told for: comments only, a grade that isn't shown, or the grades
    /// couldn't be read. <paramref name="gradeItems"/>: the grade items the check read, by activity.</summary>
    private async Task<IReadOnlyList<NewNotification>> FeedbackAsync(Guid userId, IReadOnlyList<CampusVirtualPopup> graded,
        IReadOnlyDictionary<long, (long CourseId, long ItemId)> gradeItems, CancellationToken cancellationToken)
    {
        var found = new List<NewNotification>();
        foreach (var popup in graded.Where(p => p.Name.Length > 0 && p.Cmid is not null))
        {
            (long CourseId, long ItemId)? item = gradeItems.TryGetValue(popup.Cmid!.Value, out var known) ? known : null;
            if (item is { } i)
            {
                // Told by this check, or by one between the grading and its notification (Moodle sends those from a queue).
                var (prefix, since) = (string.Create(CultureInfo.InvariantCulture, $"grade:{i.CourseId}:{i.ItemId}:"), (popup.CreatedAt ?? time.GetUtcNow()).AddDays(-1));
                if (await db.Notifications.AnyAsync(n => n.UserId == userId && n.SourceKey.StartsWith(prefix) && n.CreatedAt >= since, cancellationToken))
                {
                    continue;
                }
            }

            var course = (popup.CourseId ?? item?.CourseId) is { } courseId ? await CourseAsync(userId, courseId, cancellationToken) : null;
            found.Add(CampusVirtualNotices.Feedback(popup, course));
        }

        return found;
    }

    /// <summary>The student's current courses (those that haven't ended) that CampusPulse keeps a row for. The courses list
    /// makes the rows; the poller never does, so it can't race the student's own requests to make one.</summary>
    private async Task<IReadOnlyList<(long Id, string Name)>> CurrentCoursesAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        var kept = (await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == open.Session.UserId).Select(c => c.CourseId)
            .ToListAsync(cancellationToken)).ToHashSet();
        var now = time.GetUtcNow();
        return [.. (await lists.CoursesAsync(open, fresh: false, cancellationToken)).Where(c => kept.Contains(c.Id) && (c.EndsAt is not { } end || end > now))
            .Select(c => (c.Id, c.FullName))];
    }

    /// <summary>The quizzes of the student's current courses that open within a week, followed for an inbox-only "opens
    /// soon" (api#101; one call for every course); nothing while the student keeps reminders off.</summary>
    private async Task UpcomingQuizzesAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        if ((await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken))?.Reminders == false)
        {
            return;
        }

        var current = (await CurrentCoursesAsync(open, cancellationToken)).ToDictionary(c => c.Id, c => c.Name);
        if (current.Count == 0)
        {
            return;
        }

        JsonElement body;
        try
        {
            body = await moodle.ReadAsync(open.Session, MoodleFunctions.QuizzesByCourses, new MoodleParams().AddList("courseids", current.Keys),
                cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            LogFailed(logger, userId, "quizzes: " + e.ErrorCode); // nothing to follow this time; the other checks stand
            return;
        }

        await watches.FollowAsync(userId, MoodleJson.Array(body, "quizzes")
            .Where(q => MoodleJson.Number(q, "coursemodule") is not null && MoodleJson.Number(q, "course") is { } c && current.ContainsKey(c)
                && MoodleJson.Time(q, "timeopen") is not null)
            .Select(q => (MoodleJson.Number(q, "coursemodule")!.Value, MoodleJson.Number(q, "course")!.Value, current[MoodleJson.Number(q, "course")!.Value],
                MoodleText.Formatted(MoodleJson.String(q, "name") ?? ""), MoodleJson.Time(q, "timeopen")!.Value, MoodleJson.Time(q, "timeclose"))),
            cancellationToken);
    }

    /// <summary>Tells the grades that appeared or changed since the last read CampusPulse kept (none the first time: that read is the
    /// baseline), course by course: reading a course's grades keeps them as seen. A course whose grades Moodle answers with an
    /// error is left for the next time, the others are read; an unreachable Campus Virtual ends the check. The quiz counts on the
    /// way.</summary>
    private async Task GradesAsync(OpenConnection open, CampusVirtualPollState state, Dictionary<long, (long CourseId, long ItemId)> gradeItems,
        CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        foreach (var (courseId, name) in await CurrentCoursesAsync(open, cancellationToken))
        {
            var before = await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == userId && c.CourseId == courseId).Select(c => c.Grades)
                .FirstOrDefaultAsync(cancellationToken);
            var previous = before is null ? null : JsonSerializer.Deserialize<CampusVirtualGradesSnapshot>(before, CampusVirtualCourses.SnapshotJson)?.Seen;
            CampusVirtualGrades grades;
            try
            {
                grades = await courses.GradesAsync(open, courseId, cancellationToken);
            }
            catch (CampusVirtualNoAccessException)
            {
                continue;
            }
            catch (MoodleErrorException e)
            {
                LogFailed(logger, userId, "grades: " + e.ErrorCode);
                continue;
            }

            var found = new List<NewNotification>();
            var items = grades.Categories.SelectMany(c => c.Items).ToList();
            var quizzes = items.Where(i => i.Module == "quiz").ToList();
            foreach (var item in items)
            {
                if (item.Cmid is { } cmid)
                {
                    gradeItems.TryAdd(cmid, (courseId, item.Id));
                }
            }

            var row = await db.CampusVirtualCourses.FirstOrDefaultAsync(c => c.UserId == userId && c.CourseId == courseId, cancellationToken);
            row?.QuizzesCounted(quizzes.Count, quizzes.Count(q => q.SubmittedAt is not null || q.Value.Grade is not null));
            if (previous is null)
            {
                continue;
            }

            foreach (var item in items.Where(i => i.Value.Grade is { } g && (!previous.TryGetValue(i.Id, out var was) || was.Grade != g)))
            {
                // A scale's numbers are only its items' positions: "Admis", not "2 / 2".
                var line = NotificationTexts.Grade(item.Name, item.Value.Grade, item.Value.Max, item.Value.Text);
                // Which change it is, so that two checks don't tell it twice and a grade corrected back is told again (api#251): when it was given,
                // else what was there before. The same grade hidden and shown again is no news.
                var change = item.GradedAt is { } at ? at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                    : FormattableString.Invariant($"after {(previous.TryGetValue(item.Id, out var old) ? old.Grade : null):0.####}");
                found.Add(new NewNotification(NotificationKind.Grade, FormattableString.Invariant($"grade:{courseId}:{item.Id}:{item.Value.Grade:0.####}:{change}"),
                    courseId, name, line, $"grades:{courseId}", name, line));
            }

            await notifier.AddAsync(userId, found, CancellationToken.None);
            if (db.Entry(state).State == EntityState.Detached)
            {
                db.Attach(state); // sending a push clears the context, once what it held was saved
            }
        }
    }

    /// <summary>"N of M handed in" per current course, from the course's activity overview (one read each;
    /// <see cref="AssignmentOverview"/>): never an assignment's own submission status, which logs "feedback viewed" for the
    /// student when it shows them feedback (CampusPulse-ro/api#112). A course Moodle refuses, or whose overview is in a
    /// language the API doesn't know, keeps its last count. By day it also finds the assignments not handed in that are due within
    /// <see cref="DueSoon"/> and that Campus Virtual sends no notice for (<see cref="CampusVirtualDeadlinesLeftOut.SoonAsync"/>, api#255).</summary>
    private async Task CountsAsync(OpenConnection open, List<NewNotification> found, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var (handedIn, missing) = (new Dictionary<long, IReadOnlySet<long>>(), false);
        foreach (var (courseId, _) in await CurrentCoursesAsync(open, cancellationToken))
        {
            JsonElement overview;
            try
            {
                overview = await moodle.ReadAsync(open.Session, MoodleFunctions.CourseOverview,
                    new MoodleParams().Add("courseid", courseId).Add("modname", "assign"), cancellationToken);
            }
            catch (MoodleErrorException)
            {
                continue; // no access any more, or no overview for this course: it keeps its last count
            }

            if (AssignmentOverview.Count(overview) is not { } known || AssignmentOverview.HandedIn(overview) is not { } done)
            {
                continue;
            }

            handedIn[courseId] = done;
            missing |= known.Total > known.HandedIn;
            var row = await db.CampusVirtualCourses.FirstOrDefaultAsync(c => c.UserId == open.Session.UserId && c.CourseId == courseId, cancellationToken);
            row?.AssignmentsCounted(known.Total, known.HandedIn, now);
        }

        var clock = TimeOnly.FromDateTime(RomanianTime.Local(now));
        if (!missing || clock < CampusVirtualAccessNotices.Morning || clock >= CampusVirtualAccessNotices.Night)
        {
            return; // at night the next check tells: there are several within two days
        }

        try
        {
            found.AddRange((await leftOut.SoonAsync(open, handedIn, DueSoon, cancellationToken)).Select(CampusVirtualNotices.DueSoon));
        }
        catch (MoodleErrorException e)
        {
            LogFailed(logger, open.Session.UserId, "assignments due soon: " + e.ErrorCode); // the counts and the other checks stand
        }
    }

    /// <summary>How early an assignment is told: as Campus Virtual's own notices.</summary>
    private static readonly TimeSpan DueSoon = TimeSpan.FromHours(48);

    [LoggerMessage(EventId = 871, Level = LogLevel.Information, Message = "Campus Virtual poll for {UserId} stopped: {Reason}")]
    private static partial void LogFailed(ILogger logger, Guid userId, string reason);
}

/// <summary>
/// Polls every connected student's Campus Virtual on the schedule of <see cref="CampusVirtualPollerOptions"/>: a tick every
/// few seconds picks the students with checks due (the latest first, <see cref="CampusVirtualPollerOptions.Lateness"/>, at most
/// <c>MaxStudentsPerTick</c>) and polls a few at once (<c>StudentsAtOnce</c>, CampusPulse-ro/api#164); their calls go after the
/// students' own requests (<see cref="CampusVirtualTurns"/>). The watches (api#99) have a timer of their own, so an "opens now"
/// waits for no poll. Inbox items older than 90 days are deleted here.
/// </summary>
public sealed partial class CampusVirtualPoller(IServiceScopeFactory scopes, TimeProvider time, IOptions<CampusVirtualPollerOptions> options,
    CampusVirtualConfiguration configuration, ILogger<CampusVirtualPoller> logger) : BackgroundService
{
    private const int AccessTickSeconds = 60;

    private DateTimeOffset _cleanedAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled || configuration.Keys is null)
        {
            return;
        }

        await Task.WhenAll(EveryAsync(settings.TickSeconds, TickAsync, stoppingToken), EveryAsync(settings.WatchTickSeconds, CheckWatchesAsync, stoppingToken),
            EveryAsync(AccessTickSeconds, TellAccessAsync, stoppingToken));
    }

    private async Task EveryAsync(int seconds, Func<CancellationToken, Task> tick, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await tick(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogTickFailed(logger, e);
            }
        }
    }

    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = time.GetUtcNow();
        List<(Guid UserId, PollChecks Checks)> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
            var connected = await db.CampusVirtualConnections.AsNoTracking().Where(c => c.Ciphertext != null && c.RefusedAt == null)
                .Select(c => c.UserId).ToListAsync(cancellationToken);
            var states = await db.CampusVirtualPollStates.AsNoTracking().Where(s => connected.Contains(s.UserId)).ToDictionaryAsync(s => s.UserId, cancellationToken);
            due = [.. connected
                .Select(u => (UserId: u, Checks: settings.Due(states.GetValueOrDefault(u), now), Late: settings.Lateness(states.GetValueOrDefault(u), now)))
                .Where(d => d.Checks != PollChecks.None)
                .OrderByDescending(d => d.Late)
                .Take(settings.MaxStudentsPerTick)
                .Select(d => (d.UserId, d.Checks))];
            if (now - _cleanedAt >= TimeSpan.FromHours(1))
            {
                var cutoff = now - Notification.Keep;
                await db.Notifications.Where(n => n.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
                await scope.ServiceProvider.GetRequiredService<CampusVirtualWatches>().ForgetNotifiedAsync(cancellationToken);
                var old = now - CampusVirtualQuestionnaireResponse.Keep;
                await db.CampusVirtualQuestionnaireResponses.Where(r => r.At < old).ExecuteDeleteAsync(cancellationToken);
                _cleanedAt = now;
            }
        }

        await Parallel.ForEachAsync(due, AtOnce(cancellationToken), async (student, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(student.UserId, student.Checks, token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogPollFailed(logger, student.UserId, e);
            }
        });
    }

    /// <summary>Access to Campus Virtual that ended (<see cref="CampusVirtualAccessNotices"/>).</summary>
    private async Task TellAccessAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CampusVirtualAccessNotices>().TellAsync(cancellationToken);
    }

    /// <summary>The watches that are due, a few students at once, round after round while a round is full (a lab-slot sign-up many
    /// wait for).</summary>
    public async Task CheckWatchesAsync(CancellationToken cancellationToken)
    {
        const int MaxRounds = 25; // a round that keeps failing isn't tried forever; the next tick is seconds away
        var settings = options.Value;
        for (var round = 0; round < MaxRounds; round++)
        {
            IReadOnlyList<(Guid UserId, IReadOnlyList<(CampusVirtualWatchKind, long)> Watches)> due;
            await using (var scope = scopes.CreateAsyncScope())
            {
                due = await scope.ServiceProvider.GetRequiredService<CampusVirtualWatches>().DueAsync(settings.MaxWatchesPerTick, cancellationToken);
            }

            await Parallel.ForEachAsync(due, AtOnce(cancellationToken), async (student, token) =>
            {
                await using var scope = scopes.CreateAsyncScope();
                try
                {
                    await scope.ServiceProvider.GetRequiredService<CampusVirtualWatches>().CheckStudentAsync(
                        scope.ServiceProvider.GetRequiredService<CampusVirtualConnections>(), student.UserId, student.Watches, token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    LogWatchesFailed(logger, e);
                }
            });
            if (due.Sum(s => s.Watches.Count) < settings.MaxWatchesPerTick)
            {
                return;
            }
        }
    }

    private ParallelOptions AtOnce(CancellationToken cancellationToken) =>
        new() { MaxDegreeOfParallelism = options.Value.StudentsAtOnce, CancellationToken = cancellationToken };

    [LoggerMessage(EventId = 872, Level = LogLevel.Error, Message = "Campus Virtual poller tick failed")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 873, Level = LogLevel.Error, Message = "Campus Virtual poll for {UserId} failed")]
    private static partial void LogPollFailed(ILogger logger, Guid userId, Exception exception);

    [LoggerMessage(EventId = 874, Level = LogLevel.Error, Message = "Campus Virtual watches check failed")]
    private static partial void LogWatchesFailed(ILogger logger, Exception exception);
}
