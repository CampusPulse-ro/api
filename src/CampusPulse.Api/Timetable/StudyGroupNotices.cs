using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Push;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Timetable;

/// <summary>
/// Asks the students for what a new semester needs of them (CampusPulse-ro/api#187): another group when its timetable doesn't have theirs
/// (their weeks are empty and no reminder goes out until they pick one), or else its optional subjects and lab times (missing from their
/// weeks until they choose). Only someone who opens the app would notice. An inbox item and a push, once each, from <see cref="BeforeDays"/> days
/// before the semester's first (or when it is imported, if that is later) to <see cref="AfterDays"/> days into it, between 8:00 and
/// 22:00. Nothing for a student who never picked a group, has finished, or whose programme isn't in the new timetable yet
/// (<see cref="TimetableSnapshot.IsExpectedIn"/>).
/// </summary>
public sealed partial class StudyGroupNotices(IServiceScopeFactory scopes, TimetableCache timetableCache, TimeProvider time,
    ILogger<StudyGroupNotices> logger) : BackgroundService
{
    public const int BeforeDays = 14;
    public const int AfterDays = 28;

    /// <summary>What the notices open: the screen to pick the study group, and the semester's subjects step.</summary>
    public const string GroupTarget = "group";
    public const string SubjectsTarget = "subjects";

    /// <summary>What a class time taken away is told under: the subject, and when that was.</summary>
    private const string TimeKey = "class-time:";

    /// <summary>Someone who has just picked a group is on their way through the subjects step.</summary>
    private static readonly TimeSpan JustPicked = TimeSpan.FromDays(1);

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private static readonly TimeOnly Morning = new(8, 0);
    private static readonly TimeOnly Night = new(22, 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TellAsync(stoppingToken);
                await TellTimesAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, e.GetType().Name, e);
            }
        }
    }

    /// <summary>Tells everyone who wasn't told yet; how many.</summary>
    public async Task<int> TellAsync(CancellationToken cancellationToken)
    {
        var local = RomanianTime.Local(time.GetUtcNow());
        var (today, clock) = (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
        var timetable = await timetableCache.GetAsync(cancellationToken);
        if (clock < Morning || clock >= Night || timetable.CurrentSemester(today) is not { } semester
            || today < semester.FirstDay.AddDays(-BeforeDays) || today > semester.FirstDay.AddDays(AfterDays))
        {
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        var (groupKey, subjectsKey) = ($"group:{semester.Id:N}:", $"subjects:{semester.Id:N}");
        var ids = await db.StudentSettings.Where(s => s.StudyGroupId != null).Select(s => s.UserId)
            .Union(db.StudentSemesters.Where(s => s.StudyGroupId != null).Select(s => s.UserId)).ToListAsync(cancellationToken);
        var told = (await db.Notifications.AsNoTracking().Where(n => n.SourceKey.StartsWith(groupKey) || n.SourceKey == subjectsKey)
            .Select(n => new { n.UserId, n.SourceKey }).ToListAsync(cancellationToken)).Select(n => (n.UserId, n.SourceKey)).ToHashSet();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        var (groups, subjects) = (0, 0);
        foreach (var student in await StudentTimetableChoices.LoadAsync(db, ids, cancellationToken))
        {
            // A group the snapshot doesn't have was picked from an import it hasn't loaded yet: next time.
            if (student.GroupIds.Any(id => timetable.Group(id) is null))
            {
                continue;
            }

            NewNotification notice;
            if (timetable.GroupIn(student, semester) is null)
            {
                // The group is in the key: a student who picked again, and whose new group is then gone too, is asked again.
                if (timetable.GroupBefore(student, semester) is not { } had || told.Contains((student.UserId, $"{groupKey}{had.Id:N}")) || !timetable.IsExpectedIn(had, semester))
                {
                    continue;
                }

                var group = timetable.GroupResponse(had.Id)!;
                notice = Notice($"{groupKey}{had.Id:N}", GroupTarget, NotificationTexts.PickGroup(semester.Number),
                    NotificationTexts.GroupIsGone(group.ProgrammeName, group.Year, group.Series, group.Label));
                groups++;
            }
            else if (!told.Contains((student.UserId, subjectsKey)) && timetable.AsksForSubjects(student, semester) && student.GroupPickedAt <= time.GetUtcNow() - JustPicked)
            {
                notice = Notice(subjectsKey, SubjectsTarget, NotificationTexts.ChooseSubjects(semester.Number), NotificationTexts.SubjectsAreMissing(semester.Number));
                subjects++;
            }
            else
            {
                continue;
            }

            await notifier.AddAsync(student.UserId, [notice], cancellationToken);
        }

        if (groups + subjects > 0)
        {
            LogTold(logger, groups, subjects);
        }

        return groups + subjects;
    }

    /// <summary>Tells the students whose picked class time an import took away (<see cref="TimetableSnapshot.NeedsAnotherTime"/>, api#247): by
    /// day, at any time of the semester, each subject once for each time it happens; how many notices.</summary>
    public async Task<int> TellTimesAsync(CancellationToken cancellationToken)
    {
        var local = RomanianTime.Local(time.GetUtcNow());
        var (today, clock) = (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
        if (clock < Morning || clock >= Night)
        {
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        var taken = await db.StudentSubjects.AsNoTracking().Where(s => s.TimeTakenAt != null && s.OfferedSlotId == null).ToListAsync(cancellationToken);
        if (taken.Count == 0)
        {
            return 0;
        }

        var timetable = await timetableCache.GetAsync(cancellationToken);
        var told = (await db.Notifications.AsNoTracking().Where(n => n.SourceKey.StartsWith(TimeKey)).Select(n => new { n.UserId, n.SourceKey })
            .ToListAsync(cancellationToken)).Select(n => (n.UserId, n.SourceKey)).ToHashSet();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        var count = 0;
        foreach (var student in taken.Where(p => timetable.NeedsAnotherTime(p, today)).GroupBy(p => p.UserId))
        {
            var notices = student.Select(p => (Subject: timetable.Subject(p.SubjectId)!, Key: $"{TimeKey}{p.SubjectId:N}:{p.TimeTakenAt!.Value.ToUnixTimeMilliseconds()}"))
                .Where(p => !told.Contains((student.Key, p.Key))).OrderBy(p => p.Subject.Name, StringComparer.InvariantCulture)
                .Select(p => Notice(p.Key, SubjectsTarget, new Words(p.Subject.Name, p.Subject.Name), NotificationTexts.ClassTimeChanged)).ToList();
            if (notices.Count > 0)
            {
                await notifier.AddAsync(student.Key, notices, cancellationToken);
                count += notices.Count;
            }
        }

        if (count > 0)
        {
            LogTimes(logger, count);
        }

        return count;
    }

    private static NewNotification Notice(string key, string target, Words title, Words body) =>
        new(NotificationKind.CampusVirtual, key, null, title, body, target, title, body, AnyKind: true);

    [LoggerMessage(EventId = 60, Level = LogLevel.Information, Message = "Asked {Groups} students for their group in the new semester, and {Subjects} for their subjects")]
    private static partial void LogTold(ILogger logger, int groups, int subjects);

    [LoggerMessage(EventId = 61, Level = LogLevel.Warning, Message = "Asking students about the new semester failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason, Exception exception);

    [LoggerMessage(EventId = 63, Level = LogLevel.Information, Message = "Asked for a new class time {Count} times: the faculty moved the class")]
    private static partial void LogTimes(ILogger logger, int count);
}
