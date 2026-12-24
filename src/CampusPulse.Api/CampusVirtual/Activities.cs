using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The course of a Campus Virtual item: its Moodle id and names (plain text).</summary>
public sealed record CampusVirtualCourseRef(long Id, string ShortName, string FullName);

/// <summary>
/// One of the student's Campus Virtual deadlines (a calendar action event; <see cref="Id"/> below zero: an assignment that the calendar leaves
/// out, <see cref="CampusVirtualDeadlinesLeftOut"/>). <see cref="Module"/> is Moodle's module name
/// (<c>assign</c>, <c>quiz</c>, <c>forum</c>, …); <see cref="Cmid"/> the activity's course module id when the event says
/// it (completion is looked up by it); <see cref="EventType"/> Moodle's (<c>due</c>, <c>close</c>,
/// <c>expectcompletionon</c>, …); <see cref="ActionName"/> what Campus Virtual asks the student to do ("Add
/// submission"), when it says. Names are plain text. <see cref="ExtensionDue"/>: for an assignment's due event, the student's
/// extension (until then they may still submit, whatever the due and cut-off dates), as their own read of the assignment
/// last said it; null when unknown or none (CampusPulse-ro/api#122).
/// </summary>
public sealed record CampusVirtualDeadline(long Id, string Name, string ActivityName, string Module, long? Cmid, string EventType,
    DateTimeOffset DueAt, bool Overdue, string? Url, CampusVirtualCourseRef? Course, string? ActionName, DateTimeOffset? ExtensionDue);

/// <summary>An activity's completion as Moodle tracks it for the student.</summary>
public enum CampusVirtualCompletionState
{
    Incomplete,
    Complete,
    CompletePass,
    CompleteFail,
}

/// <summary>How an activity's completion is tracked: not at all, by the student (<see cref="Manual"/>), or by Moodle.</summary>
public enum CampusVirtualCompletionTracking
{
    None,
    Manual,
    Automatic,
}

/// <summary>
/// An activity's completion for the student. <see cref="Done"/>: complete in any way (passed or failed included: it is
/// the student's own tick). <see cref="CanMarkManually"/>: Moodle would accept the student marking it done or not done
/// by hand (manual tracking, not automatic, not overridden by a teacher, the student tracked and able to see it); the
/// write's answer stays the final word. <see cref="Overridden"/>: a teacher set it.
/// </summary>
public sealed record CampusVirtualCompletion(long Cmid, string Module, CampusVirtualCompletionState State, CampusVirtualCompletionTracking Tracking, bool Done,
    bool Overridden, bool CanMarkManually);

/// <summary>
/// Campus Virtual deadlines and activity completion, ported from mobile's <c>activities.ts</c> (CampusPulse-ro/api#86).
/// Shapes seen on cv.upt.ro (Moodle 5.2), October 2026:
/// <list type="bullet">
/// <item><c>core_calendar_get_action_events_by_timesort</c> → <c>{events, firstid, lastid}</c>; an event has
/// <c>id, name, activityname, modulename, instance, eventtype, timesort, overdue, url, course{id, shortname, fullname},
/// action{name, url, itemcount, actionable}</c>. Its <c>instance</c> is the course module id, as the <c>id=</c> of its
/// <c>url</c> (<c>/mod/&lt;module&gt;/view.php?id=&lt;cmid&gt;</c>). Names can carry HTML entities.</item>
/// <item><c>core_completion_get_activities_completion_status</c> → <c>{statuses, warnings}</c>; a status has <c>cmid,
/// modname, instance, state, tracking, overrideby, valueused, hascompletion, isautomatic, istrackeduser, uservisible,
/// timecompleted</c>.</item>
/// </list>
/// </summary>
public static partial class Activities
{
    /// <summary>The events of <c>core_calendar_get_action_events_by_timesort</c>, soonest first.</summary>
    public static IReadOnlyList<CampusVirtualDeadline> ParseDeadlines(JsonElement body) =>
        [.. MoodleJson.Array(body, "events").Select(ParseDeadline).OfType<CampusVirtualDeadline>().OrderBy(d => d.DueAt).ThenBy(d => d.Id)];

    private static CampusVirtualDeadline? ParseDeadline(JsonElement e)
    {
        if (MoodleJson.Number(e, "id") is not { } id
            || (MoodleJson.Number(e, "timesort") ?? MoodleJson.Number(e, "timestart")) is not { } timesort)
        {
            return null;
        }

        var url = MoodleJson.String(e, "url");
        var name = MoodleText.Formatted(MoodleJson.String(e, "name") ?? "");
        var activityName = MoodleText.Formatted(MoodleJson.String(e, "activityname") ?? "");
        CampusVirtualCourseRef? course = null;
        if (MoodleJson.Object(e, "course") is { } c && MoodleJson.Number(c, "id") is { } courseId)
        {
            course = new CampusVirtualCourseRef(courseId, MoodleText.Formatted(MoodleJson.String(c, "shortname") ?? ""),
                MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? ""));
        }

        var actionName = MoodleJson.Object(e, "action") is { } action ? MoodleText.Formatted(MoodleJson.String(action, "name") ?? "") : "";
        return new CampusVirtualDeadline(id, name, activityName.Length > 0 ? activityName : name, MoodleJson.String(e, "modulename") ?? "",
            CmidFromUrl(url) ?? MoodleJson.Number(e, "instance"), MoodleJson.String(e, "eventtype") ?? "",
            DateTimeOffset.FromUnixTimeSeconds(timesort), MoodleJson.Bool(e, "overdue") == true, WebAddress.Of(url), course,
            actionName.Length > 0 ? actionName : null, null);
    }

    /// <summary>The cmid in an activity link (<c>/mod/assign/view.php?id=123</c>), or null.</summary>
    private static long? CmidFromUrl(string? url) =>
        url is not null && ActivityLink().Match(url) is { Success: true } m && long.TryParse(m.Groups[1].ValueSpan, out var cmid) ? cmid : null;

    [GeneratedRegex(@"/mod/[a-z0-9_]+/view\.php\?(?:[^#]*&)?id=(\d+)")]
    private static partial Regex ActivityLink();

    /// <summary>The statuses of <c>core_completion_get_activities_completion_status</c>.</summary>
    public static IReadOnlyList<CampusVirtualCompletion> ParseCompletion(JsonElement body)
    {
        var result = new List<CampusVirtualCompletion>();
        foreach (var s in MoodleJson.Array(body, "statuses"))
        {
            if (MoodleJson.Number(s, "cmid") is not { } cmid)
            {
                continue;
            }

            var state = MoodleJson.Number(s, "state") ?? 0;
            var tracking = MoodleJson.Number(s, "tracking") ?? 0;
            var overridden = MoodleJson.Number(s, "overrideby") is not null;
            // Missing means the site doesn't send it: don't treat that as a refusal.
            var hasCompletion = MoodleJson.Bool(s, "hascompletion") != false;
            var isAutomatic = MoodleJson.Bool(s, "isautomatic") == true;
            var isTracked = MoodleJson.Bool(s, "istrackeduser") != false;
            var visible = MoodleJson.Bool(s, "uservisible") != false;
            result.Add(new CampusVirtualCompletion(cmid, MoodleJson.String(s, "modname") ?? "",
                state switch
                {
                    1 => CampusVirtualCompletionState.Complete,
                    2 => CampusVirtualCompletionState.CompletePass,
                    3 => CampusVirtualCompletionState.CompleteFail,
                    _ => CampusVirtualCompletionState.Incomplete,
                },
                tracking switch
                {
                    1 => CampusVirtualCompletionTracking.Manual,
                    2 => CampusVirtualCompletionTracking.Automatic,
                    _ => CampusVirtualCompletionTracking.None,
                },
                Done: state >= 1, // 3 = done but failed: still "done" for the student's own tick
                Overridden: overridden,
                CanMarkManually: tracking == 1 && hasCompletion && !isAutomatic && !overridden && isTracked && visible));
        }

        return result;
    }
}
