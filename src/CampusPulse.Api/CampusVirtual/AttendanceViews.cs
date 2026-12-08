using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Why Moodle says a session can't be marked now, or didn't take a mark, by the language string it names:
/// <see cref="PasswordWrong"/>, <see cref="StatusUnavailable"/> (the chosen status isn't offered any more), <see cref="NoStatus"/>
/// (no status may be chosen now), <see cref="SharedAddress"/> (another student marked from the same address: every
/// CampusPulse student comes from its server's), <see cref="Network"/> (the session takes marks from the campus network only),
/// <see cref="Closed"/>; <see cref="Unexplained"/> when the plugin's template loses its name (it does whenever one of the
/// address checks is among them).</summary>
public enum CampusVirtualAttendanceNotice
{
    PasswordWrong,
    StatusUnavailable,
    NoStatus,
    SharedAddress,
    Network,
    Closed,
    Unexplained,
}

/// <summary>A status the student may mark themselves with (its <see cref="Name"/> as the teacher set it: "Present", "Late").</summary>
public sealed record CampusVirtualAttendanceStatus(long Id, string Name);

/// <summary>How a session is marked: the statuses offered, whether it needs the session's password, and whether some statuses
/// are hidden because their time passed (a "late" window); <see cref="Notices"/>: why it can't be, when the form says so.</summary>
public sealed record CampusVirtualAttendanceMarking(bool PasswordRequired, IReadOnlyList<CampusVirtualAttendanceStatus> Statuses, bool SomeHiddenByTime,
    IReadOnlyList<CampusVirtualAttendanceNotice> Notices);

/// <summary>
/// A session as the app's view gives it (only those from a few hours ago to a day ahead): when (<see cref="Time"/>, Moodle's
/// text; <see cref="StartsAt"/>/<see cref="EndsAt"/> when that text can be read), its group, the student's <see cref="Status"/>
/// (null: none yet) and, for a session the student may mark now, its <see cref="Id"/> and <see cref="Marking"/>. Moodle gives
/// no session's description, nor an id for a session that can't be marked.
/// </summary>
public sealed record CampusVirtualAttendanceSession(long? Id, string Time, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string? Group,
    string? Status, CampusVirtualAttendanceMarking? Marking);

/// <summary>The student's attendance summary as the plugin computes it: sessions taken so far and the points and percentage
/// they earned; all sessions and the percentage of all of them; the most points and percentage still possible. Null where the
/// view doesn't give one.</summary>
public sealed record CampusVirtualAttendanceSummary(int? TakenSessions, double? TakenPoints, double? TakenMaxPoints, double? TakenPercentage,
    int? AllSessions, double? AllPercentage, double? MaxPossiblePoints, double? MaxPoints, double? MaxPossiblePercentage);

/// <summary>A parsed attendance view: its sessions (in Moodle's order, by time), the summary and the notices.</summary>
public sealed record AttendanceViewForm(IReadOnlyList<CampusVirtualAttendanceSession> Sessions, CampusVirtualAttendanceSummary Summary,
    IReadOnlyList<CampusVirtualAttendanceNotice> Notices);

/// <summary>An attendance template the parser doesn't know: answered on Campus Virtual.</summary>
public sealed class AttendanceFormatException(string what) : Exception($"Unexpected attendance page: {what}.");

/// <summary>
/// The attendance plugin's app screens (<c>mobile_view_page_latest</c>, <c>mobile_user_form_latest</c>; CampusPulse-ro/api#103)
/// as typed data. Measured on the lab with the plugin UPT runs (2026042102's templates; the lab's 2026042103 differs only in
/// a capability check): the view lists only sessions from <c>attendance/mobilesessionfrom</c> (6 hours) ago to
/// <c>mobilesessionto</c> (24 hours) ahead, each with its time as text, its group, the status already recorded, or a button to
/// the session's self-marking form (its id); the summary is a table of language-string labels and formatted numbers
/// ("2 / 2", "100,0%"); a message names a language string, except when the plugin keyed it by number (the address checks),
/// where the template loses the name. Its "points of all sessions" row shows the percentage instead (a template slip): left
/// out.
/// </summary>
public static partial class AttendanceViews
{
    public static string Html(JsonElement body) =>
        MoodleJson.Array(body, "templates").Select(t => MoodleJson.String(t, "html")).FirstOrDefault(h => h is not null)
        ?? throw new AttendanceFormatException("no template");

    public static AttendanceViewForm ParseView(string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var root = doc.QuerySelector(".attendance_mobile_view_page") ?? throw new AttendanceFormatException("not the attendance view");
        var sessions = new List<CampusVirtualAttendanceSession>();
        foreach (var item in root.Children.Where(c => c.LocalName == "ion-item"))
        {
            var label = item.Children.FirstOrDefault(c => c.LocalName == "ion-label");
            var time = label?.Children.FirstOrDefault(c => c.LocalName == "h2")?.TextContent.Trim();
            if (label is null || time is null)
            {
                continue; // the summary's item
            }

            var h3 = label.Children.Where(c => c.LocalName == "h3").Select(c => c.TextContent.Trim()).ToList();
            var button = label.QuerySelectorAll("ion-button").FirstOrDefault(b => b.GetAttribute("method") == "mobile_user_form");
            long? id = button is not null && long.TryParse(Questionnaires.Args(button.GetAttribute("[args]") ?? "").GetValueOrDefault("sessid"),
                NumberStyles.None, CultureInfo.InvariantCulture, out var sessid) ? sessid : null;
            var (starts, ends) = Times(time);
            sessions.Add(new CampusVirtualAttendanceSession(id, time, starts, ends, NonEmpty(h3.ElementAtOrDefault(0)),
                NonEmpty(h3.ElementAtOrDefault(1)), null));
        }

        return new AttendanceViewForm(sessions, Summary(root), Notices(root));
    }

    /// <summary>A session's self-marking form: the statuses offered, whether a password is asked, why not.</summary>
    public static CampusVirtualAttendanceMarking ParseForm(string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var root = doc.QuerySelector(".attendance_mobile_user_form") ?? throw new AttendanceFormatException("not the self-marking form");
        var statuses = root.QuerySelectorAll("ion-radio-group ion-radio")
            .Select(r => long.TryParse(r.GetAttribute("value"), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? new CampusVirtualAttendanceStatus(id, r.TextContent.Trim())
                : throw new AttendanceFormatException("a status without its id"))
            .ToList();
        var hiddenByTime = root.Children.Any(c => c.LocalName == "ion-item" && Key(c.TextContent) == "somedisabledstatus");
        return new CampusVirtualAttendanceMarking(root.QuerySelector("[name=studentpass]") is not null, statuses, hiddenByTime, Notices(root));
    }

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static IReadOnlyList<CampusVirtualAttendanceNotice> Notices(IElement root) =>
    [
        .. root.QuerySelectorAll("span.messages ion-label").Select(l => Key(l.TextContent) switch
        {
            "incorrectpasswordshort" => CampusVirtualAttendanceNotice.PasswordWrong,
            "invalidstatus" => CampusVirtualAttendanceNotice.StatusUnavailable,
            "attendance_no_status" => CampusVirtualAttendanceNotice.NoStatus,
            "preventsharederror" => CampusVirtualAttendanceNotice.SharedAddress,
            "subnetwrong" => CampusVirtualAttendanceNotice.Network,
            "closed" => CampusVirtualAttendanceNotice.Closed,
            _ => CampusVirtualAttendanceNotice.Unexplained,
        }).Distinct(),
    ];

    /// <summary>The language string of <c>{{ 'plugin.mod_attendance.&lt;key&gt;' | translate }}</c> ("" when the template lost it).</summary>
    private static string? Key(string text) => LanguageString().Match(text) is { Success: true } m ? m.Groups[1].Value : null;

    private static CampusVirtualAttendanceSummary Summary(IElement root)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in root.QuerySelectorAll("ion-grid ion-row"))
        {
            var cols = row.Children.Where(c => c.LocalName == "ion-col").ToList();
            if (cols.Count == 2 && Key(cols[0].TextContent) is { Length: > 0 } key)
            {
                rows[key] = cols[1].TextContent.Trim();
            }
        }

        string? Get(string key) => rows.GetValueOrDefault(key);
        int? Count(string key) => int.TryParse(Get(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        (double?, double?) Fraction(string key) => Get(key)?.Split('/') is [var a, var b] ? (MoodleJson.RealText(a), MoodleJson.RealText(b)) : (null, null);
        double? Percent(string key) => MoodleJson.RealText(Get(key)?.TrimEnd('%').Trim());
        var (taken, takenMax) = Fraction("pointssessionscompleted");
        var (possible, max) = Fraction("maxpossiblepoints");
        return new CampusVirtualAttendanceSummary(Count("sessionscompleted"), taken, takenMax, Percent("percentagesessionscompleted"),
            Count("sessionstotal"), Percent("percentageallsessions"), possible, max, Percent("maxpossiblepercentage"));
    }

    /// <summary>"Tue 8 Dec 2026 4:34PM - 6:34PM" (the plugin's <c>strftimedmyw</c> and times), read in Romanian time.</summary>
    public static (DateTimeOffset? Starts, DateTimeOffset? Ends) Times(string text)
    {
        var m = SessionTime().Match(text);
        if (!m.Success || MoodleDates.Month(m.Groups["month"].Value) is not { } month)
        {
            return (null, null);
        }

        var (year, day) = (MoodleDates.Int(m.Groups["year"].Value), MoodleDates.Int(m.Groups["day"].Value));
        var starts = MoodleDates.Instant(year, month, day, MoodleDates.Int(m.Groups["h1"].Value), MoodleDates.Int(m.Groups["m1"].Value), m.Groups["p1"].Value);
        var ends = MoodleDates.Instant(year, month, day, MoodleDates.Int(m.Groups["h2"].Value), MoodleDates.Int(m.Groups["m2"].Value), m.Groups["p2"].Value);
        return (starts, ends is { } e && starts is { } s && e < s ? e.AddDays(1) : ends); // past midnight
    }

    [GeneratedRegex(@"plugin\.mod_attendance\.(\w*)'")]
    private static partial Regex LanguageString();

    [GeneratedRegex(@"(?<day>\d{1,2})\s+(?<month>\p{L}+\.?)\s+(?<year>\d{4})\s+(?<h1>\d{1,2}):(?<m1>\d{2})\s*(?<p1>[AaPp][Mm])?\s*-\s*(?<h2>\d{1,2}):(?<m2>\d{2})\s*(?<p2>[AaPp][Mm])?")]
    private static partial Regex SessionTime();
}
