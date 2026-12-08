namespace CampusPulse.Domain.CampusVirtual;

/// <summary>What a watch waits for: a quiz opening (a notice 10 minutes before and one when it opens), or a sign-up (a
/// choice or group choice, the lab slots) opening.</summary>
public enum CampusVirtualWatchKind
{
    QuizOpens,
    SignupOpens,
}

/// <summary>
/// A student's "Remind me" for an activity that hasn't opened yet (CampusPulse-ro/api#99, UX spec 09 §9.1): the poller
/// re-reads it when it is due and notifies the student once per event (<see cref="SoonAt"/>, <see cref="NotifiedAt"/>),
/// following a moved opening (<see cref="OpensAt"/> is the last one read). The names are Campus Virtual's, for the notice.
/// Under the student's Campus Virtual connection: disconnecting drops it.
/// </summary>
public sealed class CampusVirtualWatch
{
    public const int NameMaxLength = 255;

    private CampusVirtualWatch()
    {
    }

    public CampusVirtualWatch(Guid userId, CampusVirtualWatchKind kind, long cmid, long courseId, string courseName, string name,
        DateTimeOffset opensAt, DateTimeOffset? closesAt, DateTimeOffset now)
    {
        UserId = userId;
        Kind = kind;
        Cmid = cmid;
        CourseId = courseId;
        CourseName = Cut(courseName);
        Name = Cut(name);
        OpensAt = opensAt;
        ClosesAt = closesAt;
        CreatedAt = now;
        CheckedAt = now;
    }

    public Guid UserId { get; private set; }

    public CampusVirtualWatchKind Kind { get; private set; }

    public long Cmid { get; private set; }

    public long CourseId { get; private set; }

    public string CourseName { get; private set; } = "";

    public string Name { get; private set; } = "";

    /// <summary>When it opens, as last read.</summary>
    public DateTimeOffset OpensAt { get; private set; }

    public DateTimeOffset? ClosesAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When Campus Virtual was last read for it.</summary>
    public DateTimeOffset CheckedAt { get; private set; }

    /// <summary>A quiz's "opens in 10 minutes" notice, when it went (for the current opening time).</summary>
    public DateTimeOffset? SoonAt { get; private set; }

    /// <summary>The "it's open" notice, when it went: the watch is done.</summary>
    public DateTimeOffset? NotifiedAt { get; private set; }

    /// <summary>What a fresh read says. A moved opening starts over: its "soon" notice goes again for the new time.</summary>
    public void Read(string name, DateTimeOffset opensAt, DateTimeOffset? closesAt, DateTimeOffset now)
    {
        if (opensAt != OpensAt)
        {
            SoonAt = null;
        }

        (Name, OpensAt, ClosesAt, CheckedAt) = (Cut(name), opensAt, closesAt, now);
    }

    public void Checked(DateTimeOffset now) => CheckedAt = now;

    public void Soon(DateTimeOffset now) => (SoonAt, CheckedAt) = (now, now);

    public void Notified(DateTimeOffset now) => (NotifiedAt, CheckedAt) = (now, now);

    private static string Cut(string text) => text.Length <= NameMaxLength ? text : string.Concat(text.AsSpan(0, NameMaxLength - 1), "…");
}
