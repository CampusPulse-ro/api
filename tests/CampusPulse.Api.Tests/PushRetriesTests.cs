using System.Net;
using System.Text.Json;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Push;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Push;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>Notification pushes on time (api#179): an opening's priority, lifetime and place, and a push that didn't get through
/// tried again.</summary>
public sealed class PushRetriesTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private sealed class Phone(CampusVirtualApp app, CampusVirtualApp.Student student, string token) : IDisposable
    {
        public CampusVirtualApp App => app;

        public CampusVirtualApp.Student Student => student;

        public TestClock Clock => app.Accounts.Clock;

        public StubPushHandler Expo => app.Moodle.Expo;

        public PushRetries Retries => app.Accounts.App.Services.GetRequiredService<PushRetries>();

        public JsonElement[] Sent => [.. Expo.Sends.SelectMany(s => s.Body.EnumerateArray()).Where(m => m.GetProperty("to").GetString() == token)];

        public async Task Tell(params NewNotification[] found)
        {
            await using var scope = app.Accounts.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Notifier>().AddAsync(student.Id, found, CancellationToken.None);
        }

        public void Answers(HttpStatusCode status) => Expo.Respond = call => new HttpResponseMessage(status) { Content = new StringContent("busy") };

        public Task<int> After(TimeSpan time)
        {
            Clock.Advance(time);
            return Retries.TickAsync(CancellationToken.None);
        }

        public void Dispose() => app.Dispose();
    }

    private async Task<Phone> Start(string platform = "android")
    {
        var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        var token = PushTesting.NewToken();
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token, platform }, student.AccessToken)).IsSuccessStatusCode);
        return new Phone(app, student, token);
    }

    private static NewNotification Grade(string key) => new(NotificationKind.Grade, key, 3, "MSA", "Lab 1: 9 / 10", "grades:3", "MSA", "Lab 1: 9 / 10");

    private static NewNotification Opening(string key, DateTimeOffset until) =>
        new(NotificationKind.QuizOpens, key, 3, "MSA", "Quiz", "quiz:119", "MSA", "Quiz", TrueUntil: until);

    [PostgresTheory]
    [InlineData("android", "tag", "collapseId")]
    [InlineData("ios", "collapseId", "tag")]
    public async Task An_opening_goes_at_high_priority_until_it_stops_being_true_and_replaces_the_one_before(string platform, string field, string other)
    {
        using var phone = await Start(platform);
        var now = phone.Clock.GetUtcNow();
        await phone.Tell(Opening("soon", now.AddMinutes(10)));
        await phone.Tell(Opening("open", now.AddDays(3)));
        await phone.Tell(Opening("late", now)); // no longer true: the inbox only
        await phone.Tell(Grade("grade"));

        Assert.Equal([("high", 600), ("high", 86_400)], phone.Sent.Take(2).Select(m => (m.GetProperty("priority").GetString(), m.GetProperty("ttl").GetInt32())));
        Assert.All(phone.Sent.Take(2), m => Assert.Equal(("quiz:119", false), (m.GetProperty(field).GetString(), m.TryGetProperty(other, out _))));
        Assert.Equal(3, phone.Sent.Length);
        Assert.Equal((false, false, false), (phone.Sent[2].TryGetProperty("priority", out _), phone.Sent[2].TryGetProperty("tag", out _),
            phone.Sent[2].TryGetProperty("collapseId", out _)));
        await using var db = factory.CreateDbContext();
        Assert.Equal(4, await db.Notifications.CountAsync(n => n.UserId == phone.Student.Id));
    }

    [PostgresFact]
    public async Task A_push_expo_didnt_take_is_tried_again_while_it_is_worth_it()
    {
        using var phone = await Start();
        phone.Answers(HttpStatusCode.BadGateway);
        await phone.Tell(Opening("soon", phone.Clock.GetUtcNow().AddMinutes(10)), Grade("grade"));
        Assert.Equal(2, phone.Retries.Count);

        Assert.Equal(0, await phone.After(TimeSpan.FromSeconds(15))); // not yet
        Assert.Equal(2, phone.Sent.Length);
        Assert.Equal(0, await phone.After(TimeSpan.FromSeconds(15)));
        Assert.Equal(4, phone.Sent.Length);

        // Past the opening only the grade is still worth sending.
        Assert.Equal(0, await phone.After(TimeSpan.FromMinutes(11)));
        Assert.Equal(1, phone.Retries.Count);
        phone.Expo.Respond = phone.Expo.Default;
        Assert.Equal(1, await phone.After(PushRetries.LongestWait));
        Assert.Equal((0, "Lab 1: 9 / 10"), (phone.Retries.Count, phone.Sent[^1].GetProperty("body").GetString()));

        // Hours without Expo: given up; the inbox has it.
        phone.Answers(HttpStatusCode.BadGateway);
        await phone.Tell(Grade("another"));
        await phone.After(PushRetries.Longest);
        Assert.Equal(0, phone.Retries.Count);
    }

    /// <summary>After an unreadable answer (or a timeout) Expo may have it: sent again a few times, and only what replaces its first
    /// copy.</summary>
    [PostgresFact]
    public async Task What_expo_may_have_taken_is_sent_again_only_when_it_replaces_the_first()
    {
        using var phone = await Start();
        phone.Answers(HttpStatusCode.OK);
        await phone.Tell(Opening("open", phone.Clock.GetUtcNow().AddDays(1)), Grade("grade"));
        Assert.Equal(1, phone.Retries.Count);
        for (var i = 0; i < 6; i++)
        {
            await phone.After(PushRetries.LongestWait);
        }

        Assert.Equal((0, 2 + PushRetries.MaxUncertain), (phone.Retries.Count, phone.Sent.Length));
    }

    /// <summary>A message read in the app while its push waited isn't announced any more (its other phone's copy neither).</summary>
    [PostgresFact]
    public async Task What_was_read_meanwhile_is_dropped()
    {
        using var phone = await Start();
        phone.Answers(HttpStatusCode.BadGateway);
        await phone.Tell(Grade("read"), Grade("unread"));
        await using (var db = factory.CreateDbContext())
        {
            await db.Notifications.Where(n => n.UserId == phone.Student.Id && n.SourceKey == "read")
                .ExecuteUpdateAsync(u => u.SetProperty(n => n.ReadAt, phone.Clock.GetUtcNow()));
        }

        phone.Expo.Respond = phone.Expo.Default;
        Assert.Equal(1, await phone.After(PushRetries.First));
        Assert.Equal((0, 3), (phone.Retries.Count, phone.Sent.Length));
    }

    /// <summary>The phone's next student never gets what waited for the one before.</summary>
    [PostgresFact]
    public async Task A_phone_that_is_no_longer_the_students_gets_nothing()
    {
        using var phone = await Start();
        phone.Answers(HttpStatusCode.BadGateway);
        await phone.Tell(Grade("grade"));
        phone.Expo.Respond = phone.Expo.Default;
        var next = await phone.App.ConnectedStudent();
        await using (var db = factory.CreateDbContext())
        {
            await db.PushDevices.Where(d => d.UserId == phone.Student.Id).ExecuteUpdateAsync(u => u.SetProperty(d => d.UserId, next.Id));
        }

        Assert.Equal(0, await phone.After(PushRetries.First));
        Assert.Equal((0, 1), (phone.Retries.Count, phone.Sent.Length));
    }
}
