using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's attendance with every self-marking mode (C1, cmid 206), as recorded for its student-api2: Lab 4 marks
/// you on opening, Lab 5 (session 6) takes a password, Lab 6 (session 7) the campus network only; and the plain one (cmid 161,
/// session 2) (CampusPulse-ro/api#103).</summary>
public static class LabAttendance
{
    public const long Modes = 206;
    public const long Plain = 161;
    public const long Instance = 4;

    public static JsonNode Recorded(string label) => LabFixtures.Response("tool_mobile_get_content", label);

    public static string Html(string label) => AttendanceViews.Html(JsonSerializer.SerializeToElement(Recorded(label)));
}

/// <summary>A stand-in for the lab's attendance handler: the recorded answers, by method, arguments and what the calls so far
/// did (the session that marks on opening, the password session marked).</summary>
public sealed class AttendanceLab
{
    public bool AutoMarkPending { get; set; } = true;

    public bool PasswordSessionMarked { get; set; }

    public bool PlainMarked { get; set; }

    public Func<string, string>? Rewrite { get; set; }

    public List<(string Method, Dictionary<string, string> Args)> Sent { get; } = [];

    public AttendanceLab(FakeMoodle moodle)
    {
        moodle.Answers["core_course_get_course_module"] = fields => long.Parse(fields["cmid"]) switch
        {
            LabAttendance.Modes => Module(LabAttendance.Modes, LabAttendance.Instance, "Lab attendance (every self-marking mode)"),
            LabAttendance.Plain => Module(LabAttendance.Plain, 1, "Lab attendance"),
            777 => new JsonObject { ["cm"] = new JsonObject { ["id"] = 777, ["course"] = 3, ["instance"] = 1, ["modname"] = "quiz", ["name"] = "A quiz" } },
            _ => new JsonObject { ["exception"] = "dml_missing_record_exception", ["errorcode"] = "invalidrecord", ["message"] = "Not found" },
        };
        moodle.Answers["gradereport_user_get_grade_items"] = _ => new JsonObject
        {
            ["usergrades"] = new JsonArray(new JsonObject
            {
                ["courseid"] = 3,
                ["gradeitems"] = new JsonArray(
                    new JsonObject { ["id"] = 1, ["itemmodule"] = "assign", ["iteminstance"] = LabAttendance.Instance, ["graderaw"] = 9, ["grademin"] = 0, ["grademax"] = 10 },
                    new JsonObject { ["id"] = 2, ["itemmodule"] = "attendance", ["iteminstance"] = LabAttendance.Instance, ["graderaw"] = 7.5, ["grademin"] = 0, ["grademax"] = 10, ["gradeishidden"] = false }),
            }),
            ["warnings"] = new JsonArray(),
        };
        moodle.Answers["tool_mobile_get_content"] = Answer;
    }

    private static JsonObject Module(long cmid, long instance, string name) => new()
    {
        ["cm"] = new JsonObject { ["id"] = cmid, ["course"] = 3, ["instance"] = instance, ["modname"] = "attendance", ["name"] = name },
        ["warnings"] = new JsonArray(),
    };

    private JsonNode? Answer(IReadOnlyDictionary<string, string> fields)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; fields.TryGetValue($"args[{i}][name]", out var name); i++)
        {
            args[name] = fields[$"args[{i}][value]"];
        }

        Sent.Add((fields["method"], args));
        var plain = args["cmid"] == LabAttendance.Plain.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var label = (fields["method"], args.GetValueOrDefault("sessid")) switch
        {
            ("mobile_user_form", "6") => "attendance: form, password",
            ("mobile_user_form", "7") => "attendance: form, campus network only",
            ("mobile_user_form", _) => "attendance plain: form",
            (_, null) when plain => PlainMarked ? "attendance plain: mark" : "attendance plain: view",
            (_, null) when AutoMarkPending => AutoMarked(),
            (_, null) => PasswordSessionMarked ? "attendance: view, marked" : "attendance: view",
            (_, "6") when args.GetValueOrDefault("studentpass") == "lab-pass" => MarkedWithPassword(),
            (_, "6") => "attendance: mark, wrong password",
            _ => MarkedPlain(),
        };
        var answer = LabAttendance.Recorded(label);
        if (Rewrite is not null && answer["templates"] is not null)
        {
            answer["templates"]![0]!["html"] = Rewrite((string)answer["templates"]![0]!["html"]!);
        }

        return answer;
    }

    private string AutoMarked()
    {
        AutoMarkPending = false;
        return "attendance: view, a session that marks on opening";
    }

    private string MarkedWithPassword()
    {
        PasswordSessionMarked = true;
        return "attendance: mark";
    }

    private string MarkedPlain()
    {
        PlainMarked = true;
        return "attendance plain: mark";
    }
}

/// <summary>Reading the attendance plugin's app screens, on the lab's recorded answers.</summary>
public sealed class CampusVirtualAttendanceUnitTests
{
    [Fact]
    public void The_view_has_the_sessions_around_now_their_statuses_the_one_to_mark_and_the_summary()
    {
        var view = AttendanceViews.ParseView(LabAttendance.Html("attendance: view"));
        Assert.Equal([((long?)null, "Present"), (6, null), (null, null)], view.Sessions.Select(s => (s.Id, s.Status)));
        var session = view.Sessions[1];
        Assert.Equal("Tue 8 Dec 2026 4:34PM - 6:34PM", session.Time);
        Assert.Equal((new DateTimeOffset(2026, 12, 8, 14, 34, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 8, 16, 34, 0, TimeSpan.Zero)),
            (session.StartsAt!.Value, session.EndsAt!.Value));
        Assert.Null(session.Group);
        // The subnet message's language string is lost by the plugin's template (it keys it by number).
        Assert.Equal([CampusVirtualAttendanceNotice.Unexplained], view.Notices);
        Assert.Equal(new CampusVirtualAttendanceSummary(2, 3, 4, 75, 4, 37.5, 7, 8, 87.5), view.Summary);

        var marked = AttendanceViews.ParseView(LabAttendance.Html("attendance: view, marked"));
        Assert.Equal([((long?)null, "Present"), (null, "Present"), (null, null)], marked.Sessions.Select(s => (s.Id, s.Status)));
        Assert.Equal(new CampusVirtualAttendanceSummary(3, 5, 6, 83.3, 4, 62.5, 7, 8, 87.5), marked.Summary);

        var plain = AttendanceViews.ParseView(LabAttendance.Html("attendance plain: view"));
        Assert.Equal(2, Assert.Single(plain.Sessions).Id);
        Assert.Empty(plain.Notices);
    }

    [Fact]
    public void A_sessions_form_has_its_statuses_and_password_or_nothing_to_mark()
    {
        var password = AttendanceViews.ParseForm(LabAttendance.Html("attendance: form, password"));
        Assert.True(password.PasswordRequired);
        Assert.Equal([(9L, "Present"), (11L, "Late"), (12L, "Excused"), (10L, "Absent")], password.Statuses.Select(s => (s.Id, s.Name)));
        Assert.Empty(password.Notices);
        Assert.False(password.SomeHiddenByTime);

        var network = AttendanceViews.ParseForm(LabAttendance.Html("attendance: form, campus network only"));
        Assert.Empty(network.Statuses);
        Assert.Equal([CampusVirtualAttendanceNotice.Unexplained], network.Notices);

        var plain = AttendanceViews.ParseForm(LabAttendance.Html("attendance plain: form"));
        Assert.False(plain.PasswordRequired);
        Assert.Equal(4, plain.Statuses.Count);
    }

    [Theory]
    [InlineData("Tue 8 Dec 2026 4:34PM - 6:34PM", "2026-12-08T14:34:00Z", "2026-12-08T16:34:00Z")]
    [InlineData("mar 8 dec. 2026 16:34 - 18:34", "2026-12-08T14:34:00Z", "2026-12-08T16:34:00Z")]
    [InlineData("Wed 1 Jul 2026 11:00PM - 1:00AM", "2026-07-01T20:00:00Z", "2026-07-01T22:00:00Z")]
    public void A_sessions_time_is_read_in_romanian_time(string text, string starts, string ends)
    {
        var (s, e) = AttendanceViews.Times(text);
        Assert.Equal((DateTimeOffset.Parse(starts, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(ends, System.Globalization.CultureInfo.InvariantCulture)), (s!.Value, e!.Value));
    }

    [Fact]
    public void Times_and_pages_it_doesnt_know_are_not_guessed()
    {
        Assert.Equal((null, null), AttendanceViews.Times("next Tuesday"));
        Assert.Throws<AttendanceFormatException>(() => AttendanceViews.ParseView("<div class=\"something_else\"></div>"));
        Assert.Throws<AttendanceFormatException>(() => AttendanceViews.ParseForm(LabAttendance.Html("attendance: form, password")
            .Replace("value=\"9\"", "value=\"present\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void Each_attendance_use_goes_out_only_in_its_own_direction_and_nothing_else_does()
    {
        MobileContent.Check(MobileContent.AttendanceForm(206, 3, 6), write: false);
        foreach (var write in new[] { MobileContent.AttendanceView(206, 3), MobileContent.AttendanceMark(206, 3, 6, 9, "lab-pass"), MobileContent.AttendanceMark(161, 3, 2, 7, null) })
        {
            MobileContent.Check(write, write: true);
            Assert.Throws<InvalidOperationException>(() => MobileContent.Check(write, write: false)); // the view writes: never as a read
        }

        Assert.Throws<InvalidOperationException>(() => MobileContent.Check(MobileContent.AttendanceForm(206, 3, 6), write: true));
        static MoodleParams Of(string method, params (string Name, string Value)[] args)
        {
            var parameters = new MoodleParams().Add("component", "mod_attendance").Add("method", method);
            for (var i = 0; i < args.Length; i++)
            {
                parameters.Add($"args[{i}][name]", args[i].Name).Add($"args[{i}][value]", args[i].Value);
            }

            return parameters;
        }

        MoodleParams[] refused =
        [
            Of("mobile_view_activity", ("cmid", "206"), ("courseid", "3"), ("sessid", "6"), ("status", "9"), ("status123", "9")), // a teacher's form
            Of("mobile_view_activity", ("cmid", "206"), ("courseid", "3"), ("sessid", "6")), // a mark without its status
            Of("mobile_view_activity", ("cmid", "206"), ("courseid", "3"), ("userid", "4")),
            Of("mobile_view_activity", ("cmid", "206"), ("courseid", "3"), ("sessid", "6"), ("status", "9"), ("studentpass", new string('x', 256))),
            Of("mobile_view_activity", ("cmid", "206"), ("courseid", "3"), ("sessid", "6"), ("status", "present")),
            Of("mobile_user_form", ("cmid", "206"), ("courseid", "3"), ("sessid", "6")), // without the app version
            Of("mobile_user_form", ("cmid", "206"), ("courseid", "3"), ("sessid", "6"), ("appversioncode", "44000"), ("status", "9")),
            Of("mobile_teacher_form", ("cmid", "206"), ("courseid", "3"), ("sessid", "6"), ("appversioncode", "44000")),
        ];
        foreach (var call in refused)
        {
            Assert.Throws<InvalidOperationException>(() => MobileContent.Check(call, write: true));
            Assert.Throws<InvalidOperationException>(() => MobileContent.Check(call, write: false));
        }
    }
}

/// <summary>Attendance through the API, against the lab's recorded answers.</summary>
public sealed class CampusVirtualAttendanceTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Base = "/me/campus-virtual/attendance";

    private static (CampusVirtualApp App, AttendanceLab Lab) Lab(PostgresAppFactory factory)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        return (app, new AttendanceLab(app.Moodle));
    }

    private static Task<HttpResponseMessage> Post(CampusVirtualApp app, CampusVirtualApp.Student student, string path, object body) =>
        app.Accounts.Send(HttpMethod.Post, path, body, student.AccessToken);

    private static async Task<(HttpStatusCode, string?)> Problem(HttpResponseMessage response)
    {
        var (status, type, _) = await CampusVirtualApp.ProblemOf(response);
        return (status, type);
    }

    [PostgresFact]
    public async Task The_activity_comes_with_its_grade_without_opening_it()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        var attendance = await app.Read<CampusVirtualAttendanceActivity>(await app.Get(student, $"{Base}/{LabAttendance.Modes}"));
        Assert.Equal(("Lab attendance (every self-marking mode)", 7.5, 10.0), (attendance.Name, attendance.Grade!.Grade, attendance.Grade.Max));
        Assert.EndsWith("/mod/attendance/view.php?id=206", attendance.CvUrl, StringComparison.Ordinal);
        Assert.Empty(lab.Sent); // nothing opened: opening may record a status
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/777")).StatusCode); // a quiz
    }

    [PostgresFact]
    public async Task Opening_needs_its_confirmation_reports_a_status_recorded_on_opening_and_reads_the_forms_of_the_sessions_to_mark()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await Problem(await Post(app, student, $"{Base}/{LabAttendance.Modes}/sessions", new { })));
        Assert.Empty(lab.Sent);

        var opened = await app.Read<CampusVirtualAttendanceSessions>(await Post(app, student, $"{Base}/{LabAttendance.Modes}/sessions", new { confirm = true }));
        Assert.True(opened.RecordedWhileOpening); // Moodle failed after recording: read again
        Assert.Equal(2, lab.Sent.Count(s => s.Method == "mobile_view_activity"));
        Assert.Equal(["Present", null, null], opened.Sessions.Select(s => s.Status));
        var toMark = opened.Sessions[1];
        Assert.Equal((6L, true, 4), (toMark.Id!.Value, toMark.Marking!.PasswordRequired, toMark.Marking.Statuses.Count));
        Assert.Null(opened.Sessions[2].Marking); // limited to the campus network: no id, no form
        Assert.Equal(["6"], lab.Sent.Where(s => s.Method == "mobile_user_form").Select(s => s.Args["sessid"]));
        Assert.All(lab.Sent, s => Assert.False(s.Args.ContainsKey("userid")));

        // Opened again: nothing recorded this time.
        Assert.False((await app.Read<CampusVirtualAttendanceSessions>(await Post(app, student, $"{Base}/{LabAttendance.Modes}/sessions",
            new { confirm = true }))).RecordedWhileOpening);
    }

    [PostgresFact]
    public async Task A_mark_is_checked_against_a_fresh_open_and_its_form_and_moodles_answer_must_show_it()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        lab.AutoMarkPending = false;
        var student = await app.ConnectedStudent();
        var path = $"{Base}/{LabAttendance.Modes}/sessions/6";
        var marks = () => lab.Sent.Count(s => s.Method == "mobile_view_activity" && s.Args.ContainsKey("status"));

        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await Problem(await Post(app, student, path, new { statusId = 9, password = "lab-pass" })));
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Post(app, student, path, new { statusId = 99, confirm = true }));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal(["option", "password"], body.GetProperty("inputProblems").EnumerateArray().Select(p => p.GetProperty("kind").GetString()));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Base}/{LabAttendance.Modes}/sessions/7",
            new { statusId = 9, confirm = true }))); // not offered for marking
        Assert.Equal(0, marks());

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused"), await Problem(await Post(app, student, path,
            new { statusId = 9, password = "nope", confirm = true })));
        var marked = await app.Read<CampusVirtualAttendanceSessions>(await Post(app, student, path, new { statusId = 9, password = "lab-pass", confirm = true }));
        Assert.Equal(["Present", "Present", null], marked.Sessions.Select(s => s.Status));
        Assert.Equal(3, marked.Summary.TakenSessions);
        var sent = lab.Sent.Last(s => s.Args.ContainsKey("status")).Args;
        Assert.Equal(("6", "9", "lab-pass"), (sent["sessid"], sent["status"], sent["studentpass"]));
        Assert.False(sent.ContainsKey("userid"));

        // Marked: no longer offered.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, path,
            new { statusId = 9, password = "lab-pass", confirm = true })));
    }

    [PostgresFact]
    public async Task A_session_without_a_password_is_marked_without_one_and_an_unknown_page_is_refused()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        var marked = await app.Read<CampusVirtualAttendanceSessions>(await Post(app, student, $"{Base}/{LabAttendance.Plain}/sessions/2",
            new { statusId = 7, password = "ignored", confirm = true }));
        Assert.Equal("Late", Assert.Single(marked.Sessions).Status);
        Assert.False(lab.Sent.Last(s => s.Args.ContainsKey("status")).Args.ContainsKey("studentpass")); // its form asks for none

        lab.Rewrite = html => html.Replace("attendance_mobile_view_page", "something_else", StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-attendance-unsupported"), await Problem(await Post(app, student,
            $"{Base}/{LabAttendance.Plain}/sessions", new { confirm = true })));
    }
}
