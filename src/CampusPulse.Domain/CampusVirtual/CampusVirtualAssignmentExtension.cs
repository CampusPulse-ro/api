namespace CampusPulse.Domain.CampusVirtual;

/// <summary>
/// An assignment's extension for one student, as the student's own read of the assignment last said it
/// (CampusPulse-ro/api#122): Moodle gives it only there (<c>mod_assign_get_submission_status</c>), never in a list, so the API
/// keeps it, with the assignment's due and cut-off dates at that time, and adds it to the lists. A later read without an
/// extension removes it; the lists drop it once the assignment's dates have changed (it may no longer hold); it hangs off the
/// student's Campus Virtual connection, so disconnecting removes it.
/// </summary>
public sealed class CampusVirtualAssignmentExtension
{
    private CampusVirtualAssignmentExtension()
    {
    }

    public CampusVirtualAssignmentExtension(Guid userId, long assignmentId, long cmid, long courseId, DateTimeOffset extensionDue,
        DateTimeOffset? dueAt, DateTimeOffset? cutoffAt, DateTimeOffset now)
    {
        UserId = userId;
        AssignmentId = assignmentId;
        Seen(cmid, courseId, extensionDue, dueAt, cutoffAt, now);
    }

    public Guid UserId { get; private set; }

    /// <summary>Moodle's id of the assignment.</summary>
    public long AssignmentId { get; private set; }

    /// <summary>Its course module (calendar events name it).</summary>
    public long Cmid { get; private set; }

    public long CourseId { get; private set; }

    /// <summary>Until when the student may still submit, whatever the assignment's due and cut-off dates.</summary>
    public DateTimeOffset ExtensionDue { get; private set; }

    /// <summary>The assignment's own due date when the extension was read.</summary>
    public DateTimeOffset? DueAt { get; private set; }

    /// <summary>The assignment's own cut-off date when the extension was read.</summary>
    public DateTimeOffset? CutoffAt { get; private set; }

    /// <summary>When the student's read last said it.</summary>
    public DateTimeOffset SeenAt { get; private set; }

    /// <summary>What a later read of the assignment said.</summary>
    public void Seen(long cmid, long courseId, DateTimeOffset extensionDue, DateTimeOffset? dueAt, DateTimeOffset? cutoffAt, DateTimeOffset now)
    {
        Cmid = cmid;
        CourseId = courseId;
        ExtensionDue = extensionDue;
        DueAt = dueAt;
        CutoffAt = cutoffAt;
        SeenAt = now;
    }

    /// <summary>Whether it was read for the assignment as it is now (the same due and cut-off dates).</summary>
    public bool Holds(DateTimeOffset? dueAt, DateTimeOffset? cutoffAt) => DueAt == dueAt && CutoffAt == cutoffAt;
}
