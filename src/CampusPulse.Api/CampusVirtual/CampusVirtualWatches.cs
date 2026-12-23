using System.Globalization;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A watch as the API gives it: what it waits for, the activity (its panel opens by <see cref="Cmid"/>), when it
/// opens as last read, and <see cref="NotifiedAt"/> once the student was told it opened (kept a day, then gone).
/// <see cref="AccessEndsAt"/>: the access to Campus Virtual ends then, before the opening: without connecting again after it, the
/// student isn't told (null: it lasts, as far as is known).</summary>
public sealed record CampusVirtualWatchItem(CampusVirtualWatchKind Kind, long Cmid, long CourseId, string CourseName, string Name,
    DateTimeOffset OpensAt, DateTimeOffset? ClosesAt, DateTimeOffset CreatedAt, DateTimeOffset? NotifiedAt, DateTimeOffset? AccessEndsAt = null);

/// <summary>The student's watches, the soonest opening first.</summary>
public sealed record CampusVirtualWatchList(IReadOnlyList<CampusVirtualWatchItem> Items);

/// <summary>Body of <c>POST /me/campus-virtual/watches</c>: the activity (its course module) and what to wait for.</summary>
public sealed record CampusVirtualWatchRequest(long? Cmid, CampusVirtualWatchKind? Kind);

/// <summary>
/// The student's "Remind me" for an opening (CampusPulse-ro/api#99; UX spec 09 §9.1, 06 §6.2): a quiz that hasn't opened
/// (a notice 10 minutes before and one when it opens) or a sign-up, lab slots or a choice (a notice when it opens). A watch
/// is made only for an activity a fresh read says is the student's, of that kind, and not open yet. The poller
/// (<see cref="CheckStudentAsync"/>) reads Campus Virtual for a watch only when it is due (around its opening, and every few
/// hours before in case the teacher moved it), through the global cap, and notifies through the inbox and push
/// (<see cref="Notifier"/>, the <c>reminders</c> setting), once per event.
/// </summary>
public sealed partial class CampusVirtualWatches(CampusPulseDbContext db, MoodleClient moodle, CampusVirtualQuizzes quizzes,
    CampusVirtualChoices choices, Notifier notifier, TimeProvider time, ILogger<CampusVirtualWatches> logger)
{
    /// <summary>The most watches a student keeps at once.</summary>
    public const int MaxPerStudent = 50;

    /// <summary>How long before a watched quiz opens the "opens soon" notice goes.</summary>
    public static readonly TimeSpan SoonBefore = TimeSpan.FromMinutes(10);

    /// <summary>A watch far from its opening is read again this often, in case the teacher moved it.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    /// <summary>A watch is never read more often than this (a Campus Virtual that doesn't answer isn't asked every tick).</summary>
    public static readonly TimeSpan MinCheckGap = TimeSpan.FromMinutes(1);

    /// <summary>How long a watch that notified stays listed.</summary>
    public static readonly TimeSpan KeepNotified = TimeSpan.FromDays(1);

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>How far ahead the poller looks for the student's quizzes to follow on its own (api#101).</summary>
    public static readonly TimeSpan FollowAhead = TimeSpan.FromDays(7);

    public async Task<CampusVirtualWatchList> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        var accessEnds = await db.CampusVirtualConnections.AsNoTracking().Where(c => c.UserId == userId).Select(c => c.ExpiresAt).FirstOrDefaultAsync(cancellationToken);
        return new([.. (await db.CampusVirtualWatches.AsNoTracking().Where(w => w.UserId == userId && w.Asked).OrderBy(w => w.OpensAt).ThenBy(w => w.Cmid)
            .ToListAsync(cancellationToken)).Select(w => Item(w, accessEnds))]);
    }

    /// <summary>
    /// The poller's look at the student's upcoming quizzes (api#101): each quiz of their current courses that opens within
    /// <see cref="FollowAhead"/> (and later than its "soon" time) is followed as an unasked watch, for an inbox-only "opens
    /// soon", and a followed one gets its opening as read now; one the student watches keeps its own reads.
    /// </summary>
    public async Task FollowAsync(Guid userId, IEnumerable<(long Cmid, long CourseId, string CourseName, string Name, DateTimeOffset Opens,
        DateTimeOffset? Closes)> quizzes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var upcoming = quizzes.Where(q => q.Opens > now + SoonBefore + MinCheckGap && q.Opens <= now + FollowAhead && (q.Closes is null || q.Closes > q.Opens))
            .DistinctBy(q => q.Cmid).ToList();
        if (upcoming.Count == 0)
        {
            return;
        }

        var cmids = upcoming.Select(q => q.Cmid).ToList();
        var known = await db.CampusVirtualWatches.Where(w => w.UserId == userId && w.Kind == CampusVirtualWatchKind.QuizOpens && cmids.Contains(w.Cmid))
            .ToDictionaryAsync(w => w.Cmid, cancellationToken);
        foreach (var quiz in upcoming)
        {
            if (!known.TryGetValue(quiz.Cmid, out var followed))
            {
                db.CampusVirtualWatches.Add(new CampusVirtualWatch(userId, CampusVirtualWatchKind.QuizOpens, quiz.Cmid, quiz.CourseId, quiz.CourseName,
                    quiz.Name, quiz.Opens, quiz.Closes, now, asked: false));
            }
            else if (!followed.Asked && followed.NotifiedAt is null && (followed.OpensAt != quiz.Opens || followed.ClosesAt != quiz.Closes))
            {
                followed.Read(quiz.Name, quiz.Opens, quiz.Closes, now); // moved: its "soon" for the new time
            }
        }
    }

    /// <summary>
    /// Watches the activity, after a fresh read: 404 when it isn't the student's or isn't of that kind (a quiz, or a choice
    /// or group choice); 409 <c>campus-virtual-watch-refused</c> when it is already open (<c>open</c>: nothing to wait for),
    /// closed (<c>closed</c>), or the student watches as many as allowed (<c>limit</c>). Asking again for one already
    /// watched answers it unchanged; one the poller followed on its own becomes the student's.
    /// </summary>
    public async Task<CampusVirtualWatchItem> AddAsync(OpenConnection open, long cmid, CampusVirtualWatchKind kind, CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var existing = await FindAsync(userId, kind, cmid, cancellationToken);
        if (existing is { Asked: true })
        {
            return Item(existing, open.Row.ExpiresAt);
        }

        if (await db.CampusVirtualWatches.CountAsync(w => w.UserId == userId && w.Asked, cancellationToken) >= MaxPerStudent)
        {
            throw new CampusVirtualProblemException(WatchProblems.Refused("limit"));
        }

        var activity = await ReadAsync(open, kind, cmid, cancellationToken);
        var now = time.GetUtcNow();
        if (activity.Closes is { } closes && closes <= now)
        {
            throw new CampusVirtualProblemException(WatchProblems.Refused("closed"));
        }

        if (activity.Opens is not { } opens || opens <= now)
        {
            throw new CampusVirtualProblemException(WatchProblems.Refused("open"));
        }

        if (existing is not null)
        {
            // Followed by the poller until now: the student's from here, as the fresh read has it.
            existing.Read(activity.Name, opens, activity.Closes, now);
            existing.Ask();
            await db.SaveChangesAsync(cancellationToken);
            return Item(existing, open.Row.ExpiresAt);
        }

        var watch = new CampusVirtualWatch(userId, kind, cmid, activity.CourseId, await CourseNameAsync(open, activity.CourseId, cancellationToken),
            activity.Name, opens, activity.Closes, now);
        db.CampusVirtualWatches.Add(watch);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The same watch, asked from another device at the same moment: that one.
            db.ChangeTracker.Clear();
            if (await FindAsync(userId, kind, cmid, CancellationToken.None) is { } raced)
            {
                return Item(raced, open.Row.ExpiresAt);
            }

            throw;
        }

        return Item(watch, open.Row.ExpiresAt);
    }

    /// <summary>Watches that notified <see cref="KeepNotified"/> ago, and those whose opening passed that long ago untold (a
    /// connection Campus Virtual refused meanwhile: a notice that late would mislead). The poller's hourly cleaning.</summary>
    public Task<int> ForgetNotifiedAsync(CancellationToken cancellationToken)
    {
        var kept = time.GetUtcNow() - KeepNotified;
        return db.CampusVirtualWatches.Where(w => w.NotifiedAt < kept || (w.NotifiedAt == null && w.OpensAt < kept)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Stops watching (nothing when it wasn't watched). A quiz the poller then finds again is followed on its own,
    /// inbox only.</summary>
    public Task RemoveAsync(Guid userId, long cmid, CampusVirtualWatchKind kind, CancellationToken cancellationToken) =>
        db.CampusVirtualWatches.Where(w => w.UserId == userId && w.Kind == kind && w.Cmid == cmid && w.Asked).ExecuteDeleteAsync(cancellationToken);

    /// <summary>
    /// When the poller next reads Campus Virtual for <paramref name="watch"/>: a quiz's "soon" time (10 minutes before it
    /// opens; only when the watch was made earlier than that), its opening, or the next refresh, whichever comes first, but
    /// never within <see cref="MinCheckGap"/> of the last read. Null once it notified, and for one the poller follows on
    /// its own once its "soon" has gone (or can't: nothing more to tell).
    /// </summary>
    public static DateTimeOffset? DueAt(CampusVirtualWatch watch)
    {
        if (watch.NotifiedAt is not null || (!watch.Asked && !SoonWanted(watch)))
        {
            return null;
        }

        // An unasked one isn't refreshed by reads of its own: the poller's look at the student's quizzes keeps its opening.
        var next = SoonWanted(watch) ? watch.OpensAt - SoonBefore : watch.OpensAt;
        var due = !watch.Asked || next < watch.CheckedAt + RefreshEvery ? next : watch.CheckedAt + RefreshEvery;
        return due > watch.CheckedAt + MinCheckGap ? due : watch.CheckedAt + MinCheckGap;
    }

    private static bool SoonWanted(CampusVirtualWatch watch) =>
        watch.Kind == CampusVirtualWatchKind.QuizOpens && watch.SoonAt is null && watch.CreatedAt < watch.OpensAt - SoonBefore;

    /// <summary>At most <paramref name="max"/> watches that are due, the most overdue first, by student.</summary>
    public async Task<IReadOnlyList<(Guid UserId, IReadOnlyList<(CampusVirtualWatchKind Kind, long Cmid)> Watches)>> DueAsync(int max,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();

        // Narrowed in the database (near the opening, or not read for a while; only students whose connection Campus Virtual
        // still takes, so a refused one's watches never use up the round), then exactly here.
        var (near, stale, recent) = (now + SoonBefore, now - RefreshEvery, now - MinCheckGap);
        var usable = db.CampusVirtualConnections.Where(c => c.Ciphertext != null && c.RefusedAt == null).Select(c => c.UserId);
        var candidates = await db.CampusVirtualWatches.AsNoTracking()
            .Where(w => w.NotifiedAt == null && w.CheckedAt <= recent && (w.Asked || w.SoonAt == null)
                && (w.OpensAt <= near || (w.Asked && w.CheckedAt <= stale)) && usable.Contains(w.UserId))
            .OrderBy(w => w.OpensAt).Take(max * 4).ToListAsync(cancellationToken);
        return [.. candidates.Where(w => DueAt(w) <= now).OrderBy(w => DueAt(w)).Take(max).GroupBy(w => w.UserId)
            .Select(g => (g.Key, (IReadOnlyList<(CampusVirtualWatchKind, long)>)[.. g.Select(w => (w.Kind, w.Cmid))]))];
    }

    /// <summary>
    /// The poller's part: reads Campus Virtual for one student's due <paramref name="watches"/>, with their own connection, and
    /// notifies what opened or opens soon. A moved opening is followed; a watch whose activity closed or went away ends without a
    /// notice. Its calls go as a screen's, before the poller's own checks: the student asked to hear at the minute.
    /// </summary>
    public async Task CheckStudentAsync(CampusVirtualConnections connections, Guid userId, IReadOnlyList<(CampusVirtualWatchKind Kind, long Cmid)> watches,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var due = (await db.CampusVirtualWatches.Where(w => w.UserId == userId && w.NotifiedAt == null).ToListAsync(cancellationToken))
            .Where(w => watches.Contains((w.Kind, w.Cmid)) && DueAt(w) <= now).OrderBy(w => DueAt(w)).ToList();
        if (due.Count == 0)
        {
            return;
        }

        var found = new List<NewNotification>();
        var (opened, _) = await connections.OpenAsync(userId, cancellationToken);
        var connection = opened?.InBackground(CampusVirtualLane.Reading); // nobody is looking: nothing that records a view, no writes (api#112)
        var reminders = due.Any(w => !w.Asked)
            && (await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(n => n.UserId == userId, cancellationToken))?.Reminders != false;
        foreach (var watch in due)
        {
            if (connection is not { } open)
            {
                watch.Checked(now); // no usable connection now (refused): tried again later, nothing asked
                continue;
            }

            try
            {
                if (await CheckAsync(open, watch, reminders, cancellationToken) is { } notice)
                {
                    found.Add(notice);
                }
            }
            catch (MoodleTokenRefusedException)
            {
                await connections.RefuseAsync(userId, open.Row.Nonce!, CancellationToken.None);
                connection = null;
                watch.Checked(now);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Campus Virtual down or answering oddly: this watch waits a minute; the others go on.
                LogCheckFailed(logger, userId, e.GetType().Name);
                watch.Checked(now);
            }
        }

        // The notices and the watches' new state are saved together (the notifier saves this same context); a notice
        // found twice is kept once (its source key).
        await notifier.AddAsync(userId, found, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Reads one watched activity and says what is new: it opened, or (a quiz) opens soon; or ends the watch. One
    /// the poller follows on its own tells "soon" only, to the inbox only, and only with <paramref name="reminders"/> on.</summary>
    private async Task<NewNotification?> CheckAsync(OpenConnection open, CampusVirtualWatch watch, bool reminders, CancellationToken cancellationToken)
    {
        Activity activity;
        try
        {
            activity = await ReadAsync(open, watch.Kind, watch.Cmid, cancellationToken);
        }
        catch (CampusVirtualNotFoundException)
        {
            db.CampusVirtualWatches.Remove(watch); // gone, hidden, or no longer the student's
            return null;
        }

        var now = time.GetUtcNow();
        if (activity.Closes is { } closes && closes <= now)
        {
            db.CampusVirtualWatches.Remove(watch); // closed before it could be told open (or before it opened at all)
            return null;
        }

        var quiz = watch.Kind == CampusVirtualWatchKind.QuizOpens;
        if (!watch.Asked && (activity.Opens is not { } at || at <= now))
        {
            watch.Notified(now); // open already: nothing left to tell unasked
            return null;
        }

        if (activity.Opens is not { } opens || opens <= now)
        {
            // Everything read first; the watch changes only with the notice in hand.
            var places = quiz ? null : await PlacesAsync(open, activity.Choice!, cancellationToken);
            var opened = activity.Opens ?? watch.OpensAt;
            var body = quiz
                ? $"{activity.Name} is open" + (activity.Closes is { } c ? $", closes {When(c, now)}" : "")
                : $"{activity.Name}: open now" + (places is { } n ? string.Create(CultureInfo.InvariantCulture, $". {n} {(n == 1 ? "place" : "places")}") : "");
            watch.Read(activity.Name, opened, activity.Closes, now);
            watch.Notified(now);
            return Notice(watch, "open", opened, body, activity.Closes ?? now.AddDays(1));
        }

        watch.Read(activity.Name, opens, activity.Closes, now);
        if (SoonWanted(watch) && opens - now <= SoonBefore)
        {
            watch.Soon(now);
            if (!watch.Asked && !reminders)
            {
                return null; // reminders off: nothing unasked
            }

            var minutes = Math.Max(1, (int)Math.Ceiling((opens - now).TotalMinutes));
            return Notice(watch, "soon", opens, string.Create(CultureInfo.InvariantCulture, $"{activity.Name} opens in {minutes} min, at {When(opens, now)}"), opens);
        }

        return null;
    }

    /// <summary>A notice for the inbox and the push: the course, the line; it opens the activity's panel. A quiz's takes the
    /// place of Campus Virtual's own notice about the opening. What it says is true
    /// until <paramref name="until"/>.</summary>
    private static NewNotification Notice(CampusVirtualWatch watch, string what, DateTimeOffset opens, string body, DateTimeOffset until)
    {
        var quiz = watch.Kind == CampusVirtualWatchKind.QuizOpens;
        var title = watch.CourseName.Length > 0 ? watch.CourseName : watch.Name;
        return new NewNotification(quiz ? NotificationKind.QuizOpens : NotificationKind.SignupOpens,
            quiz ? NoticeKey(watch.Cmid, what, opens) : string.Create(CultureInfo.InvariantCulture, $"watch:signup:{watch.Cmid}:{what}:{opens.ToUnixTimeSeconds()}"),
            watch.CourseId, title, body, string.Create(CultureInfo.InvariantCulture, $"{(quiz ? "quiz" : "choice")}:{watch.Cmid}"), title, body,
            InboxOnly: !watch.Asked, TrueUntil: until, Replaces: quiz ? CampusVirtualNotices.QuizOpening(watch.Cmid) : null);
    }

    /// <summary>The source key of our notice that a quiz opens "soon" or is "open".</summary>
    public static string NoticeKey(long cmid, string what, DateTimeOffset opens) =>
        string.Create(CultureInfo.InvariantCulture, $"watch:quiz:{cmid}:{what}:{opens.ToUnixTimeSeconds()}");

    /// <summary>Romanian time, as a student reads it: the time today, else the day and time.</summary>
    private static string When(DateTimeOffset instant, DateTimeOffset now)
    {
        var local = RomanianTime.Local(instant);
        return RomanianTime.DateOf(instant) == RomanianTime.DateOf(now) ? local.ToString("HH:mm", English) : local.ToString("ddd d MMM, HH:mm", English);
    }

    /// <summary>The free places of an open sign-up, when every option says its limit and how many took it; null when they
    /// can't be read (the notice goes without them: being told it opened matters more).</summary>
    private async Task<int?> PlacesAsync(OpenConnection open, ChoiceRef found, CancellationToken cancellationToken)
    {
        CampusVirtualChoice choice;
        try
        {
            choice = await choices.ChoiceAsync(open, found, null, cancellationToken);
        }
        catch (Exception e) when (e is not (OperationCanceledException or MoodleTokenRefusedException))
        {
            return null;
        }

        return choice.Options.Count > 0 && choice.Options.All(o => o.Capacity is not null && o.Taken is not null)
            ? choice.Options.Sum(o => Math.Max(0, o.Capacity!.Value - o.Taken!.Value))
            : null;
    }

    private sealed record Activity(long CourseId, string Name, DateTimeOffset? Opens, DateTimeOffset? Closes, ChoiceRef? Choice = null);

    /// <summary>The watched activity as Campus Virtual has it now: its course, name and window. 404 (thrown) when it isn't
    /// the student's or isn't of that kind.</summary>
    private async Task<Activity> ReadAsync(OpenConnection open, CampusVirtualWatchKind kind, long cmid, CancellationToken cancellationToken)
    {
        if (kind == CampusVirtualWatchKind.QuizOpens)
        {
            var quiz = await quizzes.FindAsync(open, cmid, cancellationToken);
            return new Activity(quiz.CourseId, MoodleText.Formatted(MoodleJson.String(quiz.Settings, "name") ?? ""),
                MoodleJson.Time(quiz.Settings, "timeopen"), MoodleJson.Time(quiz.Settings, "timeclose"));
        }

        var choice = await choices.FindAsync(open, cmid, cancellationToken);
        var (name, opens, closes) = CampusVirtualChoices.WindowOf(choice);
        return new Activity(choice.CourseId, name, opens, closes, choice);
    }

    /// <summary>The course's name as CampusPulse keeps it for the student, else as Campus Virtual gives it.</summary>
    private async Task<string> CourseNameAsync(OpenConnection open, long courseId, CancellationToken cancellationToken)
    {
        var kept = await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == open.Session.UserId && c.CourseId == courseId)
            .Select(c => c.FullName).FirstOrDefaultAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(kept))
        {
            return kept;
        }

        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "id").Add("value", courseId),
            cancellationToken);
        return MoodleJson.Array(body, "courses").Where(c => MoodleJson.Number(c, "id") == courseId)
            .Select(c => MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? "")).FirstOrDefault() ?? "";
    }

    private Task<CampusVirtualWatch?> FindAsync(Guid userId, CampusVirtualWatchKind kind, long cmid, CancellationToken cancellationToken) =>
        db.CampusVirtualWatches.FirstOrDefaultAsync(w => w.UserId == userId && w.Kind == kind && w.Cmid == cmid, cancellationToken);

    /// <summary>A watch as the student sees it; <paramref name="accessEnds"/> only when that is before the opening.</summary>
    private static CampusVirtualWatchItem Item(CampusVirtualWatch w, DateTimeOffset? accessEnds) =>
        new(w.Kind, w.Cmid, w.CourseId, w.CourseName, w.Name, w.OpensAt, w.ClosesAt, w.CreatedAt, w.NotifiedAt,
            w.NotifiedAt is null && accessEnds < w.OpensAt ? accessEnds : null);

    [LoggerMessage(EventId = 896, Level = LogLevel.Warning, Message = "Campus Virtual watch check for {UserId} failed: {Error}")]
    private static partial void LogCheckFailed(ILogger logger, Guid userId, string error);
}

/// <summary>A watch Campus Virtual's state doesn't call for.</summary>
public static class WatchProblems
{
    /// <summary><c>open</c> (nothing to wait for: it is open, or opens whenever), <c>closed</c>, <c>limit</c> (as many
    /// watches as allowed).</summary>
    public static ProblemHttpResult Refused(string reason) => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-watch-refused",
        "Not watched", reason switch
        {
            "open" => "It is open already: nothing to wait for.",
            "closed" => "It has closed.",
            _ => $"You watch {CampusVirtualWatches.MaxPerStudent} already: remove one first.",
        },
        new Dictionary<string, object?> { ["reason"] = reason });
}
