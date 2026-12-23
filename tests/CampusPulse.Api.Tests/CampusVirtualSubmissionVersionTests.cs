using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CampusPulse.Api.CampusVirtual;

namespace CampusPulse.Api.Tests;

/// <summary>A save says which version of the submission it changes (<c>modifiedAt</c>), and two of them take turns
/// (CampusPulse-ro/api#155).</summary>
public sealed class CampusVirtualSubmissionVersionTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long Course = 7;
    private const string Path = "/me/campus-virtual/courses/7/assignments/5";

    private static async Task<(CampusVirtualApp App, CampusVirtualApp.Student Student)> Lab(PostgresAppFactory factory, bool drafts = false)
    {
        var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", onlineText: true, files: true, maxFiles: 5, drafts: drafts)]);
        return (app, student);
    }

    /// <summary><c>submission.modifiedAt</c> as the client got it, character for character.</summary>
    private static async Task<string> Shown(CampusVirtualApp app, CampusVirtualApp.Student student) =>
        (await (await app.Get(student, Path)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("submission").GetProperty("modifiedAt").GetString() ?? "";

    private static async Task Changed(HttpResponseMessage response) =>
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-submission-changed"), await AccountsApp.Problem(response));

    private static int Saves(CampusVirtualApp app) => app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Count();

    [PostgresFact]
    public async Task A_save_based_on_an_older_version_is_refused_and_sends_nothing()
    {
        var (app, student) = await Lab(factory);
        using var _ = app;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission { Status = "submitted", TextHtml = "<p>v1</p>" };
        var laptop = await Shown(app, student); // left open

        // The phone hands in photos meanwhile, on the version it showed.
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("photo.jpg", [1])], modifiedAt: laptop));
        var (saves, uploads) = (Saves(app), app.Moodle.CallsOf("upload").Count());

        await Changed(await app.Save(student, Course, 5, files: [("report.pdf", [2])], keep: [], modifiedAt: laptop));
        await Changed(await app.Save(student, Course, 5, text: "older", modifiedAt: laptop));
        Assert.Equal((saves, uploads), (Saves(app), app.Moodle.CallsOf("upload").Count()));
        Assert.Equal(["photo.jpg"], app.Moodle.Submissions[5].Files.Select(f => f.Name));

        // Read again: that version is saved on. Without the field, as before it existed.
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, text: "newer", modifiedAt: await Shown(app, student)));
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, text: "newest"));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-request"), await AccountsApp.Problem(await app.Save(student, Course, 5, text: "x", modifiedAt: "yesterday")));
    }

    /// <summary>The client showed no submission: an empty record Moodle made since is fine, work handed in since isn't.</summary>
    [PostgresFact]
    public async Task A_save_on_no_submission_is_refused_when_there_is_one_now()
    {
        var (app, student) = await Lab(factory);
        using var _ = app;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission(); // opened on the website: a record with nothing in it
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, text: "first", modifiedAt: ""));

        await Changed(await app.Save(student, Course, 5, text: "second", modifiedAt: ""));
        Assert.Equal(1, Saves(app));
    }

    /// <summary>Handed in elsewhere while this save's files were going up: refused just before it would replace that, for clients
    /// that don't send the version too.</summary>
    [PostgresTheory]
    [InlineData(false, "campus-virtual-submission-changed")]
    [InlineData(true, "campus-virtual-not-allowed")]
    public async Task Work_saved_while_the_files_were_uploaded_stays(bool locked, string type)
    {
        var (app, student) = await Lab(factory);
        using var _ = app;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission { Status = "submitted", TextHtml = "<p>v1</p>" };
        app.Moodle.Override = call =>
        {
            if (call.Function == "upload" && locked)
            {
                app.Moodle.Submissions[5].Locked = true;
            }
            else if (call.Function == "upload")
            {
                app.Moodle.Submissions[5].TextHtml = "<p>on the website</p>";
                app.Moodle.Submissions[5].ModifiedAt += 5;
            }

            return null;
        };

        Assert.Equal((HttpStatusCode.Conflict, type), await AccountsApp.Problem(await app.Save(student, Course, 5, files: [("report.pdf", [2])])));
        Assert.Equal(0, Saves(app));
    }

    [PostgresFact]
    public async Task Two_saves_take_turns_and_the_second_sees_the_first()
    {
        var (app, student) = await Lab(factory);
        using var _ = app;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission { Status = "submitted", TextHtml = "<p>v1</p>" };
        var shown = await Shown(app, student);
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.SaveSubmission)
            {
                saving.Set();
                release.Wait(TimeSpan.FromSeconds(20));
            }

            return null;
        };

        var first = Task.Run(() => app.Save(student, Course, 5, text: "from the phone", modifiedAt: shown));
        Assert.True(saving.Wait(TimeSpan.FromSeconds(20)));
        var reads = app.Moodle.CallsOf(MoodleFunctions.SubmissionStatus).Count();
        var second = Task.Run(() => app.Save(student, Course, 5, text: "from the laptop", modifiedAt: shown));
        var submit = Task.Run(() => app.Accounts.Send(HttpMethod.Post, $"{Path}/submission/submit-for-grading", new { modifiedAt = shown }, student.AccessToken));
        await Task.Delay(500);
        Assert.Equal(reads, app.Moodle.CallsOf(MoodleFunctions.SubmissionStatus).Count()); // both wait: they haven't read yet

        // Another assignment of the student isn't held up.
        app.Moodle.Courses[8] = ("Databases", [FakeMoodle.Assignment(9, 90, 8, "Schema", onlineText: true)]);
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me/campus-virtual/courses/8/assignments/9")).StatusCode);

        release.Set();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        await Changed(await second);
        await Changed(await submit);
        Assert.Equal("<p>from the phone</p>", app.Moodle.Submissions[5].TextHtml);
    }

    [PostgresFact]
    public async Task Submitting_for_grading_submits_only_the_draft_the_student_confirmed()
    {
        var (app, student) = await Lab(factory, drafts: true);
        using var _ = app;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission { Status = "draft", TextHtml = "<p>v1</p>" };
        var shown = await Shown(app, student);
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, text: "v2"));
        Task<HttpResponseMessage> Submit(string modifiedAt) => app.Accounts.Send(HttpMethod.Post, $"{Path}/submission/submit-for-grading",
            new { modifiedAt }, student.AccessToken);

        await Changed(await Submit(shown));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SubmitForGrading));

        var submitted = await app.Read<CampusVirtualAssignmentDetail>(await Submit(await Shown(app, student)));
        Assert.Equal(CampusVirtualSubmissionStatus.Submitted, submitted.Submission.Status);
    }
}

public sealed class SubmissionLocksTests
{
    [Fact]
    public async Task A_turn_is_per_student_and_assignment_and_a_cancelled_wait_leaves_the_queue()
    {
        var locks = new SubmissionLocks();
        var (ana, bogdan) = (Guid.NewGuid(), Guid.NewGuid());
        var held = await locks.EnterAsync(ana, 5, CancellationToken.None);
        (await locks.EnterAsync(bogdan, 5, CancellationToken.None)).Dispose();
        (await locks.EnterAsync(ana, 6, CancellationToken.None)).Dispose();

        using var gone = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.EnterAsync(ana, 5, gone.Token));
        var next = locks.EnterAsync(ana, 5, CancellationToken.None);
        Assert.False(next.IsCompleted);
        held.Dispose();
        held.Dispose(); // once only
        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        (await locks.EnterAsync(ana, 5, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }
}
