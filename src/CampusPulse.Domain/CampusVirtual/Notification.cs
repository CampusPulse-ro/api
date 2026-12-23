namespace CampusPulse.Domain.CampusVirtual;

/// <summary>What a notification is about.</summary>
public enum NotificationKind
{
    /// <summary>A new Campus Virtual message.</summary>
    Message,

    /// <summary>A new or changed grade.</summary>
    Grade,

    /// <summary>A new announcement (a course's news forum).</summary>
    Announcement,

    /// <summary>One of Campus Virtual's own notifications (a submission receipt, a forum post, an enrolment…).</summary>
    CampusVirtual,

    /// <summary>A watched quiz opens in a few minutes, or is open (the student's "Remind me", api#99).</summary>
    QuizOpens,

    /// <summary>A watched sign-up (lab slots, a choice) is open (the student's "Remind me", api#99).</summary>
    SignupOpens,
}

/// <summary>
/// One item of a student's notifications inbox (CampusPulse-ro/api#86, UX spec 09): what the poller found on Campus
/// Virtual, kept 90 days. Who and where only: never a message's text or a post's body (a push carries those, but they
/// aren't stored). <see cref="SourceKey"/> makes it once per thing found (a message, a grade value, a discussion, one of
/// Campus Virtual's notifications); <see cref="Target"/> says what it opens (<c>conversation:7</c>, <c>grades:3</c>,
/// <c>discussion:13</c>, or a Campus Virtual address). Deleted with the account.
/// </summary>
public sealed class Notification
{
    public const int SourceKeyMaxLength = 200;
    public const int TitleMaxLength = 255;
    public const int BodyMaxLength = 500;
    public const int TargetMaxLength = 500;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(90);

    private Notification()
    {
    }

    public Notification(Guid userId, NotificationKind kind, string sourceKey, long? courseId, string title, string body, string? target,
        DateTimeOffset createdAt)
    {
        Id = Guid.CreateVersion7(createdAt);
        UserId = userId;
        Kind = kind;
        SourceKey = Cut(sourceKey, SourceKeyMaxLength);
        CourseId = courseId;
        Title = Cut(title, TitleMaxLength);
        Body = Cut(body, BodyMaxLength);
        Target = target is { Length: <= TargetMaxLength } ? target : null; // a cut address would lead nowhere
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public NotificationKind Kind { get; private set; }

    public string SourceKey { get; private set; } = "";

    public long? CourseId { get; private set; }

    public string Title { get; private set; } = "";

    public string Body { get; private set; } = "";

    public string? Target { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    public void Read(DateTimeOffset now) => ReadAt ??= now;

    private static string Cut(string text, int max) => text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 1), "…");
}

/// <summary>Which kinds reach the student's phones as push notifications (all, by default); the inbox has every kind.</summary>
public sealed class NotificationSettings
{
    private NotificationSettings()
    {
    }

    public NotificationSettings(Guid userId) => UserId = userId;

    public Guid UserId { get; private set; }

    public bool Messages { get; private set; } = true;

    public bool Grades { get; private set; } = true;

    public bool Announcements { get; private set; } = true;

    public bool CampusVirtual { get; private set; } = true;

    /// <summary>The openings the student asked to be reminded of (watched quizzes and sign-ups).</summary>
    public bool Reminders { get; private set; } = true;

    public bool PushesAny => Messages || Grades || Announcements || CampusVirtual || Reminders;

    public bool Pushes(NotificationKind kind) => kind switch
    {
        NotificationKind.Message => Messages,
        NotificationKind.Grade => Grades,
        NotificationKind.Announcement => Announcements,
        NotificationKind.QuizOpens or NotificationKind.SignupOpens => Reminders,
        _ => CampusVirtual,
    };

    /// <summary>Sets every kind; <paramref name="reminders"/> null keeps it (a client that doesn't know it yet).</summary>
    public void Set(bool messages, bool grades, bool announcements, bool campusVirtual, bool? reminders = null) =>
        (Messages, Grades, Announcements, CampusVirtual, Reminders) = (messages, grades, announcements, campusVirtual, reminders ?? Reminders);
}

/// <summary>
/// Where the poller stands for one student (CampusPulse-ro/api#86): when the student last used the app
/// (<see cref="ActiveAt"/>: polled more often while active), when each check last ran, and what it had seen (the newest
/// message time, Campus Virtual's newest notification id, the newest announcement time; the unread message count for the
/// badge). Deleted with the account.
/// </summary>
public sealed class CampusVirtualPollState
{
    private CampusVirtualPollState()
    {
    }

    public CampusVirtualPollState(Guid userId) => UserId = userId;

    public Guid UserId { get; private set; }

    public DateTimeOffset? ActiveAt { get; set; }

    public DateTimeOffset? MessagesAt { get; set; }

    public DateTimeOffset? PopupsAt { get; set; }

    public DateTimeOffset? AnnouncementsAt { get; set; }

    public DateTimeOffset? GradesAt { get; set; }

    public DateTimeOffset? CountsAt { get; set; }

    /// <summary>When the student's upcoming quizzes were last looked for (api#101).</summary>
    public DateTimeOffset? QuizzesAt { get; set; }

    /// <summary>Messages and announcements up to this time were seen: newer ones notify.</summary>
    public DateTimeOffset? MessagesSeenUntil { get; set; }

    public DateTimeOffset? AnnouncementsSeenUntil { get; set; }

    /// <summary>Campus Virtual's notifications up to this id were seen.</summary>
    public long? PopupsSeenUntil { get; set; }

    /// <summary>Unread conversations at the last poll (the Messages badge).</summary>
    public int UnreadMessages { get; set; }

    /// <summary>The next grades check should run at once (Campus Virtual said a grade came).</summary>
    public bool GradesSoon { get; set; }
}
