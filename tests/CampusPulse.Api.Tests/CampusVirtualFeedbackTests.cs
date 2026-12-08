using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's assignments with teacher feedback (C1, course 3), recorded for its student-api2 (Moodle id 10): an
/// annotated PDF, a reopened attempt and a scale grade (CampusPulse-ro/api#103).</summary>
public static class LabFeedback
{
    public const long Course = 3;
    public const long Annotated = 83;
    public const long Reopened = 84;
    public const long Scale = 86;

    public const string AnnotatedPdfPath = "/webservice/pluginfile.php/227/assignfeedback_editpdf/download/4/Agent%20API2_36_0.pdf";

    private static readonly Dictionary<long, string> Labels = new() { [Annotated] = "annotated", [Reopened] = "reopened", [Scale] = "scale" };

    public static JsonNode Status(long assignmentId) => LabFixtures.Response("mod_assign_get_submission_status", Labels[assignmentId] + " (student-api2)");

    public static IReadOnlyList<CampusVirtualAssignment> Assignments() =>
        CampusVirtual.Assignments.Parse(LabFixtures.Element("mod_assign_get_assignments", "c1 (student-api2)"));

    public static CampusVirtualAssignment Rules(long id) => Assignments().Single(a => a.Id == id);

    public static JsonElement GradeReport() => LabFixtures.Element("gradereport_user_get_grade_items", "c1 (student-api2)");

    /// <summary>Makes <paramref name="moodle"/> answer the three assignments as the lab did.</summary>
    public static void Use(FakeMoodle moodle)
    {
        moodle.Answers["mod_assign_get_assignments"] = _ => LabFixtures.Response("mod_assign_get_assignments", "c1 (student-api2)");
        moodle.Answers["mod_assign_get_submission_status"] = fields =>
            long.TryParse(fields["assignid"], out var id) && Labels.ContainsKey(id) ? Status(id) : null;
        moodle.Answers["gradereport_user_get_grade_items"] = _ => LabFixtures.Response("gradereport_user_get_grade_items", "c1 (student-api2)");
    }
}

/// <summary>Reading the teacher's feedback out of <c>mod_assign_get_submission_status</c>, on the lab's recorded answers.</summary>
public sealed class CampusVirtualFeedbackUnitTests
{
    private static CampusVirtualFiles Files() =>
        new(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);

    private static SubmissionState State(long id) => Assignments.ParseSubmission(JsonSerializer.SerializeToElement(LabFeedback.Status(id)));

    [Fact]
    public void An_assignment_says_how_it_is_graded()
    {
        var all = LabFeedback.Assignments();
        Assert.Equal((CampusVirtualGrading.Points, 10.0), (all.Single(a => a.Id == LabFeedback.Annotated).Grading, all.Single(a => a.Id == LabFeedback.Annotated).MaxGrade));
        Assert.Equal((CampusVirtualGrading.Scale, (double?)null), (all.Single(a => a.Id == LabFeedback.Scale).Grading, all.Single(a => a.Id == LabFeedback.Scale).MaxGrade));

        var ungraded = Assignments.Parse(JsonSerializer.SerializeToElement(new JsonObject
        {
            ["courses"] = new JsonArray(new JsonObject
            {
                ["id"] = 3,
                ["fullname"] = "C",
                ["assignments"] = new JsonArray(new JsonObject { ["id"] = 1, ["cmid"] = 2, ["course"] = 3, ["name"] = "Ungraded", ["grade"] = 0 },
                    new JsonObject { ["id"] = 4, ["cmid"] = 5, ["course"] = 3, ["name"] = "No grade field" }),
            }),
        }));
        Assert.All(ungraded, a => Assert.Equal((CampusVirtualGrading.None, (double?)null), (a.Grading, a.MaxGrade)));
    }

    [Fact]
    public void The_annotated_pdf_is_editpdfs_download_area_and_nothing_else_of_it()
    {
        var feedback = State(LabFeedback.Annotated).Feedback!;

        Assert.Equal(("7,25&nbsp;/&nbsp;10,00", 7.25), (feedback.GradeDisplay, feedback.Grade));
        Assert.NotNull(feedback.GradedAt);
        Assert.Equal("Agent API2_36_0.pdf", feedback.AnnotatedPdf!.Name);
        Assert.Contains("/assignfeedback_editpdf/download/", feedback.AnnotatedPdf.Url, StringComparison.Ordinal);
        // The submission combined, its page images (with and without notes' layer) and stamps are not feedback.
        Assert.Equal(["Corectură - lab 1.txt", "rubric notes.pdf"], feedback.Files.Select(f => f.Name));
        Assert.Empty(feedback.Other);
        Assert.Contains("<img", feedback.CommentsHtml, StringComparison.Ordinal);
        Assert.Empty(State(LabFeedback.Annotated).PreviousAttempts!);
    }

    [Fact]
    public void Feedback_for_the_student_has_its_files_registered_its_html_clean_and_the_gradebooks_numbers()
    {
        var files = Files();
        var user = Guid.NewGuid();
        var rules = LabFeedback.Rules(LabFeedback.Annotated);
        var gradebook = AssignmentFeedback.GradebookValue(LabFeedback.GradeReport(), rules);
        var feedback = AssignmentFeedback.Resolve(State(LabFeedback.Annotated).Feedback, rules, gradebook, files, user)!;

        Assert.Equal("7,25 / 10,00", feedback.Grade);
        Assert.Equal(new CampusVirtualGradeValue(7.25, 0, 10, 72.5, null), feedback.GradeValue);
        Assert.Equal(CampusVirtualFiles.IdOf(user, LabFeedback.AnnotatedPdfPath), feedback.AnnotatedPdf!.FileId);
        Assert.Equal(("application/pdf", 254108L), (feedback.AnnotatedPdf.MimeType, feedback.AnnotatedPdf.Size));
        Assert.Equal(2, feedback.Files.Count);
        // The comment's image goes through the file proxy, never to Campus Virtual with a token.
        Assert.Contains("src=\"/me/campus-virtual/files/", feedback.CommentsHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("pluginfile", feedback.CommentsHtml, StringComparison.Ordinal);
        Assert.Contains("<em>on the PDF</em>", feedback.CommentsHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void A_scale_grade_has_its_item_and_no_annotated_pdf_when_the_teacher_only_opened_the_annotator()
    {
        var rules = LabFeedback.Rules(LabFeedback.Scale);
        var source = State(LabFeedback.Scale).Feedback!;
        Assert.Null(source.AnnotatedPdf); // pages and readonlypages are there: the teacher drew nothing

        var feedback = AssignmentFeedback.Resolve(source, rules, AssignmentFeedback.GradebookValue(LabFeedback.GradeReport(), rules), Files(), Guid.NewGuid())!;
        Assert.Equal(("Admis", "", 0), (feedback.Grade, feedback.CommentsHtml, feedback.Files.Count));
        Assert.Equal(new CampusVirtualGradeValue(2, 1, 2, 100, "Admis"), feedback.GradeValue);
    }

    [Fact]
    public void A_reopened_assignment_has_the_gradebooks_grade_and_its_earlier_attempt_with_that_attempts_feedback()
    {
        var state = State(LabFeedback.Reopened);
        Assert.Equal(CampusVirtualSubmissionStatus.Reopened, state.Status);
        Assert.Equal(("4,00&nbsp;/&nbsp;10,00", (double?)null, ""), (state.Feedback!.GradeDisplay, state.Feedback.Grade, state.Feedback.CommentsHtml));

        var files = Files();
        var user = Guid.NewGuid();
        var attempt = AssignmentFeedback.ResolveAttempt(Assert.Single(state.PreviousAttempts!), LabFeedback.Rules(LabFeedback.Reopened), files, user);
        Assert.Equal((0, CampusVirtualSubmissionStatus.Submitted), (attempt.Number, attempt.Status));
        var file = Assert.Single(attempt.Files);
        Assert.Equal("attempt1.pdf", file.Name);
        Assert.NotNull(file.FileId);
        Assert.Equal("4,00 / 10,00", attempt.Feedback!.Grade);
        Assert.Equal(new CampusVirtualGradeValue(4, 0, 10, 40, null), attempt.Feedback.GradeValue);
        Assert.Contains("redo part 2", attempt.Feedback.CommentsHtml, StringComparison.Ordinal);
        Assert.Null(attempt.Feedback.AnnotatedPdf);
    }

    [Fact]
    public void No_feedback_when_Moodle_shows_none_and_an_unknown_plugin_keeps_its_text_and_files()
    {
        static JsonElement Status(JsonObject? feedback) => JsonSerializer.SerializeToElement(new JsonObject
        {
            ["lastattempt"] = new JsonObject { ["submission"] = new JsonObject { ["id"] = 1, ["status"] = "submitted" }, ["graded"] = false },
            ["feedback"] = feedback,
            ["warnings"] = new JsonArray(),
        });

        Assert.Null(Assignments.ParseSubmission(Status(null)).Feedback);
        // A grade record that isn't a grade (-1), no text, nothing in the plugins: nothing to show.
        Assert.Null(Assignments.ParseSubmission(Status(new JsonObject
        {
            ["grade"] = new JsonObject { ["id"] = 9, ["grade"] = "-1.00000" },
            ["gradefordisplay"] = "",
            ["gradeddate"] = 0,
            ["plugins"] = new JsonArray(new JsonObject { ["type"] = "comments", ["name"] = "Comments", ["editorfields"] = new JsonArray(new JsonObject { ["name"] = "comments", ["text"] = "" }) }),
        })).Feedback);

        var file = new JsonObject
        {
            ["filename"] = "notes.txt",
            ["filesize"] = 12,
            ["fileurl"] = LabFixtures.Site + "/webservice/pluginfile.php/5/assignfeedback_notes/x/9/notes.txt",
            ["mimetype"] = "text/plain",
        };
        var feedback = Assignments.ParseSubmission(Status(new JsonObject
        {
            ["gradefordisplay"] = "9,00&nbsp;/&nbsp;10,00",
            ["plugins"] = new JsonArray(
                new JsonObject { ["type"] = "offline", ["name"] = "Offline grading worksheet", ["fileareas"] = new JsonArray() },
                new JsonObject
                {
                    ["type"] = "notes",
                    ["name"] = "Teacher&#039;s notes",
                    ["editorfields"] = new JsonArray(new JsonObject { ["name"] = "notes", ["text"] = "<p>Well done<script>alert(1)</script></p>" }),
                    ["fileareas"] = new JsonArray(new JsonObject { ["area"] = "x", ["files"] = new JsonArray(file) }),
                }),
        })).Feedback!;
        var part = Assert.Single(feedback.Other);
        Assert.Equal(("notes", "Teacher's notes"), (part.Type, part.Name));

        var resolved = AssignmentFeedback.Resolve(feedback, LabFeedback.Rules(LabFeedback.Annotated), null, Files(), Guid.NewGuid())!;
        var shown = Assert.Single(resolved.Other);
        Assert.Equal("<p>Well done</p>", shown.Html);
        Assert.Equal("notes.txt", Assert.Single(shown.Files).Name);
        Assert.Null(resolved.GradeValue);
    }
}

/// <summary>The assignment endpoint with the teacher's feedback, through the API and its file proxy.</summary>
public sealed class CampusVirtualFeedbackTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static readonly byte[] Pdf = "%PDF-1.4 annotated"u8.ToArray();

    private static CampusVirtualApp App(PostgresAppFactory factory)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabFeedback.Use(app.Moodle);
        app.Moodle.FileBytes[LabFeedback.AnnotatedPdfPath] = (Pdf, "application/pdf");
        return app;
    }

    [PostgresFact]
    public async Task The_assignment_comes_with_the_grade_comments_files_and_the_annotated_pdf_the_proxy_serves()
    {
        using var app = App(factory);
        var student = await app.ConnectedStudent();

        var detail = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Get(student, $"/me/campus-virtual/courses/{LabFeedback.Course}/assignments/{LabFeedback.Annotated}"));
        var feedback = detail.Feedback!;
        Assert.Equal(("7,25 / 10,00", 7.25, 10.0), (feedback.Grade, feedback.GradeValue!.Grade, feedback.GradeValue.Max));
        Assert.Equal((CampusVirtualGrading.Points, 10.0), (detail.Assignment.Grading, detail.Assignment.MaxGrade));
        Assert.Equal(["Corectură - lab 1.txt", "rubric notes.pdf"], feedback.Files.Select(f => f.Name));
        Assert.Empty(detail.PreviousAttempts);
        // The grade report went out for the student's own Moodle account only.
        Assert.Equal(student.MoodleUserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Assert.Single(app.Moodle.CallsOf(MoodleFunctions.GradeItems)).Fields["userid"]);

        var pdf = await app.Get(student, CampusVirtualFiles.ProxyPath(feedback.AnnotatedPdf!.FileId));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal(Pdf, await pdf.Content.ReadAsByteArrayAsync());
        // The comment's image is one of the student's files too.
        var image = System.Text.RegularExpressions.Regex.Match(feedback.CommentsHtml, "/me/campus-virtual/files/([0-9a-f-]{36})");
        Assert.True(image.Success, feedback.CommentsHtml);

        // Another student wasn't given it.
        var other = await app.ConnectedStudent();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(other, CampusVirtualFiles.ProxyPath(feedback.AnnotatedPdf.FileId))).StatusCode);
    }

    [PostgresFact]
    public async Task A_reopened_assignment_lists_the_earlier_attempt_with_its_feedback_and_files()
    {
        using var app = App(factory);
        var student = await app.ConnectedStudent();

        var detail = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Get(student, $"/me/campus-virtual/courses/{LabFeedback.Course}/assignments/{LabFeedback.Reopened}"));
        Assert.Equal(CampusVirtualSubmissionStatus.Reopened, detail.Submission.Status);
        Assert.Equal(("4,00 / 10,00", 4.0, ""), (detail.Feedback!.Grade, detail.Feedback.GradeValue!.Grade, detail.Feedback.CommentsHtml));
        var attempt = Assert.Single(detail.PreviousAttempts);
        Assert.Equal("4,00 / 10,00", attempt.Feedback!.Grade);
        Assert.Contains("redo part 2", attempt.Feedback.CommentsHtml, StringComparison.Ordinal);
        var file = Assert.Single(attempt.Files);
        app.Moodle.FileBytes["/webservice/pluginfile.php/228/assignsubmission_file/submission_files/345/attempt1.pdf"] = (Pdf, "application/pdf");
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, CampusVirtualFiles.ProxyPath(file.FileId!.Value))).StatusCode);
    }

    [PostgresFact]
    public async Task A_grade_report_Moodle_refuses_leaves_the_numbers_out_and_no_feedback_reads_no_report()
    {
        using var app = App(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Answers["gradereport_user_get_grade_items"] = _ => new JsonObject
        {
            ["exception"] = "moodle_exception",
            ["errorcode"] = "nopermissiontoviewgrades",
            ["message"] = "Nu aveți permisiunea de a vizualiza aceste note.",
        };

        var detail = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Get(student, $"/me/campus-virtual/courses/{LabFeedback.Course}/assignments/{LabFeedback.Scale}"));
        Assert.Equal(("Admis", (CampusVirtualGradeValue?)null), (detail.Feedback!.Grade, detail.Feedback.GradeValue));

        // An assignment without feedback: no report is read.
        app.Moodle.Answers.Remove("mod_assign_get_submission_status");
        var before = app.Moodle.CallsOf(MoodleFunctions.GradeItems).Count();
        var plain = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Get(student, $"/me/campus-virtual/courses/{LabFeedback.Course}/assignments/{LabFeedback.Annotated}"));
        Assert.Null(plain.Feedback);
        Assert.Equal(before, app.Moodle.CallsOf(MoodleFunctions.GradeItems).Count());
    }
}
