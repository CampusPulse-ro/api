using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>What one of Campus Virtual's own notifications is about.</summary>
public enum PopupKind
{
    /// <summary>One we have no words for: told as Campus Virtual wrote it.</summary>
    Other,

    /// <summary>Something was graded: an assignment's feedback (<c>feedbackavailable</c>), a quiz attempt.</summary>
    Grading,

    /// <summary>The receipt of the student's own hand-in (<c>submissionreceipt</c>), or of the one they made for their group: Moodle
    /// sends that as someone else's (<c>submissionreceiptother</c>), from the student to themselves.</summary>
    OwnReceipt,

    /// <summary>Someone else handed the assignment in for the student.</summary>
    HandedInForYou,

    /// <summary>An assignment is due within two days.</summary>
    DueSoon,

    /// <summary>The digest of the assignments due on the day a week from now, which it doesn't name.</summary>
    DueInAWeek,

    /// <summary>An assignment was due and isn't handed in; Moodle sends it only while late work is accepted.</summary>
    Overdue,

    /// <summary>A quiz opens within two days.</summary>
    QuizOpens,

    /// <summary>The time of a quiz attempt ran out and it isn't handed in.</summary>
    QuizTimeUp,

    /// <summary>A quiz attempt was handed in, by the student or by Campus Virtual when the time ran out.</summary>
    QuizHandedIn,

    /// <summary>A new discussion or reply in a forum.</summary>
    ForumPost,
}

/// <summary>
/// One of Campus Virtual's own notifications (<c>message_popup_get_popup_notifications</c>), read for its data, never for its text,
/// which is in Campus Virtual's language with dates in another. <see cref="Name"/>: the activity's, or the discussion's.
/// <see cref="At"/>: when the assignment is due or the quiz opens, for this student. <see cref="Until"/>: the end of late work, null
/// when it has none (or, with <see cref="SaysLateWork"/> false, when that isn't said).
/// </summary>
public sealed partial record CampusVirtualPopup(long Id, PopupKind Kind, string Subject, string Name, string? Url, long? Cmid, long? CourseId, long? DiscussionId,
    DateTimeOffset? At, DateTimeOffset? Until, bool SaysLateWork, DateTimeOffset? CreatedAt)
{
    /// <summary>The site itself is Moodle's course 1.</summary>
    private const long SiteCourse = 1;

    public static CampusVirtualPopup Of(JsonElement n)
    {
        var custom = Custom(MoodleJson.String(n, "customdata"));
        var url = MoodleJson.String(n, "contexturl") is { Length: > 0 } raw ? WebUtility.HtmlDecode(raw) : null;
        var kind = KindOf(n, custom);
        return new CampusVirtualPopup(MoodleJson.Number(n, "id") ?? 0, kind, MoodleText.Plain(MoodleJson.String(n, "subject") ?? ""),
            MoodleText.Plain(MoodleJson.String(n, "contexturlname") ?? ""), url,
            MoodleJson.Number(custom, "cmid") ?? IdIn(ActivityPattern(), url),
            MoodleJson.Number(custom, "courseid") is { } course and > SiteCourse ? course : null,
            kind == PopupKind.ForumPost ? MoodleJson.Number(custom, "discussionid") ?? IdIn(DiscussionPattern(), url) : null,
            MoodleJson.Time(custom, kind == PopupKind.QuizOpens ? "timeopen" : "duedate"), MoodleJson.Time(custom, "cutoffdate"),
            MoodleJson.Number(custom, "cutoffdate") is not null, MoodleJson.Time(n, "timecreated"));
    }

    public static PopupKind KindOf(JsonElement n) => KindOf(n, Custom(MoodleJson.String(n, "customdata")));

    private static PopupKind KindOf(JsonElement n, JsonElement custom)
    {
        var eventType = MoodleJson.String(n, "eventtype") ?? "";
        return (MoodleJson.String(n, "component"), eventType, MoodleJson.String(custom, "messagetype")) switch
        {
            (_, _, "submissionreceipt") => PopupKind.OwnReceipt,
            (_, _, "submissionreceiptother") => MoodleJson.Number(n, "useridfrom") is { } from && from == MoodleJson.Number(n, "useridto")
                ? PopupKind.OwnReceipt
                : PopupKind.HandedInForYou,
            (_, _, "feedbackavailable" or "feedbackavailableanon") => PopupKind.Grading,
            ("mod_assign", "assign_due_soon", _) => PopupKind.DueSoon,
            ("mod_assign", "assign_due_digest", _) => PopupKind.DueInAWeek,
            ("mod_assign", "assign_overdue", _) => PopupKind.Overdue,
            ("mod_quiz", "quiz_open_soon", _) => PopupKind.QuizOpens,
            ("mod_quiz", "attempt_overdue", _) => PopupKind.QuizTimeUp,
            ("mod_quiz", "confirmation", _) => PopupKind.QuizHandedIn,
            ("mod_forum", "posts", _) => PopupKind.ForumPost,
            _ when eventType.Contains("grad", StringComparison.OrdinalIgnoreCase) => PopupKind.Grading,
            _ => PopupKind.Other,
        };
    }

    private static JsonElement Custom(string? json)
    {
        try
        {
            using var data = JsonDocument.Parse(json is { Length: > 0 } ? json : "{}");
            return data.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default; // not JSON: judged by the event type alone
        }
    }

    private static long? IdIn(Regex pattern, string? url) =>
        url is not null && pattern.Match(url) is { Success: true } m && long.TryParse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture, out var id) ? id : null;

    [GeneratedRegex(@"/mod/[a-z0-9_]+/view\.php\?(?:[^#]*&)?id=(\d+)")]
    private static partial Regex ActivityPattern();

    [GeneratedRegex(@"[?&]d=(\d+)")]
    private static partial Regex DiscussionPattern();
}

/// <summary>The course a notification is about, as the courses list keeps it; empty names when it doesn't.</summary>
public sealed record NoticeCourse(long Id, string Name, string ShortName);

/// <summary>
/// Campus Virtual's own notifications in our words (CampusPulse-ro/api#195): the course, then a line written from the data, in
/// English like every other notification (the API doesn't know the app's language), and true for as long as it stays in the inbox. One it has no words for stays as Campus Virtual
/// wrote it, without a second line that repeats the first.
/// </summary>
public static class CampusVirtualNotices
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>What a notice about the quiz's opening is kept under, whatever the time: the latest takes the place of the others.</summary>
    public static string QuizOpening(long cmid) => string.Create(CultureInfo.InvariantCulture, $"cv:quiz-opens:{cmid}:");

    /// <summary>The student's notice for <paramref name="popup"/>; null when what it says is over (due soon, read after it was due:
    /// Campus Virtual says so itself when it isn't handed in).</summary>
    public static NewNotification? Of(CampusVirtualPopup popup, NoticeCourse? course, DateTimeOffset now)
    {
        var name = popup.Name;
        var line = name.Length == 0 && popup.Kind != PopupKind.DueInAWeek ? null : popup.Kind switch
        {
            PopupKind.DueSoon => popup.At is { } due ? $"{name} is due {When(due)}" : $"{name} is due soon",
            PopupKind.DueInAWeek => popup.CreatedAt is { } sent ? $"You have assignments due on {Day(sent.AddDays(7))}" : "You have assignments due in a week",
            PopupKind.Overdue => (popup.At is { } was ? $"{name} was due {When(was)} and wasn't handed in" : $"{name} is overdue and wasn't handed in")
                + (popup.Until is { } until ? $". Late work is accepted until {When(until)}" : popup.SaysLateWork ? ". Late work is accepted" : ""),
            PopupKind.HandedInForYou => $"{name} was handed in for you",
            PopupKind.QuizOpens => popup.At is { } opens ? $"{name} {(opens > now ? "opens" : "opened")} {When(opens)}" : $"{name} opens soon",
            PopupKind.QuizTimeUp => $"{name}: your time is up and the attempt isn't handed in. Hand it in now, or it won't count",
            PopupKind.QuizHandedIn => $"{name}: your attempt was handed in",
            PopupKind.ForumPost => IsFirstPost(popup, course) switch
            {
                true => $"New discussion: {name}",
                false => $"New reply: {name}",
                null => $"New post: {name}",
            },
            _ => null,
        };
        var key = string.Create(CultureInfo.InvariantCulture, $"cv:{popup.Id}");
        if (line is null)
        {
            var context = popup.Subject.Contains(name, StringComparison.OrdinalIgnoreCase) ? "" : name;
            return new NewNotification(NotificationKind.CampusVirtual, key, null, popup.Subject, context, popup.Url, popup.Subject, context);
        }

        if (popup.Kind == PopupKind.DueSoon && popup.At <= now)
        {
            return null;
        }

        var replaces = (popup.Kind, popup.Cmid) switch
        {
            (PopupKind.QuizOpens, { } quiz) => QuizOpening(quiz),
            (PopupKind.DueSoon or PopupKind.Overdue, { } assignment) => string.Create(CultureInfo.InvariantCulture, $"cv:due:{assignment}:"),
            _ => null,
        };
        var target = popup switch
        {
            { DiscussionId: { } discussion } => string.Create(CultureInfo.InvariantCulture, $"discussion:{discussion}"),
            { Cmid: { } quiz, Kind: PopupKind.QuizOpens or PopupKind.QuizTimeUp or PopupKind.QuizHandedIn } => string.Create(CultureInfo.InvariantCulture, $"quiz:{quiz}"),
            _ => popup.Url,
        };
        var title = course is { Name.Length: > 0 } ? course.Name : popup.Kind == PopupKind.DueInAWeek ? "Due in a week" : name;
        return new NewNotification(NotificationKind.CampusVirtual, replaces is null ? key : replaces + key, course?.Id, title, line, target, title, line,
            Replaces: replaces);
    }

    /// <summary>For something graded with no grade to tell (comments only, or a grade that isn't shown yet).</summary>
    public static NewNotification Feedback(CampusVirtualPopup popup, NoticeCourse? course)
    {
        var line = popup.Url?.Contains("/mod/assign/", StringComparison.Ordinal) == true ? $"New feedback on {popup.Name}" : $"{popup.Name} was graded";
        var title = course is { Name.Length: > 0 } ? course.Name : popup.Name;
        return new NewNotification(NotificationKind.Grade, string.Create(CultureInfo.InvariantCulture, $"cv:{popup.Id}"), course?.Id, title, line,
            popup.Url, title, line);
    }

    /// <summary>Whether a forum notification is about a discussion's first post: its subject is then the course's short name and the
    /// discussion's name ("DSA: Exam date"), a reply's has its own ("DSA: Re: Exam date"). Null when the short name isn't known.</summary>
    public static bool? IsFirstPost(CampusVirtualPopup popup, NoticeCourse? course) =>
        course is { ShortName.Length: > 0 } ? popup.Subject == $"{MoodleText.Plain(course.ShortName)}: {popup.Name}" : null;

    /// <summary>The day too, also for today: the line stays in the inbox.</summary>
    private static string When(DateTimeOffset instant) => RomanianTime.Local(instant).ToString("ddd d MMM, HH:mm", English);

    private static string Day(DateTimeOffset instant) => RomanianTime.Local(instant).ToString("ddd d MMM", English);
}
