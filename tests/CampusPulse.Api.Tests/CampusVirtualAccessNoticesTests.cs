using System.Net;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>The student is told when the access to Campus Virtual ended (api#181).</summary>
public sealed class CampusVirtualAccessNoticesTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    /// <summary>The poller's look, <paramref name="after"/> the moment an access that ended now is told.</summary>
    private static async Task Tell(CampusVirtualApp app, DateTimeOffset ended, TimeSpan after)
    {
        app.Accounts.Clock.Advance(CampusVirtualAccessNotices.TellAt(ended) + after - app.Accounts.Clock.GetUtcNow());
        await using var scope = app.Accounts.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CampusVirtualAccessNotices>().TellAsync(CancellationToken.None);
    }

    /// <summary>Ten minutes later, but at 8:00 when that is between 22:00 and 8:00 in Romania (UTC+2 in winter, +3 in summer).</summary>
    [Theory]
    [InlineData("2027-03-01T12:00:00Z", "2027-03-01T12:10:00Z")]
    [InlineData("2027-03-01T05:49:00Z", "2027-03-01T06:00:00Z")]
    [InlineData("2027-03-01T05:50:00Z", "2027-03-01T06:00:00Z")]
    [InlineData("2027-03-01T19:49:00Z", "2027-03-01T19:59:00Z")]
    [InlineData("2027-03-01T19:50:00Z", "2027-03-02T06:00:00Z")]
    [InlineData("2027-03-01T23:55:00Z", "2027-03-02T06:00:00Z")]
    [InlineData("2027-03-28T00:30:00Z", "2027-03-28T05:00:00Z")]
    [InlineData("2027-07-01T04:30:00Z", "2027-07-01T05:00:00Z")]
    public void An_end_at_night_is_told_in_the_morning(string refused, string told) =>
        Assert.Equal(DateTimeOffset.Parse(told, null), CampusVirtualAccessNotices.TellAt(DateTimeOffset.Parse(refused, null)));

    private async Task<List<Notification>> Told(CampusVirtualApp.Student student)
    {
        await using var db = factory.CreateDbContext();
        return await db.Notifications.AsNoTracking().Where(n => n.UserId == student.Id).OrderBy(n => n.Id).ToListAsync();
    }

    private static async Task<string> Phone(CampusVirtualApp app, CampusVirtualApp.Student student)
    {
        var token = PushTesting.NewToken();
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token, platform = "android" }, student.AccessToken)).IsSuccessStatusCode);
        return token;
    }

    private static List<string> Pushed(CampusVirtualApp app, string token) =>
        [.. app.Moodle.Expo.Sends.SelectMany(s => s.Body.EnumerateArray()).Where(m => m.GetProperty("to").GetString() == token)
            .Select(m => m.GetProperty("title").GetString()!)];

    /// <summary>Campus Virtual stops taking the student's token, and a request of theirs finds out.</summary>
    private static async Task End(CampusVirtualApp app, CampusVirtualApp.Student student)
    {
        app.Moodle.Tokens.Remove(student.MoodleToken!);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-reconnect"), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/deadlines")));
    }

    [PostgresFact]
    public async Task An_access_that_ended_is_told_once_ten_minutes_later()
    {
        using var app = new CampusVirtualApp(factory);
        var (ana, bogdan) = (await app.ConnectedStudent(), await app.ConnectedStudent());
        var (anas, bogdans) = (await Phone(app, ana), await Phone(app, bogdan));
        var ended = app.Accounts.Clock.GetUtcNow();
        await End(app, ana);
        await End(app, bogdan);
        await Tell(app, ended, TimeSpan.FromSeconds(-1));
        Assert.Empty(await Told(ana));

        // Bogdan connects again by then: nothing to tell.
        app.Moodle.Tokens[bogdan.MoodleToken!] = (bogdan.MoodleUserId, bogdan.Username, "Bogdan");
        Assert.Equal(HttpStatusCode.OK, (await app.Accounts.Send(HttpMethod.Put, "/me/campus-virtual", new { token = bogdan.MoodleToken }, bogdan.AccessToken)).StatusCode);
        await Tell(app, ended, TimeSpan.FromSeconds(1));
        await Tell(app, ended, TimeSpan.FromMinutes(1));

        var told = Assert.Single(await Told(ana));
        Assert.Equal((NotificationKind.CampusVirtual, "Campus Virtual access ended", "connect"), (told.Kind, told.Title, told.Target));
        Assert.Equal(["Campus Virtual access ended"], Pushed(app, anas));
        Assert.Empty(await Told(bogdan));
        Assert.Empty(Pushed(app, bogdans));
    }

    /// <summary>Whichever kinds are on: it is about all of them. With every one off, the inbox only. An access that lasts tells
    /// nothing, up to its last day; its date is in the status.</summary>
    [PostgresFact]
    public async Task It_is_pushed_while_any_kind_is_on_and_never_beforehand()
    {
        using var app = new CampusVirtualApp(factory);
        var (ana, bogdan, carla) = (await app.ConnectedStudent(), await app.ConnectedStudent(), await app.ConnectedStudent());
        var (anas, bogdans) = (await Phone(app, ana), await Phone(app, bogdan));
        object Kinds(bool grades) => new { messages = false, grades, announcements = false, campusVirtual = false, reminders = false };
        await app.Accounts.Send(HttpMethod.Put, "/me/notification-settings", Kinds(grades: true), ana.AccessToken);
        await app.Accounts.Send(HttpMethod.Put, "/me/notification-settings", Kinds(grades: false), bogdan.AccessToken);
        var status = await app.Read<CampusVirtualStatus>(await app.Get(carla, "/me/campus-virtual"));
        Assert.InRange(status.ExpiresAt!.Value - app.Accounts.Clock.GetUtcNow(), TimeSpan.FromDays(83.9), TimeSpan.FromDays(84.1));
        var ended = app.Accounts.Clock.GetUtcNow();
        await End(app, ana);
        await End(app, bogdan);

        await Tell(app, ended, TimeSpan.FromSeconds(1));
        await Tell(app, ended, TimeSpan.FromDays(83));

        Assert.Single(await Told(ana));
        Assert.Single(Pushed(app, anas));
        Assert.Single(await Told(bogdan));
        Assert.Empty(Pushed(app, bogdans));
        Assert.Empty(await Told(carla));
    }
}
