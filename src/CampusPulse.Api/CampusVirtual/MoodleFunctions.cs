using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The Moodle web service functions the API may call with a student's token (CampusPulse-ro/api#86), moved unchanged
/// from mobile's <c>src/campusVirtual/client.ts</c>. The token is full access to the student's Campus Virtual account,
/// so every call goes through one of two explicit lists, checked at the moment of the call (<see cref="MoodleClient"/>):
/// <list type="bullet">
/// <item><see cref="Read"/>: read freely; they change nothing on Campus Virtual;</item>
/// <item><see cref="Write"/>: each runs only from an explicit request of the student, after the API has checked, from a
/// fresh read, that Moodle allows it and that the input fits the activity's rules; Moodle's answer is checked
/// (<c>exception</c>, <c>status: false</c> and any warning are failures) and the data read again.</item>
/// </list>
/// Never add, to either list (<see cref="Never"/> also refuses them at the call):
/// <list type="bullet">
/// <item><c>tool_mobile_call_external_functions</c>: it calls other functions, bypassing both lists;</item>
/// <item><c>tool_mobile_get_autologin_key</c>: it turns the token into a logged-in browser session;</item>
/// <item>anything that changes the account, password, profile, preferences or privacy data;</item>
/// <item>any <c>*_view_*</c> function: they look harmless but record views and activity completion.</item>
/// </list>
/// A later PR adds the reads for courses, files, quizzes, forums and messages after an audit; each goes on
/// <see cref="Read"/> with its reason.
/// </summary>
public static partial class MoodleFunctions
{
    public const string SiteInfo = "core_webservice_get_site_info";
    public const string ActionEvents = "core_calendar_get_action_events_by_timesort";
    public const string CompletionStatus = "core_completion_get_activities_completion_status";
    public const string Assignments = "mod_assign_get_assignments";
    public const string SubmissionStatus = "mod_assign_get_submission_status";

    /// <summary>Only to read the student's own record: the email, so a token is kept only for the linked UPT account
    /// (exactly, not by its username), and the cohort code (<c>institution</c>, <c>l_ac_ctien_2023</c>), the student's
    /// study year for the courses list. <see cref="MoodleClient"/> sends it only as <c>field=id</c> with one value, the
    /// token's own site user id. Anything else it could look up (another user, by email or username) is refused before
    /// it goes out.</summary>
    public const string OwnUser = "core_user_get_users_by_field";

    /// <summary>The courses the student is enrolled in, with their progress (the courses list).</summary>
    public const string UsersCourses = "core_enrol_get_users_courses";

    /// <summary>Courses by id: category name (the study year), contacts (the teaching staff), image, summary.</summary>
    public const string CoursesByField = "core_course_get_courses_by_field";

    /// <summary>A course's sections and activities with their files (the course page, an activity's files).</summary>
    public const string CourseContents = "core_course_get_contents";

    /// <summary>An activity by its course module id: which course and module it is.</summary>
    public const string CourseModule = "core_course_get_course_module";

    /// <summary>The course staff's messaging state: can message, contacts only, online, photo.</summary>
    public const string MemberInfo = "core_message_get_member_info";

    /// <summary>The student's own grades in a course (raw values, ranges, feedback).</summary>
    public const string GradeItems = "gradereport_user_get_grade_items";

    /// <summary>A course's grade items with their category names (the headings of the grades view).</summary>
    public const string GradeItemCategories = "core_grades_get_gradeitems";

    /// <summary>A page activity's content (pages are HTML the course page opens in place).</summary>
    public const string Pages = "mod_page_get_pages_by_courses";

    /// <summary>Not a web service function: a file's bytes from <c>/webservice/pluginfile.php</c>, with the token. Named
    /// so the usage log and the lists cover it.</summary>
    public const string FileDownload = "webservice_pluginfile";

    /// <summary>Reserves an empty draft area id for an upload or an online text; stores nothing.</summary>
    public const string UnusedDraftItemId = "core_files_get_unused_draft_itemid";

    public const string UpdateCompletionManually = "core_completion_update_activity_completion_status_manually";
    public const string SaveSubmission = "mod_assign_save_submission";
    public const string SubmitForGrading = "mod_assign_submit_for_grading";

    /// <summary>Not a web service function: Moodle's draft-area upload endpoint (<c>/webservice/upload.php</c>), named
    /// so the usage log and the lists cover it too. It only fills the student's private draft area; nothing is
    /// submitted until <see cref="SaveSubmission"/>.</summary>
    public const string DraftUpload = "webservice_upload_draft";

    public static readonly IReadOnlySet<string> Read = new HashSet<string>(StringComparer.Ordinal)
    {
        SiteInfo,
        ActionEvents,
        CompletionStatus,
        Assignments,
        SubmissionStatus,
        UnusedDraftItemId,
        OwnUser,
        UsersCourses,
        CoursesByField,
        CourseContents,
        CourseModule,
        MemberInfo,
        GradeItems,
        GradeItemCategories,
        Pages,
        FileDownload,
    };

    public static readonly IReadOnlySet<string> Write = new HashSet<string>(StringComparer.Ordinal)
    {
        UpdateCompletionManually,
        SaveSubmission,
        SubmitForGrading,
        DraftUpload,
    };

    /// <summary>True for a function that must never be called, whatever list it ends up on: a mistake in a list must
    /// not open these.</summary>
    public static bool IsNever(string function) => Never().IsMatch(function);

    [GeneratedRegex(@"^(tool_mobile_call_external_functions|tool_mobile_get_autologin_key|core_auth_|auth_|core_user_(update|set|add|agree|remove|delete)|tool_dataprivacy_|tool_policy_)|_view_")]
    private static partial Regex Never();
}
