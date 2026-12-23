using System.Net;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;

namespace CampusPulse.Api.Tests;

/// <summary>What a write that didn't end well answers (api#176): made and not read again, not known, or not sent; and that a write
/// that began is finished.</summary>
public sealed class CampusVirtualWritingTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long Course = 5;

    private static readonly string Completion = $"/me/campus-virtual/courses/{Course}/completion/11";

    private async Task<(CampusVirtualApp App, CampusVirtualApp.Student Student)> Lab(Dictionary<string, string>? settings = null)
    {
        var app = new CampusVirtualApp(factory, settings: settings);
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true)]);
        app.Moodle.Completion[Course] =
        [
            new JsonObject
            {
                ["cmid"] = 11, ["modname"] = "page", ["instance"] = 1, ["state"] = 0, ["tracking"] = 1, ["overrideby"] = null,
                ["hascompletion"] = true, ["isautomatic"] = false, ["istrackeduser"] = true, ["uservisible"] = true,
            },
        ];
        return (app, await app.ConnectedStudent());
    }

    private static Task<HttpResponseMessage> Mark(CampusVirtualApp app, CampusVirtualApp.Student student) =>
        app.Accounts.Send(HttpMethod.Put, Completion, new { done = true }, student.AccessToken);

    private static HttpResponseMessage Down() => new(HttpStatusCode.ServiceUnavailable);

    /// <summary>The calls after <paramref name="write"/> get <paramref name="answer"/>.</summary>
    private static void After(CampusVirtualApp app, string write, Func<HttpResponseMessage> answer) =>
        app.Moodle.Override = call => call.Function != write && app.Moodle.CallsOf(write).Any() ? answer() : null;

    [PostgresFact]
    public async Task A_write_that_was_made_is_never_answered_as_failed()
    {
        var (app, student) = await Lab();
        using var _ = app;
        After(app, MoodleFunctions.SaveSubmission, Down);
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-written"), await AccountsApp.Problem(await app.Save(student, Course, 4, text: "My essay")));
        Assert.Equal("<p>My essay</p>", app.Moodle.Submissions[4].TextHtml);

        After(app, MoodleFunctions.UpdateCompletionManually, () => FakeMoodle.Json(new { exception = "dml_exception", errorcode = "dmlreadexception", message = "x" }));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-written"), await AccountsApp.Problem(await Mark(app, student)));

        // Read again later, it is there.
        app.Moodle.Override = null;
        var read = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/4"));
        Assert.Equal("My essay", read.Submission.Text);
    }

    /// <summary>The token refused right after the write: still made, and the connection is dropped as ever.</summary>
    [PostgresFact]
    public async Task A_token_refused_after_the_write_says_it_was_made_and_asks_to_reconnect_next()
    {
        var (app, student) = await Lab();
        using var _ = app;
        After(app, MoodleFunctions.UpdateCompletionManually, () => FakeMoodle.Json(new { exception = "x", errorcode = "invalidtoken", message = "x" }));

        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-written"), await AccountsApp.Problem(await Mark(app, student)));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-reconnect"), await AccountsApp.Problem(await Mark(app, student)));
    }

    [PostgresFact]
    public async Task A_write_without_an_answer_may_have_been_made_and_one_not_sent_wasnt()
    {
        var (app, student) = await Lab();
        using var _ = app;
        app.Moodle.Override = call => call.Function == MoodleFunctions.UpdateCompletionManually ? Down() : null;
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Mark(app, student));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable", true), (status, type, body.GetProperty("mayBeWritten").GetBoolean()));

        // Refused by Moodle: known, not made.
        app.Moodle.Override = call => call.Function == MoodleFunctions.UpdateCompletionManually
            ? FakeMoodle.Json(new { exception = "x", errorcode = "cannotmanualctrack", message = "x" })
            : null;
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-error"), await AccountsApp.Problem(await Mark(app, student)));

        var sent = app.Moodle.CallsOf(MoodleFunctions.UpdateCompletionManually).Count();
        app.Moodle.Override = _ => Down();
        (status, type, body) = await CampusVirtualApp.ProblemOf(await Mark(app, student));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable", false), (status, type, body.TryGetProperty("mayBeWritten", out var _)));
        Assert.Equal(sent, app.Moodle.CallsOf(MoodleFunctions.UpdateCompletionManually).Count());
    }

    /// <summary>The request's limit (here 1 s) ends where its write begins: a slow write is finished and answered; past the limit
    /// before it, nothing is sent.</summary>
    [PostgresFact]
    public async Task A_write_that_began_isnt_cut_by_the_requests_limit()
    {
        var (app, student) = await Lab(new() { ["Limits:RequestTimeoutSeconds"] = "1" });
        using var _ = app;
        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.UpdateCompletionManually)
            {
                Thread.Sleep(1500);
            }

            return null;
        };
        Assert.True((await app.Read<CampusVirtualCompletion>(await Mark(app, student))).Done);

        app.Moodle.Override = _ =>
        {
            Thread.Sleep(1500);
            return null;
        };
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await Mark(app, student)).StatusCode);
        Assert.Single(app.Moodle.CallsOf(MoodleFunctions.UpdateCompletionManually));
    }

    [Fact]
    public void Reading_again_has_a_time_of_its_own_only_after_a_write()
    {
        var (writing, call) = (new CampusVirtualWriting(), TimeSpan.FromSeconds(20));
        Assert.Equal((call, false, false), (writing.TimeFor(call), writing.Made, writing.Unknown));
        writing.Sent();
        Assert.Equal((call, false, true), (writing.TimeFor(call), writing.Made, writing.Unknown));
        writing.Done();
        Assert.Equal((call, true, false), (writing.TimeFor(call), writing.Made, writing.Unknown));
        Assert.InRange(writing.TimeFor(TimeSpan.FromMinutes(1)), TimeSpan.FromSeconds(20), CampusVirtualWriting.ReadAgain);
        writing.Clear();
        Assert.False(writing.Made);
    }

    /// <summary>A second write of the request never forgets that the first was made (api#182).</summary>
    [Fact]
    public void An_earlier_write_stays_known()
    {
        var writing = new CampusVirtualWriting();
        writing.Begin();
        Assert.False(writing.MayBeWritten);
        writing.Sent();
        writing.Answered();
        writing.Done();
        Assert.Equal((true, false), (writing.Made, writing.MayBeWritten)); // made: said by its own answer

        writing.Begin(); // the second: never sent, or refused
        Assert.Equal((false, false, true), (writing.Made, writing.Unknown, writing.MayBeWritten));
        writing.Sent();
        writing.Answered();
        Assert.Equal((false, false, true), (writing.Made, writing.Unknown, writing.MayBeWritten));
        writing.Clear();
        Assert.False(writing.MayBeWritten);
    }
}
