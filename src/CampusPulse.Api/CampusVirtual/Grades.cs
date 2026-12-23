using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// A student's grades in a course (CampusPulse-ro/api#86), from <c>gradereport_user_get_grade_items</c>: raw numbers,
/// never Campus Virtual's localised strings ("8,50"); items grouped by category, with each category's subtotal (its
/// <c>category</c> item) and name (<see cref="CategoryNames"/>, asked for only when one shows:
/// <see cref="ShowsCategoryNames"/>); hidden items left out; the course total apart.
/// "New" is a grade that appeared or changed since the student's last visit to the course, by what CampusPulse kept.
/// </summary>
public static partial class Grades
{
    /// <summary>Whether <see cref="Build"/> shows a category's name: only when the report has an item in one below the course's own
    /// (whose heading has none). Otherwise the names needn't be asked for (api#230).</summary>
    public static bool ShowsCategoryNames(JsonElement body)
    {
        var items = Shown(body);
        var top = TopCategory(items);
        return items.Where(IsGraded).Any(i => CategoryOf(i, top) != top);
    }

    /// <summary>
    /// The categories' names by id, from the student's grade table (<c>gradereport_user_get_grades_table</c>, api#232). It is HTML
    /// made for people, so only what is certain is taken: a category's row says its id twice (the row's own and its link's), and
    /// its name is the text of the one <c>span</c> beside that link (Moodle 5.2 and 5.3). Any other row gives no name.
    /// </summary>
    public static IReadOnlyDictionary<long, string> CategoryNames(JsonElement table)
    {
        var parser = new HtmlParser();
        var names = new List<(long Id, string Name)>();
        foreach (var row in MoodleJson.Array(table, "tables").SelectMany(t => MoodleJson.Array(t, "tabledata")))
        {
            if (MoodleJson.Object(row, "itemname") is not { } cell || CategoryRow().Match(MoodleJson.String(cell, "id") ?? "") is not { Success: true } match
                || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            using var document = parser.ParseDocument(MoodleJson.String(cell, "content") ?? "");
            var links = document.QuerySelectorAll("[data-categoryid]");
            var spans = links.Length == 1 && links[0].GetAttribute("data-categoryid") == match.Groups[1].Value
                ? links[0].ParentElement!.Children.Where(c => c.LocalName == "span").ToList() : [];
            if (spans.Count == 1 && spans[0].TextContent.Trim() is { Length: > 0 } name)
            {
                names.Add((id, name));
            }
        }

        return names.Distinct().GroupBy(n => n.Id).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Name);
    }

    [GeneratedRegex("^cat_([0-9]+)_[0-9]+$")]
    private static partial Regex CategoryRow();

    /// <summary>The report's items without the hidden ones.</summary>
    private static List<JsonElement> Shown(JsonElement body) => [.. MoodleJson.Array(MoodleJson.Array(body, "usergrades").FirstOrDefault(), "gradeitems")
        .Where(i => MoodleJson.Bool(i, "gradeishidden") != true)];

    /// <summary>The course's own category; null when the report doesn't have the course's total.</summary>
    private static long? TopCategory(List<JsonElement> items) =>
        items.FirstOrDefault(i => MoodleJson.String(i, "itemtype") == "course") is { ValueKind: JsonValueKind.Object } course ? MoodleJson.Number(course, "iteminstance") : null;

    /// <summary>Something graded, not a category's or the course's total.</summary>
    private static bool IsGraded(JsonElement item) => MoodleJson.String(item, "itemtype") is not ("course" or "category");

    private static long CategoryOf(JsonElement item, long? top) => MoodleJson.Number(item, "categoryid") ?? top ?? 0;

    public static (CampusVirtualGrades Grades, IReadOnlyDictionary<long, CampusVirtualGradeSeen> Seen) Build(Guid userId, long courseId,
        JsonElement body, IReadOnlyDictionary<long, string> categoryNames, CampusVirtualFiles files,
        IReadOnlyDictionary<long, CampusVirtualGradeSeen>? previous, DateTimeOffset? lastVisit, DateTimeOffset now)
    {
        var items = Shown(body);
        var seen = new Dictionary<long, CampusVirtualGradeSeen>();

        var course = items.FirstOrDefault(i => MoodleJson.String(i, "itemtype") == "course");
        var topCategory = TopCategory(items);
        var totals = items.Where(i => MoodleJson.String(i, "itemtype") == "category" && MoodleJson.Number(i, "iteminstance") is not null)
            .GroupBy(i => MoodleJson.Number(i, "iteminstance")!.Value).ToDictionary(g => g.Key, g => g.First());

        var categories = new List<CampusVirtualGradeCategory>();
        foreach (var group in items.Where(IsGraded).GroupBy(i => CategoryOf(i, topCategory)))
        {
            var list = new List<CampusVirtualGradeItem>();
            foreach (var item in group)
            {
                if (MoodleJson.Number(item, "id") is not { } id)
                {
                    continue;
                }

                var value = ValueOf(item);
                var feedback = files.CleanHtml(userId, courseId, MoodleJson.String(item, "feedback"));
                var before = previous?.GetValueOrDefault(id);
                var record = before is not null && before.Grade == value.Grade && before.Feedback == feedback
                    ? before
                    : new CampusVirtualGradeSeen(value.Grade, feedback, now);
                seen[id] = record;
                // New: graded (or changed) since the last visit, once CampusPulse knew the grades before.
                var isNew = previous is not null && lastVisit is { } visit && record.ChangedAt > visit && (value.Grade is not null || feedback.Length > 0);
                list.Add(new CampusVirtualGradeItem(id, MoodleText.Formatted(MoodleJson.String(item, "itemname") ?? ""),
                    MoodleJson.String(item, "itemtype") ?? "", MoodleJson.String(item, "itemmodule"), MoodleJson.Number(item, "cmid"), value, feedback,
                    MoodleJson.Bool(item, "locked") == true, MoodleJson.Time(item, "gradedategraded"), isNew, MoodleJson.Time(item, "gradedatesubmitted")));
            }

            var name = group.Key == topCategory ? null : categoryNames.GetValueOrDefault(group.Key);
            categories.Add(new CampusVirtualGradeCategory(group.Key, name, totals.TryGetValue(group.Key, out var total) ? ValueOf(total) : null, list));
        }

        // The course's own category first, then the others in Campus Virtual's order.
        categories = [.. categories.OrderBy(c => c.Id == topCategory ? 0 : 1)];
        return (new CampusVirtualGrades(courseId, true, categories, course.ValueKind == JsonValueKind.Object ? ValueOf(course) : null, now), seen);
    }

    /// <summary>A grade report item's raw value, range and percentage, and Moodle's text for the grade when the item isn't
    /// graded in numbers.</summary>
    public static CampusVirtualGradeValue ValueOf(JsonElement item)
    {
        var min = Number(item, "grademin") ?? 0;
        var max = Number(item, "grademax") ?? 0;
        var grade = Number(item, "graderaw");
        double? percentage = grade is { } g && max > min ? Math.Round((g - min) / (max - min) * 100, 2) : null;
        var text = grade is not null && IsNamed(MoodleJson.String(item, "rangeformatted"))
            && MoodleJson.String(item, "gradeformatted") is { } formatted && MoodleText.Formatted(formatted).Trim() is { Length: > 0 } shown
            ? shown
            : null;
        return new CampusVirtualGradeValue(grade, min, max, percentage, text);
    }

    /// <summary>
    /// Whether an item's range, as Moodle shows it, is in words rather than numbers: a scale ("Respins&amp;ndash;Admis"), a
    /// letter ("F&amp;ndash;A"), not points or a percentage ("0&amp;ndash;10", "0,00 %&amp;ndash;100,00 %"). The report gives a
    /// scale item no <c>scaleid</c> (measured on the lab), so its range text is how it is told apart.
    /// </summary>
    public static bool IsNamed(string? range)
    {
        if (range is null)
        {
            return false;
        }

        var ends = MoodleText.Formatted(range).Split('\u2013', 2);
        return ends.Length == 2 && ends.Any(end => !IsNumber(end));
    }

    private static bool IsNumber(string text) =>
        MoodleJson.RealText(text.Replace("%", "", StringComparison.Ordinal).Replace("\u00a0", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)) is not null;

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;
}
