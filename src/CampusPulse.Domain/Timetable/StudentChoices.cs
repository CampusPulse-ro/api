namespace CampusPulse.Domain.Timetable;

/// <summary>
/// A student's timetable settings: the study group they're in. Deleted with the account (cascade
/// from <c>users</c>); if the group disappears in a later import, <see cref="StudyGroupId"/> becomes
/// null and the app asks them to pick again.
/// </summary>
public sealed class StudentSettings
{
    private StudentSettings()
    {
    }

    public StudentSettings(Guid userId, DateTimeOffset now)
    {
        UserId = userId;
        UpdatedAt = now;
    }

    public Guid UserId { get; private set; }

    public Guid? StudyGroupId { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void SetStudyGroup(Guid? studyGroupId, DateTimeOffset now)
    {
        StudyGroupId = studyGroupId;
        UpdatedAt = now;
    }
}

/// <summary>
/// A subject the student takes by choice (an <see cref="SubjectChoice.Optional"/> one), or one whose
/// time they pick (<see cref="SubjectChoice.PickSlot"/>), with the offered slot they picked, if any.
/// Deleted with the account; deleted with the subject; the pick becomes null when the offer goes.
/// </summary>
public sealed class StudentSubject
{
    private StudentSubject()
    {
    }

    public StudentSubject(Guid userId, Guid subjectId, DateTimeOffset now)
    {
        UserId = userId;
        SubjectId = subjectId;
        UpdatedAt = now;
    }

    public Guid UserId { get; private set; }

    public Guid SubjectId { get; private set; }

    public Guid? OfferedSlotId { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When an import took the picked time away, because the faculty moved the class (CampusPulse-ro/api#247): the student is asked
    /// for a new one. Null while they have it, never had one, or chose since, also without a time.</summary>
    public DateTimeOffset? TimeTakenAt { get; private set; }

    public void Pick(Guid? offeredSlotId, DateTimeOffset now)
    {
        OfferedSlotId = offeredSlotId;
        UpdatedAt = now;
        TimeTakenAt = null;
    }
}

/// <summary>
/// What a student settled for one semester: their group in it, picked before it began (null: it is the one in the place of
/// <see cref="StudentSettings.StudyGroupId"/>), and when they answered its subjects step (null: not yet), with subjects or with none.
/// Every semester has subjects of its own, so its optional ones and lab times are asked for once each semester (CampusPulse-ro/api#187).
/// Deleted with the account and with the semester; the group becomes null if its row is ever deleted.
/// </summary>
public sealed class StudentSemester
{
    private StudentSemester()
    {
    }

    public StudentSemester(Guid userId, Guid semesterId, DateTimeOffset now)
    {
        UserId = userId;
        SemesterId = semesterId;
        UpdatedAt = now;
    }

    public Guid UserId { get; private set; }

    public Guid SemesterId { get; private set; }

    public Guid? StudyGroupId { get; private set; }

    public DateTimeOffset? SubjectsAnsweredAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void SetStudyGroup(Guid? studyGroupId, DateTimeOffset now)
    {
        StudyGroupId = studyGroupId;
        UpdatedAt = now;
    }

    /// <summary>The first answer counts: from then on they aren't asked again.</summary>
    public void AnswerSubjects(DateTimeOffset now) => SubjectsAnsweredAt ??= now;
}
