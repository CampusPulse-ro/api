using System.Text.Json;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CampusPulse.Api.Tests;

/// <summary>The release Campus Virtual runs, in the log (CampusPulse-ro/api#235): once after a start, and when it is another one.</summary>
public sealed class CampusVirtualReleaseTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Lab = "5.2.3 (Build: 20260914)";
    private const string Newer = "5.2.6 (Build: 20261207)";

    private static (LogLevel, string)[] Lines(CollectingLoggerProvider logs) =>
        [.. logs.Entries.Where(e => e.Category == typeof(CampusVirtualRelease).FullName).Select(e => (e.Level, e.Message))];

    private static async Task Poll(CampusVirtualApp app, params CampusVirtualApp.Student[] students)
    {
        foreach (var student in students)
        {
            await using var scope = app.Accounts.App.Services.CreateAsyncScope();
            Assert.Equal(PollChecks.Messages, await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(student.Id, PollChecks.Messages, CancellationToken.None));
        }
    }

    [PostgresFact]
    public async Task The_poller_reads_the_release_once_a_day_for_everyone_and_an_update_is_a_warning()
    {
        using var app = new CampusVirtualApp(factory);
        LabFixtures.Use(app.Moodle);
        app.Moodle.Answers["core_message_get_unread_conversation_counts"] = _ => LabFixtures.Response("core_message_get_unread_conversation_counts");
        app.Moodle.Answers["core_message_get_conversations"] = _ => LabFixtures.Response("core_message_get_conversations");
        var (ana, bogdan) = (await app.ConnectedStudent(moodleUserId: 3), await app.ConnectedStudent(moodleUserId: 3));
        int Reads() => app.Moodle.CallsOf("core_webservice_get_site_info").Count();
        Assert.Equal([(LogLevel.Information, $"Campus Virtual runs Moodle {Lab}")], Lines(app.Logs)); // connecting said it, twice
        var connecting = Reads();

        app.Moodle.Release = Newer;
        await Poll(app, ana, bogdan);
        Assert.Equal(connecting, Reads()); // read today already

        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        await Poll(app, ana, bogdan, ana);
        Assert.Equal(connecting + 1, Reads());
        Assert.Equal((LogLevel.Warning, $"Campus Virtual runs Moodle {Newer} now, {Lab} before: look at what changed for the calls the API makes"), Lines(app.Logs)[^1]);

        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        await Poll(app, bogdan, ana);
        Assert.Equal((connecting + 2, 2), (Reads(), Lines(app.Logs).Length)); // the same as yesterday: nothing to say
    }

    /// <summary>The release is only for the log: Campus Virtual refusing to say it changes nothing about the poll.</summary>
    [PostgresFact]
    public async Task A_poll_is_as_good_without_an_answer_about_the_release()
    {
        using var app = new CampusVirtualApp(factory);
        app.Moodle.Answers["core_message_get_unread_conversation_counts"] = _ => LabFixtures.Response("core_message_get_unread_conversation_counts");
        app.Moodle.Answers["core_message_get_conversations"] = _ => LabFixtures.Response("core_message_get_conversations");
        app.Moodle.Release = null;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        Assert.Empty(Lines(app.Logs));

        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        app.Moodle.Override = call => call.Function == "core_webservice_get_site_info" ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) : null;
        await Poll(app, ana);
        await Poll(app, ana);
        Assert.Empty(Lines(app.Logs));
    }

    [Fact]
    public void One_caller_a_day_is_told_to_read_it()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var release = new CampusVirtualRelease(clock, NullLogger<CampusVirtualRelease>.Instance);
        Assert.Equal([true, false], [release.TakeTurn(), release.TakeTurn()]);
        clock.Advance(CampusVirtualRelease.Every);
        Assert.Equal([true, false], [release.TakeTurn(), release.TakeTurn()]);

        clock.Advance(CampusVirtualRelease.Every);
        release.Seen(JsonSerializer.SerializeToElement(new { release = Lab })); // a student connected: that said it
        Assert.False(release.TakeTurn());
    }
}
