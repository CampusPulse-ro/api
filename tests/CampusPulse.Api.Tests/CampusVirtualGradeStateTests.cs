using System.Net;
using System.Text.Json;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's grades student-api2 isn't shown yet (C1, course 3; CampusPulse-ro/api#110): a marking workflow left
/// at "ready for release" (87), a grade hidden in the gradebook (88), one hidden until a date (89); and its scale grade
/// (86).</summary>
public static class LabUnreleased
{
    public const long Workflow = 87;
    public const long Hidden = 88;
    public const long HiddenUntil = 89;

    private const string Recorded = "c1 (student-api2), unreleased";

    private static readonly Dictionary<long, string> Labels = new()
    {
        [Workflow] = "workflow",
        [Hidden] = "hidden",
        [HiddenUntil] = "hiddenuntil",
        [LabFeedback.Scale] = "scale",
        [LabFeedback.Annotated] = "annotated",
    };

    public static JsonElement Status(long assignmentId) =>
        LabFixtures.Element("mod_assign_get_submission_status", Labels[assignmentId] + " (student-api2)");

    public static JsonElement GradeReport() => LabFixtures.Element("gradereport_user_get_grade_items", Recorded);

    /// <summary>Makes <paramref name="moodle"/> answer these assignments as the lab did.</summary>
    public static void Use(FakeMoodle moodle)
    {
        moodle.Answers["mod_assign_get_assignments"] = _ => LabFixtures.Response("mod_assign_get_assignments", Recorded);
        moodle.Answers["mod_assign_get_submission_status"] = fields =>
            long.TryParse(fields["assignid"], out var id) && Labels.TryGetValue(id, out var label)
                ? LabFixtures.Response("mod_assign_get_submission_status", label + " (student-api2)")
                : null;
        moodle.Answers["gradereport_user_get_grade_items"] = _ => LabFixtures.Response("gradereport_user_get_grade_items", Recorded);
    }
}

public sealed class CampusVirtualGradeStateUnitTests
{
    private static JsonElement Item(long cmid) => LabUnreleased.GradeReport().GetProperty("usergrades")[0].GetProperty("gradeitems")
        .EnumerateArray().Single(i => i.TryGetProperty("cmid", out var c) && c.ValueKind == JsonValueKind.Number && c.GetInt64() == cmid);

    [Fact]
    public void A_grade_carries_moodles_text_only_when_its_item_isnt_graded_in_numbers()
    {
        Assert.Equal(new CampusVirtualGradeValue(2, 1, 2, 100, "Admis"), Grades.ValueOf(Item(195))); // the pass/fail scale
        Assert.Equal(new CampusVirtualGradeValue(7.25, 0, 10, 72.5, null), Grades.ValueOf(Item(192))); // points
        Assert.Equal(new CampusVirtualGradeValue(null, 0, 10, null, null), Grades.ValueOf(Item(208))); // not released: no grade yet

        Assert.True(Grades.IsNamed("Respins&ndash;Admis"));
        Assert.True(Grades.IsNamed("F&ndash;A"));
        Assert.False(Grades.IsNamed("0&ndash;10"));
        Assert.False(Grades.IsNamed("0,00 %&ndash;100,00 %"));
        Assert.False(Grades.IsNamed("-5&ndash;5"));
        Assert.False(Grades.IsNamed("10"));
        Assert.False(Grades.IsNamed(null));
    }

    [Fact]
    public void The_course_grades_show_the_scale_text_and_leave_out_the_grades_not_shown_to_the_student()
    {
        var files = new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);
        var (grades, _) = Grades.Build(Guid.NewGuid(), 3, LabUnreleased.GradeReport(), new Dictionary<long, string>(), files, null, null,
            DateTimeOffset.UtcNow);
        var items = grades.Categories.SelectMany(c => c.Items).ToDictionary(i => i.Cmid ?? -i.Id);
        Assert.Equal("Admis", items[195].Value.Text);
        Assert.Null(items[208].Value.Grade); // the marking workflow's grade isn't in the gradebook until it is released
        Assert.False(items.ContainsKey(209)); // a hidden grade: Moodle leaves its item out
        Assert.False(items.ContainsKey(210)); // hidden until a date: listed as hidden, left out here
        Assert.Null(grades.CourseTotal!.Text);
    }

    [Fact]
    public void The_grade_state_tells_a_grade_not_released_from_no_grade()
    {
        CampusVirtualGradeState Of(long id)
        {
            var state = Assignments.ParseSubmission(LabUnreleased.Status(id));
            return CampusVirtualEndpoints.GradeStateOf(state.GradingStatus, state.Feedback is not null);
        }

        Assert.Equal(
            [CampusVirtualGradeState.NotReleased, CampusVirtualGradeState.NotReleased, CampusVirtualGradeState.NotReleased, CampusVirtualGradeState.Graded],
            [Of(LabUnreleased.Workflow), Of(LabUnreleased.Hidden), Of(LabUnreleased.HiddenUntil), Of(LabFeedback.Scale)]);
        Assert.Equal("readyforrelease", Assignments.ParseSubmission(LabUnreleased.Status(LabUnreleased.Workflow)).GradingStatus);

        // The marking workflow's other states, and no grade at all.
        Assert.Equal(CampusVirtualGradeState.InMarking, CampusVirtualEndpoints.GradeStateOf("inmarking", false));
        Assert.Equal(CampusVirtualGradeState.InMarking, CampusVirtualEndpoints.GradeStateOf("inreview", false));
        Assert.Equal(CampusVirtualGradeState.NotGraded, CampusVirtualEndpoints.GradeStateOf("notmarked", false));
        Assert.Equal(CampusVirtualGradeState.NotGraded, CampusVirtualEndpoints.GradeStateOf("notgraded", false));
        Assert.Equal(CampusVirtualGradeState.NotGraded, CampusVirtualEndpoints.GradeStateOf(null, false));
        Assert.Equal(CampusVirtualGradeState.Graded, CampusVirtualEndpoints.GradeStateOf("released", true));
    }
}

/// <summary>The assignment endpoint for grades not shown yet, through the API.</summary>
public sealed class CampusVirtualGradeStateTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    [PostgresFact]
    public async Task The_assignment_says_graded_not_released_and_a_scale_grade_comes_with_its_text()
    {
        using var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabUnreleased.Use(app.Moodle);
        var student = await app.ConnectedStudent();
        async Task<CampusVirtualAssignmentDetail> Detail(long id) =>
            await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/3/assignments/{id}"));

        foreach (var id in new[] { LabUnreleased.Workflow, LabUnreleased.Hidden, LabUnreleased.HiddenUntil })
        {
            var detail = await Detail(id);
            Assert.Equal((CampusVirtualGradeState.NotReleased, (CampusVirtualAssignmentFeedback?)null), (detail.GradeState, detail.Feedback));
            Assert.Equal(CampusVirtualSubmissionStatus.Submitted, detail.Submission.Status);
        }

        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.GradeItems)); // nothing shown: no grade report read

        var scale = await Detail(LabFeedback.Scale);
        Assert.Equal((CampusVirtualGradeState.Graded, "Admis", "Admis"), (scale.GradeState, scale.Feedback!.Grade, scale.Feedback.GradeValue!.Text));
    }
}
