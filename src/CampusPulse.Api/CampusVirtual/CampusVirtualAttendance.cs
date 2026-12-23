using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>An attendance activity without opening it on Campus Virtual: its name, the student's grade for it when the course
/// grades attendance (the gradebook's numbers), and <see cref="CvUrl"/>. Its sessions come from
/// <c>POST …/attendance/{cmid}/sessions</c> only (opening it may record a status).</summary>
public sealed record CampusVirtualAttendanceActivity(long Cmid, long CourseId, string Name, CampusVirtualGradeValue? Grade, string CvUrl);

/// <summary>The attendance opened: the sessions around now with their statuses and how to mark the ones that may be marked,
/// the summary, Moodle's notices, and <see cref="RecordedWhileOpening"/>: opening it made Campus Virtual record a status on
/// its own (a session set to assign one on opening).</summary>
public sealed record CampusVirtualAttendanceSessions(long Cmid, IReadOnlyList<CampusVirtualAttendanceSession> Sessions,
    CampusVirtualAttendanceSummary Summary, IReadOnlyList<CampusVirtualAttendanceNotice> Notices, bool RecordedWhileOpening);

/// <summary>An attendance activity found for the student.</summary>
public sealed record AttendanceRef(long Cmid, long CourseId, long Instance, string Name);

/// <summary>
/// Attendance (mod_attendance) through the API (CampusPulse-ro/api#103). Its web service functions aren't in the mobile
/// service, so like the official app the API uses its mobile screens (<see cref="MobileContent"/>), and those set its limits
/// (measured on the lab with UPT's plugin version):
/// <list type="bullet">
/// <item>the view lists only the sessions from a few hours ago to a day ahead, plus a summary: no session history, no
/// session's description;</item>
/// <item><b>opening the view is a write</b>: for a session in progress the teacher set to assign a status on opening (without
/// a password), Moodle records it then, updates the grade, and fails the call (the plugin's event lacks its session). The
/// API opens it only on the student's request with <c>confirm</c>, and reads it again after that failure
/// (<see cref="CampusVirtualAttendanceSessions.RecordedWhileOpening"/>);</item>
/// <item>a mark is recorded with the caller's network address: through the API, CampusPulse's server's. A session limited to the
/// campus network can't be marked from here, and one that refuses a second student from the same address takes only the
/// first CampusPulse student's mark; Moodle refuses those itself.</item>
/// </list>
/// A mark is sent only after a fresh open shows the session may be marked, its form offers the chosen status, and its
/// password, when it asks for one, is given; Moodle's answer must show the session marked.
/// </summary>
public sealed class CampusVirtualAttendance(MoodleClient moodle, IOptions<CampusVirtualOptions> options)
{
    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
        "invalidrecordunknown",
    };

    public string CvUrl(long cmid) => $"{options.Value.BaseUrl.TrimEnd('/')}/mod/attendance/view.php?id={cmid}";

    public async Task<AttendanceRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        JsonElement? cm;
        try
        {
            cm = MoodleJson.Object(await moodle.ReadAsync(open.Session, MoodleFunctions.CourseModule, new MoodleParams().Add("cmid", cmid),
                cancellationToken), "cm");
        }
        catch (MoodleErrorException e) when (NotFoundCodes.Contains(e.ErrorCode))
        {
            throw new CampusVirtualNotFoundException();
        }

        return cm is { } module && MoodleJson.String(module, "modname") == "attendance" && MoodleJson.Number(module, "course") is { } courseId
            && MoodleJson.Number(module, "instance") is { } instance
            ? new AttendanceRef(cmid, courseId, instance, MoodleText.Formatted(MoodleJson.String(module, "name") ?? ""))
            : throw new CampusVirtualNotFoundException();
    }

    /// <summary>The activity and the student's attendance grade, from the gradebook: nothing on Campus Virtual is opened.</summary>
    public async Task<CampusVirtualAttendanceActivity> AttendanceAsync(OpenConnection open, AttendanceRef a, CancellationToken cancellationToken)
    {
        CampusVirtualGradeValue? grade = null;
        try
        {
            var report = await moodle.ReadAsync(open.Session, MoodleFunctions.GradeItems,
                new MoodleParams().Add("courseid", a.CourseId).Add("userid", open.Row.MoodleUserId), cancellationToken);
            grade = MoodleJson.Array(MoodleJson.Array(report, "usergrades").FirstOrDefault(), "gradeitems")
                .Where(i => MoodleJson.String(i, "itemmodule") == "attendance" && MoodleJson.Number(i, "iteminstance") == a.Instance
                    && MoodleJson.Bool(i, "gradeishidden") != true)
                .Select(Grades.ValueOf).Cast<CampusVirtualGradeValue?>().FirstOrDefault();
        }
        catch (MoodleErrorException)
        {
            // A course that shows students no grades: the activity without one.
        }

        return new CampusVirtualAttendanceActivity(a.Cmid, a.CourseId, a.Name, grade, CvUrl(a.Cmid));
    }

    /// <summary>Opens the attendance (a write: see the class) and reads each markable session's form.</summary>
    public async Task<CampusVirtualAttendanceSessions> OpenAsync(OpenConnection open, AttendanceRef a, CancellationToken cancellationToken)
    {
        var (view, recorded) = await ViewAsync(open, a, cancellationToken);
        return await WithFormsAsync(open, a, view, recorded, cancellationToken);
    }

    /// <summary>Marks the student in session <paramref name="sessionId"/> with <paramref name="statusId"/>; answers the
    /// attendance as Moodle shows it after.</summary>
    public async Task<CampusVirtualAttendanceSessions> MarkAsync(OpenConnection open, AttendanceRef a, long sessionId, long statusId, string? password,
        CancellationToken cancellationToken)
    {
        var (view, recorded) = await ViewAsync(open, a, cancellationToken);
        var index = view.Sessions.ToList().FindIndex(s => s.Id == sessionId);
        if (index < 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "Campus Virtual doesn't offer marking this session now (it is marked already, or not open for marking)."));
        }

        var form = await FormAsync(open, a, sessionId, cancellationToken);
        if (form.Statuses.Count == 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "This session offers no status to mark now (it is closed, or limited to the campus network or one device per address)."));
        }

        var problems = new List<CampusVirtualInputProblem>();
        if (form.Statuses.All(s => s.Id != statusId))
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Option, Name: "statusId"));
        }

        var given = string.IsNullOrEmpty(password) ? null : password;
        if (form.PasswordRequired && given is null)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Password));
        }
        else if (given is { Length: > MobileContent.MaxPasswordChars })
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "password", Max: MobileContent.MaxPasswordChars));
        }

        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        var answer = AttendanceViews.ParseView(Html(await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.AttendanceMark(a.Cmid, a.CourseId, sessionId, statusId, form.PasswordRequired ? given : null), cancellationToken)));
        // Moodle answers the view again: the session (in the same place: the same sessions, by time) shows its status now.
        var after = index < answer.Sessions.Count && answer.Sessions.Count == view.Sessions.Count ? answer.Sessions[index] : null;
        if (after is not { Status: not null, Id: null })
        {
            throw new MoodleWriteRefusedException([.. answer.Notices.Select(Describe).DefaultIfEmpty(
                "Campus Virtual didn't record it: the password may be wrong, or the status is no longer offered.")]);
        }

        return await WithFormsAsync(open, a, answer, recorded, cancellationToken);
    }

    /// <summary>The view, and whether opening it recorded a status (Moodle failed with its coding error after recording one:
    /// the view read again shows it).</summary>
    private async Task<(AttendanceViewForm View, bool Recorded)> ViewAsync(OpenConnection open, AttendanceRef a, CancellationToken cancellationToken)
    {
        var recorded = false;
        JsonElement body;
        try
        {
            body = await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent, MobileContent.AttendanceView(a.Cmid, a.CourseId), cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode == "codingerror")
        {
            recorded = true;
            body = await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent, MobileContent.AttendanceView(a.Cmid, a.CourseId), cancellationToken);
        }

        open.Session.Writing.Clear(); // opening the view may record a status by itself; the student's own mark is what counts
        return (Parsed(() => AttendanceViews.ParseView(Html(body))), recorded);
    }

    private async Task<CampusVirtualAttendanceMarking> FormAsync(OpenConnection open, AttendanceRef a, long sessionId, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent, MobileContent.AttendanceForm(a.Cmid, a.CourseId, sessionId),
            cancellationToken);
        return Parsed(() => AttendanceViews.ParseForm(Html(body)));
    }

    private async Task<CampusVirtualAttendanceSessions> WithFormsAsync(OpenConnection open, AttendanceRef a, AttendanceViewForm view, bool recorded,
        CancellationToken cancellationToken)
    {
        var sessions = new List<CampusVirtualAttendanceSession>();
        foreach (var session in view.Sessions)
        {
            sessions.Add(session.Id is { } id ? session with { Marking = await FormAsync(open, a, id, cancellationToken) } : session);
        }

        return new CampusVirtualAttendanceSessions(a.Cmid, sessions, view.Summary, view.Notices, recorded);
    }

    private static string Html(JsonElement body) => AttendanceViews.Html(body);

    private static T Parsed<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (AttendanceFormatException)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.AttendanceUnsupported());
        }
    }

    private static string Describe(CampusVirtualAttendanceNotice notice) => notice switch
    {
        CampusVirtualAttendanceNotice.PasswordWrong => "The session's password isn't right.",
        CampusVirtualAttendanceNotice.StatusUnavailable => "That status isn't offered any more: choose another.",
        CampusVirtualAttendanceNotice.NoStatus => "No status can be chosen now.",
        CampusVirtualAttendanceNotice.SharedAddress => "Someone already marked this session from the same address.",
        CampusVirtualAttendanceNotice.Network => "This session takes marks from the campus network only.",
        CampusVirtualAttendanceNotice.Closed => "Marking this session is closed.",
        _ => "Campus Virtual didn't record it (its reason isn't given: the password, the status, or the session's address rules).",
    };
}
