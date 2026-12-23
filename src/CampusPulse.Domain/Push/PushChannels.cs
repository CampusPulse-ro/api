namespace CampusPulse.Domain.Push;

/// <summary>
/// The Android notification channels of the CampusPulse app, by the ids it creates them with: one per kind of notification,
/// so a student can silence each on its own in Android's settings. A push to a channel the phone doesn't have isn't shown at
/// all, so the app says which ones it made when it registers (<see cref="PushDevice.Channels"/>).
/// </summary>
public static class PushChannels
{
    /// <summary>Class reminders. Every version of the app made it, but a push has to name it like the others: Android puts one
    /// that names no channel on a "Miscellaneous" channel of its own.</summary>
    public const string Default = "default";

    public const string Messages = "messages";

    public const string Grades = "grades";

    /// <summary>Courses' announcements.</summary>
    public const string Courses = "courses";

    /// <summary>Campus Virtual's own notifications.</summary>
    public const string CampusVirtual = "campus-virtual";

    /// <summary>A quiz or a sign-up the student asked to be reminded of.</summary>
    public const string ActivityReminders = "activity-reminders";

    public static readonly IReadOnlyList<string> All = [Default, Messages, Grades, Courses, CampusVirtual, ActivityReminders];

    /// <summary>The channels this API knows among those an app listed, once each, in a fixed order. A newer app may list more:
    /// they mean nothing here, so they aren't kept (which also bounds what a request can store).</summary>
    public static List<string> Known(IEnumerable<string?>? listed)
    {
        var ids = listed?.ToHashSet() ?? [];
        return [.. All.Where(ids.Contains)];
    }
}
