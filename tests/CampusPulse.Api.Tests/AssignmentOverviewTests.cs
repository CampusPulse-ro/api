using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The poller's hand-in counts from the course's activity overview, on the lab's recorded answers (C1, every
/// assignment; CampusPulse-ro/api#112).</summary>
public sealed class AssignmentOverviewTests
{
    private const string Function = "core_courseformat_get_overview_information";

    private static JsonElement Recorded(string label) => LabFixtures.Element(Function, label);

    /// <summary>The overview the fake Moodle gives for <paramref name="course"/>: its assignments with the fake submissions'
    /// statuses, labelled in Romanian as Campus Virtual does.</summary>
    public static JsonNode Overview(FakeMoodle moodle, long course)
    {
        var assignments = moodle.Courses.TryGetValue(course, out var c) ? c.Assignments.Select(a => a!).ToList() : [];
        string Label(long id) => moodle.Submissions.TryGetValue(id, out var s) ? s.Status switch
        {
            "submitted" => "Trimis pentru notare",
            "draft" => "Draft (netrimis)",
            "reopened" => "Redeschis",
            _ => "Fără răspunsur",
        } : "Fără răspunsur";
        return new JsonObject
        {
            ["courseid"] = course,
            ["headers"] = new JsonArray(new JsonObject { ["name"] = "Status răspuns", ["key"] = "submissionstatus" }),
            ["activities"] = new JsonArray([.. assignments.Select(a => (JsonNode)new JsonObject
            {
                ["cmid"] = a["cmid"]!.DeepClone(),
                ["modname"] = "assign",
                ["name"] = a["name"]!.DeepClone(),
                ["haserror"] = false,
                ["items"] = new JsonArray(new JsonObject
                {
                    ["key"] = "submissionstatus",
                    ["contentjson"] = JsonSerializer.Serialize(new { value = Label((long)a["id"]!), datatype = "string" }),
                }),
            })]),
        };
    }

    [Fact]
    public void The_overview_counts_what_is_submitted_for_grading_in_either_language()
    {
        // student-api2: graded, not released, hidden, no grade: all handed in; its reopened one is not (a new attempt is due).
        Assert.Equal((21, 6), AssignmentOverview.Count(Recorded("c1 assignments (student-api2, ro)")));
        Assert.Equal((21, 6), AssignmentOverview.Count(Recorded("c1 assignments (student-api2, en)")));
        // student1: one submitted, one graded; its own draft and a team's draft are not.
        Assert.Equal((21, 2), AssignmentOverview.Count(Recorded("c1 assignments (student1, ro)")));
    }

    [Fact]
    public void A_language_it_doesnt_know_counts_nothing_and_no_assignments_count_zero()
    {
        var other = LabFixtures.Response(Function, "c1 assignments (student-api2, en)");
        other["headers"]!.AsArray().Single(h => (string?)h!["key"] == "submissionstatus")!["name"] = "Estado de la entrega";
        Assert.Null(AssignmentOverview.Count(JsonSerializer.SerializeToElement(other)));

        Assert.Equal((0, 0), AssignmentOverview.Count(JsonSerializer.SerializeToElement(new JsonObject
        {
            ["courseid"] = 3,
            ["headers"] = new JsonArray(),
            ["activities"] = new JsonArray(),
        })));
    }
}

/// <summary>A background session (the poller, the watches) never writes and never makes a read with a side effect: the
/// client refuses before anything goes out (CampusPulse-ro/api#112).</summary>
public sealed class BackgroundSessionTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task A_background_session_makes_no_write_and_no_read_with_a_side_effect()
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        moodle.Answers[MoodleFunctions.SubmissionStatus] = _ => new JsonObject { ["lastattempt"] = new JsonObject(), ["warnings"] = new JsonArray() };
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        var student = new MoodleSession(Guid.Parse("01938a4b-0000-7000-8000-000000000004"), Token, 3301);
        var background = student with { Background = true };
        var none = CancellationToken.None;

        Assert.Equal(3, MoodleFunctions.SideEffectReads.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(background, MoodleFunctions.SubmissionStatus,
            new MoodleParams().Add("assignid", 83), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(background, MoodleFunctions.DiscussionPosts,
            new MoodleParams().Add("discussionid", 1), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(background, MoodleFunctions.MobileContent,
            MobileContent.AttendanceForm(206, 3, 6), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(background, MoodleFunctions.MarkConversationRead,
            new MoodleParams().Add("userid", 3301).Add("conversationid", 1), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadDraftFileAsync(background, 1, "a.txt", "text/plain",
            new MemoryStream([1]), 1, none));
        Assert.Empty(moodle.Calls);

        // The student's own request reads it.
        await client.ReadAsync(student, MoodleFunctions.SubmissionStatus, new MoodleParams().Add("assignid", 83), none);
        Assert.Equal(MoodleFunctions.SubmissionStatus, Assert.Single(moodle.Calls).Function);
    }
}
