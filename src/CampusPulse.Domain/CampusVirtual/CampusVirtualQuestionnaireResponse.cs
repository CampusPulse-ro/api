namespace CampusPulse.Domain.CampusVirtual;

/// <summary>What is known of a student's latest response to a questionnaire.</summary>
public enum QuestionnaireResponseState
{
    /// <summary>Begun and not sent.</summary>
    Begun,

    /// <summary>Being sent by CampusPulse: it stays so when Campus Virtual never said what became of it.</summary>
    Sending,

    /// <summary>Sent: seen on Campus Virtual, or answered so to CampusPulse's own submission.</summary>
    Sent,
}

/// <summary>
/// What CampusPulse last saw or did of a student's latest response to a questionnaire (CampusPulse-ro/api#201). Campus Virtual lists a
/// response that was begun among the sent ones and, once the questionnaire has closed, says nowhere which it is; this is how the
/// student is told. Never an answer: the activity, Moodle's id of the response, its state and when. Under the Campus Virtual connection
/// (disconnecting drops it), at most <see cref="Keep"/> after its last change.
/// </summary>
public sealed class CampusVirtualQuestionnaireResponse
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(365);

    private CampusVirtualQuestionnaireResponse()
    {
    }

    public Guid UserId { get; private set; }

    /// <summary>The questionnaire's course module.</summary>
    public long Cmid { get; private set; }

    /// <summary>Moodle's id of the response; 0 when it didn't say (one sent at once, in a questionnaire students can't read back).</summary>
    public long ResponseId { get; private set; }

    public QuestionnaireResponseState State { get; private set; }

    /// <summary>When it was seen or made so.</summary>
    public DateTimeOffset At { get; private set; }
}
