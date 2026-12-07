namespace CampusPulse.Domain.CampusVirtual;

/// <summary>
/// What CampusPulse keeps about one Campus Virtual course of one student (CampusPulse-ro/api#86): its names, when the
/// student was seen in it, their re-tags of its sections and last visit, and snapshots of its structure and their grades.
/// The snapshots are kept while the student has access and frozen as <b>history</b> when Campus Virtual stops giving it
/// (UPT unenrols past years in the autumn), until the student deletes them. Deleted with the account. Never file bytes,
/// tokens or post bodies: names, dates, file metadata and label text only.
/// </summary>
public sealed class CampusVirtualCourse
{
    public const int ShortNameMaxLength = 255;
    public const int FullNameMaxLength = 512;
    public const int CategoryMaxLength = 255;

    private CampusVirtualCourse()
    {
    }

    public CampusVirtualCourse(Guid userId, long courseId, DateTimeOffset now)
    {
        UserId = userId;
        CourseId = courseId;
        FirstSeenAt = now;
        LastSeenAt = now;
    }

    public Guid UserId { get; private set; }

    /// <summary>Campus Virtual's course id.</summary>
    public long CourseId { get; private set; }

    public string ShortName { get; private set; } = "";

    public string FullName { get; private set; } = "";

    public string? CategoryName { get; private set; }

    public DateTimeOffset? StartDate { get; private set; }

    public DateTimeOffset FirstSeenAt { get; private set; }

    /// <summary>When Campus Virtual last listed the student in it.</summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    /// <summary>When Campus Virtual stopped giving the student access (no longer listed, or "No access rights"); null
    /// while it does. From then on the snapshots are history.</summary>
    public DateTimeOffset? AccessLostAt { get; private set; }

    /// <summary>When the student last left the course page: "new since your last visit" counts from here.</summary>
    public DateTimeOffset? LastVisitAt { get; private set; }

    /// <summary>The student's re-tags, JSON <c>{ "&lt;sectionId&gt;": "lab" }</c>; null when none.</summary>
    public string? SectionParts { get; private set; }

    /// <summary>The structure snapshot (JSON, CampusPulse's own shape) and when it was taken.</summary>
    public string? Structure { get; private set; }

    public DateTimeOffset? StructureAt { get; private set; }

    /// <summary>The grades snapshot (JSON, CampusPulse's own shape) and when it was taken.</summary>
    public string? Grades { get; private set; }

    public DateTimeOffset? GradesAt { get; private set; }

    /// <summary>Campus Virtual listed the student in this course now.</summary>
    public void Listed(string shortName, string fullName, string? categoryName, DateTimeOffset? startDate, DateTimeOffset now)
    {
        ShortName = Clamp(shortName, ShortNameMaxLength);
        FullName = Clamp(fullName, FullNameMaxLength);
        CategoryName = categoryName is null ? null : Clamp(categoryName, CategoryMaxLength);
        StartDate = startDate;
        LastSeenAt = now;
        AccessLostAt = null;
    }

    /// <summary>Campus Virtual no longer gives access: the snapshots stay as they were (history).</summary>
    public void AccessLost(DateTimeOffset now) => AccessLostAt ??= now;

    public void Visited(DateTimeOffset now) => LastVisitAt = now;

    /// <summary>The course's assignments, and how many the student handed in (submitted for grading); null until the
    /// poller counted them.</summary>
    public int? AssignmentsTotal { get; private set; }

    public int? AssignmentsHandedIn { get; private set; }

    /// <summary>The course's quizzes (graded ones), and how many the student finished an attempt of.</summary>
    public int? QuizzesTotal { get; private set; }

    public int? QuizzesAttempted { get; private set; }

    /// <summary>When the assignments were last counted; null to count them at the next poll (after a save).</summary>
    public DateTimeOffset? CountedAt { get; private set; }

    public void AssignmentsCounted(int total, int handedIn, DateTimeOffset now) =>
        (AssignmentsTotal, AssignmentsHandedIn, CountedAt) = (total, handedIn, now);

    public void QuizzesCounted(int total, int attempted) => (QuizzesTotal, QuizzesAttempted) = (total, attempted);

    public void Retag(string? sectionParts) => SectionParts = sectionParts;

    public void StructureTaken(string structure, DateTimeOffset now)
    {
        Structure = structure;
        StructureAt = now;
        AccessLostAt = null;
    }

    public void GradesTaken(string grades, DateTimeOffset now)
    {
        Grades = grades;
        GradesAt = now;
    }

    /// <summary>What history keeps of the course is deleted (the student asked); the row stays while it is enrolled.</summary>
    public void ForgetHistory()
    {
        Structure = null;
        StructureAt = null;
        Grades = null;
        GradesAt = null;
    }

    private static string Clamp(string value, int max)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}

/// <summary>
/// A Campus Virtual file a student's own course contents (or an activity, or a person's photo) listed, so the API serves
/// it to that student only (CampusPulse-ro/api#86). <see cref="Id"/> is the opaque file id clients use: derived from the
/// student and the file's Campus Virtual URL, so the same file keeps its id. The URL never carries the token.
/// </summary>
public sealed class CampusVirtualFile
{
    public const int FileNameMaxLength = 512;
    public const int MimeTypeMaxLength = 255;

    private CampusVirtualFile()
    {
    }

    public CampusVirtualFile(Guid id, Guid userId, long? courseId, string url, string fileName, string? mimeType, long? size,
        DateTimeOffset? modifiedAt, DateTimeOffset now)
    {
        Id = id;
        UserId = userId;
        CourseId = courseId;
        Url = url;
        FileName = fileName;
        MimeType = mimeType;
        Size = size;
        ModifiedAt = modifiedAt;
        ListedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public long? CourseId { get; private set; }

    /// <summary>The file's Campus Virtual URL (<c>/webservice/pluginfile.php/…</c>), without any token.</summary>
    public string Url { get; private set; } = "";

    public string FileName { get; private set; } = "";

    public string? MimeType { get; private set; }

    public long? Size { get; private set; }

    public DateTimeOffset? ModifiedAt { get; private set; }

    /// <summary>When a listing last named it.</summary>
    public DateTimeOffset ListedAt { get; private set; }
}

/// <summary>
/// When a student last opened a Campus Virtual forum discussion in CampusPulse (CampusPulse-ro/api#86): what marks its
/// posts "new" when Moodle doesn't track the forum's read posts for them (its default; when it does, Moodle's own
/// unread state is used, and opening marks it read there too). Deleted with the account. Ids and a time only.
/// </summary>
public sealed class CampusVirtualDiscussionRead
{
    private CampusVirtualDiscussionRead()
    {
    }

    public CampusVirtualDiscussionRead(Guid userId, long discussionId, DateTimeOffset readAt)
    {
        UserId = userId;
        DiscussionId = discussionId;
        ReadAt = readAt;
    }

    public Guid UserId { get; private set; }

    /// <summary>Campus Virtual's discussion id.</summary>
    public long DiscussionId { get; private set; }

    public DateTimeOffset ReadAt { get; private set; }

    public void Read(DateTimeOffset now) => ReadAt = now > ReadAt ? now : ReadAt;
}
