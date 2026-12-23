using System.Net;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using Microsoft.Extensions.Caching.Memory;

namespace CampusPulse.Api.Tests;

/// <summary>What is kept of a student's courses, and when it is read again (CampusPulse-ro/api#210).</summary>
public sealed class CampusVirtualKeptTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
    private readonly CampusVirtualKept _kept;
    private int _reads;

    public CampusVirtualKeptTests() => _kept = new CampusVirtualKept(new MemoryCache(new MemoryCacheOptions()), _clock);

    private static OpenConnection Open(Guid? user = null, byte nonce = 1, bool background = false)
    {
        var id = user ?? Guid.Parse("0193b3c4-0000-7000-8000-000000000001");
        var row = new CampusVirtualConnection(id, new ProtectedToken([.. Enumerable.Repeat((byte)7, 48)], [.. Enumerable.Repeat(nonce, CampusVirtualConnection.NonceBytes)], 1),
            new MoodleAccount(3, "ana", "Ana"), DateTimeOffset.MaxValue, DateTimeOffset.UnixEpoch);
        var open = new OpenConnection(new MoodleSession(id, "token"), row);
        return background ? open.InBackground() : open;
    }

    private Task<StudentCourseList> Ask(OpenConnection open, bool fresh = false, Task? until = null, CancellationToken cancellationToken = default) => _kept.GetAsync(open, fresh, async () =>
    {
        var number = Interlocked.Increment(ref _reads);
        await (until ?? Task.CompletedTask);
        return new StudentCourseList([new StudentCourse(number, "", "", null, null, null)]);
    }, cancellationToken);

    private async Task<long> Read(OpenConnection open, bool fresh = false) => (await Ask(open, fresh)).Courses[0].Id;

    [Fact]
    public async Task It_is_read_once_in_ten_minutes_for_one_student_and_connection()
    {
        Assert.Equal((1, 1), (await Read(Open()), await Read(Open())));
        Assert.Equal(2, await Read(Open(Guid.NewGuid()))); // another student's own
        Assert.Equal(1, await Read(Open()));
        Assert.Equal(3, await Read(Open(nonce: 2))); // connected again
        Assert.Equal((4, 4), (await Read(Open(nonce: 2), fresh: true), await Read(Open(nonce: 2))));
        _clock.Advance(CampusVirtualKept.For - TimeSpan.FromSeconds(1));
        Assert.Equal(4, await Read(Open(nonce: 2)));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, await Read(Open(nonce: 2)));
        _kept.Forget(Open().Session.UserId);
        Assert.Equal(6, await Read(Open(nonce: 2)));
    }

    /// <summary>The app's first screen asks for several things at once: one read, also when the first to ask goes away.</summary>
    [Fact]
    public async Task Requests_at_the_same_moment_share_one_read()
    {
        var answered = new TaskCompletionSource();
        using var gone = new CancellationTokenSource();
        var first = Ask(Open(), until: answered.Task, cancellationToken: gone.Token);
        var second = Ask(Open());
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        answered.SetResult();
        Assert.Equal((1, 1), ((await second).Courses[0].Id, _reads));
    }

    [Fact]
    public async Task A_screen_doesnt_wait_for_the_pollers_turn_and_a_failure_is_not_kept()
    {
        var never = new TaskCompletionSource();
        var poller = Ask(Open(background: true), until: never.Task);
        Assert.Equal(2, await Read(Open()));
        Assert.Equal(2, await Read(Open(background: true))); // the poller takes what the screen read
        never.SetResult();
        await poller;
        Assert.Equal(2, await Read(Open()));

        _kept.Forget(Open().Session.UserId);
        await Assert.ThrowsAsync<MoodleUnavailableException>(() => _kept.GetAsync<StudentCourseList>(Open(), false, () => throw new MoodleUnavailableException("down"), default));
        Assert.Equal(3, await Read(Open()));
    }

    /// <summary>A list being read while the student changes something is of before the change: not kept for those who ask after it.</summary>
    [Fact]
    public async Task Forgetting_also_forgets_a_read_under_way()
    {
        var answered = new TaskCompletionSource();
        var before = Ask(Open(), until: answered.Task);
        _kept.Forget(Open().Session.UserId);
        Assert.Equal(2, await Read(Open()));
        answered.SetResult();
        Assert.Equal(1, (await before).Courses[0].Id);
        Assert.Equal(2, await Read(Open()));
    }
}

public sealed class CampusVirtualKeptCoursesApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Courses = "/me/campus-virtual/courses";

    [PostgresFact]
    public async Task Screens_share_the_course_list_until_the_student_refreshes_or_changes_something()
    {
        using var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabFixtures.Use(app.Moodle);
        LabForums.Use(app.Moodle, LabForums.Posts(), LabForums.Forums());
        app.Moodle.Completion[3] =
        [
            new JsonObject
            {
                ["cmid"] = 11, ["modname"] = "page", ["instance"] = 1, ["state"] = 0, ["tracking"] = 1, ["overrideby"] = null,
                ["hascompletion"] = true, ["isautomatic"] = false, ["istrackeduser"] = true, ["uservisible"] = true,
            },
        ];
        var student = await app.ConnectedStudent(moodleUserId: 3);
        Task<HttpResponseMessage> Mark() => app.Accounts.Send(HttpMethod.Put, "/me/campus-virtual/courses/3/completion/11", new { done = true }, student.AccessToken);
        int Lists() => app.Moodle.CallsOf(MoodleFunctions.UsersCourses).Count();
        int Details() => app.Moodle.CallsOf(MoodleFunctions.CoursesByField).Count();
        async Task<List<long>> List(string query) => [.. (await app.Read<CampusVirtualCourseList>(await app.Get(student, Courses + query))).Groups.SelectMany(g => g.Courses).Select(c => c.Id)];

        var courses = await List("?fresh=false");
        Assert.Equal((1, 1), (Lists(), Details()));
        await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements"));
        await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements?course=3"));
        Assert.Equal(courses, await List("?fresh=false"));
        Assert.Equal((1, 1), (Lists(), Details()));

        // Enrolled in another one: a pull to refresh shows it at once, and so do the other screens from then on.
        var enrolled = app.Moodle.Answers[MoodleFunctions.UsersCourses];
        app.Moodle.Answers[MoodleFunctions.UsersCourses] = fields =>
        {
            var all = enrolled(fields)!.AsArray();
            var another = all[0]!.DeepClone();
            (another["id"], another["shortname"], another["fullname"]) = (99, "S1-L-AC-CTIEN4-NEW", "A new course");
            all.Add(another);
            return all;
        };
        Assert.DoesNotContain(99, await List("?fresh=false"));
        Assert.Equal((1, 1), (Lists(), Details()));
        Assert.Contains(99, await List(""));
        Assert.Contains(99, await List("?fresh=false"));
        Assert.Equal((2, 2), (Lists(), Details()));

        // A change of the student's: read again. A message: not.
        Assert.Equal(HttpStatusCode.OK, (await Mark()).StatusCode);
        await List("?fresh=false");
        Assert.Equal((3, 3), (Lists(), Details()));

        // Connected again: nothing of the old connection.
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Accounts.Send(HttpMethod.Put, "/me/campus-virtual", new { token = student.MoodleToken }, student.AccessToken)).StatusCode);
        await List("?fresh=false");
        Assert.Equal((4, 4), (Lists(), Details()));
    }

    /// <summary>A course that isn't in the kept list isn't refused for that: the student may just have enrolled.</summary>
    [PostgresFact]
    public async Task A_course_enrolled_in_since_is_found()
    {
        using var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabFixtures.Use(app.Moodle);
        LabForums.Use(app.Moodle, LabForums.Posts(), LabForums.Forums());
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var enrolled = app.Moodle.Answers[MoodleFunctions.UsersCourses];
        app.Moodle.Answers[MoodleFunctions.UsersCourses] = fields => new JsonArray([.. enrolled(fields)!.AsArray().Where(c => (long)c!["id"]! != 3).Select(c => c!.DeepClone())]);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, Courses));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/announcements?course=3")).StatusCode);

        app.Moodle.Answers[MoodleFunctions.UsersCourses] = enrolled;
        await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements?course=3"));
    }
}
