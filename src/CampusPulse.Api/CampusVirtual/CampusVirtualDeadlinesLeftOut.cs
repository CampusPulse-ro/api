using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The student's assignments as last read, for <see cref="CampusVirtualKept.For"/>, and their courses' short names.</summary>
public sealed record KeptAssignments(IReadOnlyList<CampusVirtualAssignment> Assignments, IReadOnlyDictionary<long, string> CourseShortNames);

/// <summary>Which assignments of a course are handed in (by <c>cmid</c>), by course, as last read; null where the overview is in a language the API
/// doesn't know.</summary>
public sealed record KeptHandIns(ConcurrentDictionary<long, Task<IReadOnlySet<long>?>> ByCourse);

/// <summary>
/// The assignments that Campus Virtual's timeline leaves out though the student still has to hand them in (CampusPulse-ro/api#250; seen on the
/// lab, Moodle 5.2): one with a cut-off date and no due date has no event at all, and one that counts as done without a hand-in (by looking at
/// it, or a teacher's tick) loses its own. Only what is still ahead, and only what isn't handed in, as the course's activity overview says it:
/// an assignment's own status would log "feedback viewed" for the student (api#112).
/// </summary>
public sealed class CampusVirtualDeadlinesLeftOut(MoodleClient moodle, CampusVirtualKept kept, IOptions<CampusVirtualOptions> options, TimeProvider time)
{
    /// <summary><paramref name="timeline"/> with them, soonest first. <paramref name="full"/>: the timeline has more after its last event, so
    /// nothing later is added here; the client asks on from there.</summary>
    public async Task<IReadOnlyList<CampusVirtualDeadline>> AddAsync(OpenConnection open, IReadOnlyList<CampusVirtualDeadline> timeline, bool full, DateTimeOffset from,
        DateTimeOffset to, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        (from, to) = (from > now ? from : now, full && timeline.Count > 0 && timeline[^1].DueAt < to ? timeline[^1].DueAt : to);
        if (to < from)
        {
            return timeline; // what is over: the timeline alone
        }

        var known = timeline.Where(d => d.Module == "assign").Select(d => d.Cmid).ToHashSet();
        KeptAssignments read;
        try
        {
            read = await kept.GetAsync(open, fresh: false, () => AssignmentsAsync(open), cancellationToken);
        }
        catch (Exception e) when (e is MoodleErrorException or MoodleUnavailableException)
        {
            return timeline; // the student's deadlines are there all the same
        }

        var left = Between(read, from, to).Where(a => !known.Contains(a.Cmid)).ToList();
        if (left.Count == 0)
        {
            return timeline;
        }

        var handIns = (await kept.GetAsync(open, fresh: false, () => Task.FromResult(new KeptHandIns(new())), cancellationToken)).ByCourse;
        var added = new List<CampusVirtualDeadline>();
        foreach (var course in left.GroupBy(a => a.CourseId))
        {
            IReadOnlySet<long>? handedIn = null;
            try
            {
                handedIn = await handIns.GetOrAdd(course.Key, id => HandedInAsync(open, id)).WaitAsync(cancellationToken);
            }
            catch (Exception e) when (e is MoodleErrorException or MoodleUnavailableException)
            {
                handIns.TryRemove(course.Key, out _); // asked again next time
            }

            // Not known: most with a due date that aren't on the timeline are handed in; one with a cut-off only never was on it.
            added.AddRange(course.Where(a => handedIn is null ? a.DueAt is null : !handedIn.Contains(a.Cmid)).Select(a => Row(read, a)));
        }

        return added.Count == 0 ? timeline : [.. timeline.Concat(added).OrderBy(d => d.DueAt).ThenBy(d => d.Id)];
    }

    /// <summary>Those of them that are due within <paramref name="within"/>, for the poller's notice: Campus Virtual sends none for either kind
    /// (api#255). <paramref name="handedIn"/>: what the poller just read of each course; a course that isn't in it has none here.</summary>
    public async Task<IReadOnlyList<CampusVirtualDeadline>> SoonAsync(OpenConnection open, IReadOnlyDictionary<long, IReadOnlySet<long>> handedIn, TimeSpan within,
        CancellationToken cancellationToken)
    {
        var (from, to) = (time.GetUtcNow(), time.GetUtcNow() + within);
        var read = await kept.GetAsync(open, fresh: false, () => AssignmentsAsync(open), cancellationToken);
        var left = Between(read, from, to).Where(a => handedIn.TryGetValue(a.CourseId, out var done) && !done.Contains(a.Cmid)).ToList();
        if (left.Any(a => a.DueAt is not null))
        {
            // One that is on the timeline too is an ordinary one, and Campus Virtual tells of it.
            var timeline = Activities.ParseDeadlines(await moodle.ReadAsync(open.Session, MoodleFunctions.ActionEvents, new MoodleParams()
                .Add("timesortfrom", from.ToUnixTimeSeconds()).Add("timesortto", to.ToUnixTimeSeconds()).Add("limitnum", CampusVirtualEndpoints.MaxEvents), cancellationToken));
            left.RemoveAll(a => a.DueAt is not null && (timeline.Count >= CampusVirtualEndpoints.MaxEvents || timeline.Any(d => d.Module == "assign" && d.Cmid == a.Cmid)));
        }

        return [.. left.Select(a => Row(read, a))];
    }

    /// <summary>The assignments that take a hand-in and are due, or close when they have no due date, between the two.</summary>
    private static IEnumerable<CampusVirtualAssignment> Between(KeptAssignments read, DateTimeOffset from, DateTimeOffset to) =>
        read.Assignments.Where(a => (a.DueAt ?? a.CutoffAt) is { } at && at >= from && at <= to && (a.OnlineText is not null || a.Files is not null));

    /// <summary>Its id is below zero: the timeline's own are its events'.</summary>
    private CampusVirtualDeadline Row(KeptAssignments read, CampusVirtualAssignment a) => new(-a.Cmid, a.Name, a.Name, "assign", a.Cmid, a.DueAt is null ? "close" : "due",
        (a.DueAt ?? a.CutoffAt)!.Value, Overdue: false, $"{options.Value.BaseUrl.TrimEnd('/')}/mod/assign/view.php?id={a.Cmid}",
        new CampusVirtualCourseRef(a.CourseId, read.CourseShortNames.GetValueOrDefault(a.CourseId, ""), a.CourseName), null, a.ExtensionDue);

    private async Task<KeptAssignments> AssignmentsAsync(OpenConnection open)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.Assignments, new MoodleParams(), CancellationToken.None);
        return new(Assignments.Parse(body), MoodleJson.Array(body, "courses").Where(c => MoodleJson.Number(c, "id") is not null)
            .DistinctBy(c => MoodleJson.Number(c, "id")).ToDictionary(c => MoodleJson.Number(c, "id")!.Value, c => MoodleText.Formatted(MoodleJson.String(c, "shortname") ?? "")));
    }

    private async Task<IReadOnlySet<long>?> HandedInAsync(OpenConnection open, long courseId) =>
        AssignmentOverview.HandedIn(await moodle.ReadAsync(open.Session, MoodleFunctions.CourseOverview,
            new MoodleParams().Add("courseid", courseId).Add("modname", "assign"), CancellationToken.None));
}
