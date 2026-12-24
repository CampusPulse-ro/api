using System.Text;
using System.Text.Json;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The students' "N of M handed in" per course, from the course's "Activities overview" for assignments
/// (<c>core_courseformat_get_overview_information</c>, <c>modname=assign</c>; CampusPulse-ro/api#112): one read per course
/// that logs nothing, where an assignment's own submission status would log "feedback viewed" for the student. The overview
/// gives each assignment's status only as Moodle's label in the student's language, so the column's header names the
/// language and the "submitted for grading" label is Moodle's own for it (measured on the lab; UPT's Moodle has Romanian and
/// English). A language the API doesn't know counts nothing rather than guess.
/// </summary>
public static class AssignmentOverview
{
    private const string StatusKey = "submissionstatus";

    /// <summary>Moodle's "submitted for grading" (<c>submissionstatus_submitted</c>), by the status column's header.</summary>
    private static readonly Dictionary<string, string> SubmittedByHeader = new(StringComparer.Ordinal)
    {
        [Normal("Status răspuns")] = Normal("Trimis pentru notare"),
        [Normal("Submission status")] = Normal("Submitted for grading"),
    };

    /// <summary>How many assignments the overview lists and how many are handed in (submitted for grading; a draft, a
    /// reopened one and one not started aren't); null when its language isn't one the API knows.</summary>
    public static (int Total, int HandedIn)? Count(JsonElement body) =>
        HandedIn(body) is { } handedIn ? (Activities(body).Count, handedIn.Count) : null;

    /// <summary>The assignments the overview says are handed in, by <c>cmid</c>; null when its language isn't one the API knows.</summary>
    public static IReadOnlySet<long>? HandedIn(JsonElement body)
    {
        var activities = Activities(body);
        if (activities.Count == 0)
        {
            return new HashSet<long>();
        }

        var header = MoodleJson.Array(body, "headers").FirstOrDefault(h => MoodleJson.String(h, "key") == StatusKey);
        if (header.ValueKind != JsonValueKind.Object || MoodleJson.String(header, "name") is not { } name
            || !SubmittedByHeader.TryGetValue(Normal(name), out var submitted))
        {
            return null;
        }

        return activities.Where(a => StatusOf(a) is { } status && Normal(status) == submitted).Select(a => MoodleJson.Number(a, "cmid")).OfType<long>().ToHashSet();
    }

    private static List<JsonElement> Activities(JsonElement body) =>
        [.. MoodleJson.Array(body, "activities").Where(a => MoodleJson.String(a, "modname") == "assign")];

    /// <summary>An activity's submission status label (the item's <c>contentjson</c> value).</summary>
    private static string? StatusOf(JsonElement activity)
    {
        var item = MoodleJson.Array(activity, "items").FirstOrDefault(i => MoodleJson.String(i, "key") == StatusKey);
        if (item.ValueKind != JsonValueKind.Object || MoodleJson.String(item, "contentjson") is not { } json)
        {
            return null;
        }

        try
        {
            using var content = JsonDocument.Parse(json);
            return MoodleJson.String(content.RootElement, "value");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Normal(string text) => MoodleText.Formatted(text).Normalize(NormalizationForm.FormC);
}
