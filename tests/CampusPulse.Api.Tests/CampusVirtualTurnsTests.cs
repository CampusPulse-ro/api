using System.Net;
using CampusPulse.Api.CampusVirtual;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>Whose call to Campus Virtual goes next (CampusPulse-ro/api#163), on a clock the test moves.</summary>
public sealed class CampusVirtualTurnsTests
{
    private sealed class HandClock : TimeProvider
    {
        private readonly List<HandTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new HandTimer(this, () => callback(state));
            _timers.Add(timer);
            return timer;
        }

        /// <summary>Moves on a millisecond at a time, ringing what is due.</summary>
        public void Advance(int milliseconds)
        {
            for (var i = 0; i < milliseconds; i++)
            {
                _now++;
                foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
                {
                    timer.Ring();
                }
            }
        }

        private sealed class HandTimer(HandClock clock, Action ring) : ITimer
        {
            public long? Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + Math.Max(1, (long)Math.Ceiling(dueTime.TotalMilliseconds));
                return true;
            }

            public void Ring()
            {
                Due = null;
                ring();
            }

            public void Dispose() => Due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bogdan = Guid.NewGuid();
    private static readonly Guid Carmen = Guid.NewGuid();

    /// <summary>A cap of 10 a second with its burst used up; <c>Next</c> lets one more call go and says which.</summary>
    private sealed class Line : IDisposable
    {
        private readonly List<(string Name, Task<bool> Turn)> _waiting = [];

        public Line()
        {
            Turns = new CampusVirtualTurns(10, Clock);
            for (var i = 0; i < 10; i++)
            {
                Assert.True(Turns.WaitAsync(Guid.NewGuid(), CampusVirtualLane.Reading, CancellationToken.None).Result);
            }
        }

        public HandClock Clock { get; } = new();

        public CampusVirtualTurns Turns { get; }

        public void Add(string name, Guid student, CampusVirtualLane lane, CancellationToken cancellationToken = default) =>
            _waiting.Add((name, Turns.WaitAsync(student, lane, cancellationToken).AsTask()));

        public async Task<string> Next()
        {
            Clock.Advance(100);
            var went = await Task.WhenAny(_waiting.Select(w => w.Turn)).WaitAsync(TimeSpan.FromSeconds(5));
            var name = Assert.Single(_waiting, w => w.Turn.IsCompletedSuccessfully).Name;
            _waiting.RemoveAll(w => w.Turn == went);
            return name;
        }

        public void Dispose() => Turns.Dispose();
    }

    [Fact]
    public async Task Students_take_turns_so_one_call_isnt_behind_anothers_ten()
    {
        using var line = new Line();
        for (var i = 1; i <= 10; i++)
        {
            line.Add($"ana {i}", Ana, CampusVirtualLane.Reading);
        }

        line.Add("bogdan 1", Bogdan, CampusVirtualLane.Reading);
        line.Add("bogdan 2", Bogdan, CampusVirtualLane.Reading);
        line.Add("carmen 1", Carmen, CampusVirtualLane.Reading);

        var order = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            order.Add(await line.Next());
        }

        Assert.Equal(["ana 1", "bogdan 1", "carmen 1", "ana 2", "bogdan 2", "ana 3", "ana 4"], order);
    }

    [Fact]
    public async Task Actions_go_first_and_nobody_starves()
    {
        using var line = new Line();
        for (var i = 0; i < 40; i++)
        {
            line.Add("background", Ana, CampusVirtualLane.Background);
            line.Add("reading", Bogdan, CampusVirtualLane.Reading);
        }

        Assert.Equal("reading", (await line.Next()) is "background" ? await line.Next() : "reading");
        for (var i = 0; i < 40; i++)
        {
            line.Add("action", Carmen, CampusVirtualLane.Action);
        }

        Assert.Equal("action", await line.Next()); // at once, however many were waiting
        var next = new List<string>();
        for (var i = 0; i < 26; i++)
        {
            next.Add(await line.Next());
        }

        Assert.Equal((16, 8, 2), (next.Count(n => n == "action"), next.Count(n => n == "reading"), next.Count(n => n == "background")));
    }

    [Fact]
    public async Task An_idle_lanes_turns_go_to_the_others_and_arent_saved_up()
    {
        using var line = new Line();
        for (var i = 0; i < 30; i++)
        {
            line.Add("reading", Bogdan, CampusVirtualLane.Reading);
        }

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal("reading", await line.Next()); // every turn, with nothing else waiting
        }

        for (var i = 0; i < 20; i++)
        {
            line.Add("action", Carmen, CampusVirtualLane.Action);
        }

        var next = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            next.Add(await line.Next());
        }

        Assert.InRange(next.Count(n => n == "reading"), 3, 5); // its share, though actions waited for nothing before
    }

    [Fact]
    public async Task A_wait_ends_with_its_calls_timeout_and_costs_no_turn()
    {
        using var line = new Line();
        using var gone = new CancellationTokenSource();
        var given = line.Turns.WaitAsync(Ana, CampusVirtualLane.Action, gone.Token).AsTask();
        line.Add("bogdan", Bogdan, CampusVirtualLane.Reading);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given);
        Assert.Equal("bogdan", await line.Next());
    }

    [Fact]
    public async Task A_second_of_calls_goes_at_once_then_evenly()
    {
        var clock = new HandClock();
        using var turns = new CampusVirtualTurns(8, clock);
        var calls = Enumerable.Range(0, 24).Select(_ => turns.WaitAsync(Ana, CampusVirtualLane.Reading, CancellationToken.None).AsTask()).ToList();
        async Task<int> Went()
        {
            await Task.Yield();
            return calls.Count(c => c.IsCompletedSuccessfully);
        }

        Assert.Equal(8, await Went());
        clock.Advance(500);
        await Task.WhenAll(calls.Take(12)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(await Went(), 11, 12);
        clock.Advance(1600);
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("GET", null, CampusVirtualLane.Reading)]
    [InlineData("PUT", null, CampusVirtualLane.Action)]
    [InlineData("DELETE", null, CampusVirtualLane.Action)]
    [InlineData("GET", CampusVirtualLane.Action, CampusVirtualLane.Action)] // a page of a quiz attempt
    public void A_requests_calls_go_as_what_it_is_for(string method, CampusVirtualLane? own, CampusVirtualLane lane)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.SetEndpoint(new Endpoint(null, own is { } o ? new EndpointMetadataCollection(new CampusVirtualLaneMetadata(o)) : EndpointMetadataCollection.Empty, "x"));
        Assert.Equal(lane, CampusVirtualLaneMetadata.Of(http));
    }
}

/// <summary>One student's requests at once, and downloads (CampusPulse-ro/api#163).</summary>
public sealed class CampusVirtualCapacityTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string FilePath = "/webservice/pluginfile.php/5/mod_resource/content/0/film.mp4";

    /// <summary>Reads past a student's own limit wait for a place; the student's saves, and other students, don't wait for
    /// them.</summary>
    [PostgresFact]
    public async Task A_students_reads_wait_for_each_other_and_for_nobody_else()
    {
        using var app = new CampusVirtualApp(factory, settings: new Dictionary<string, string> { ["CampusVirtual:MaxReadsPerStudent"] = "1" });
        var (ana, bogdan) = (await app.ConnectedStudent(), await app.ConnectedStudent());
        app.Moodle.Courses[7] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, 7, "Report", onlineText: true)]);
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.ActionEvents && call.Token == ana.MoodleToken)
            {
                reading.Set();
                release.Wait(TimeSpan.FromSeconds(20));
            }

            return null;
        };

        var first = Task.Run(() => app.Get(ana, "/me/campus-virtual/deadlines"));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(20)));
        var second = Task.Run(() => app.Get(ana, "/me/campus-virtual/assignments"));
        Assert.Equal(HttpStatusCode.OK, (await app.Save(ana, 7, 5, text: "saved meanwhile")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Get(bogdan, "/me/campus-virtual/assignments")).StatusCode);
        Assert.False(second.IsCompleted);

        release.Set();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second).StatusCode);
    }

    private static async Task<(CampusVirtualApp App, CampusVirtualApp.Student Student, Guid FileId)> WithFile(PostgresAppFactory factory, Func<Stream> film)
    {
        var app = new CampusVirtualApp(factory, settings: new Dictionary<string, string>
        {
            ["Limits:RequestTimeoutSeconds"] = "1",
            ["CampusVirtual:DownloadIdleSeconds"] = "2",
        });
        var student = await app.ConnectedStudent();
        Guid fileId;
        using (var scope = app.Accounts.App.Services.CreateScope())
        {
            var files = scope.ServiceProvider.GetRequiredService<CampusVirtualFiles>();
            fileId = files.Register(student.Id, 7, "https://cv.test" + FilePath, "film.mp4", "video/mp4", null, null)!.FileId;
            await files.SaveAsync(CancellationToken.None);
        }

        app.Moodle.Override = call =>
        {
            if (call.Function != "webservice_pluginfile")
            {
                return null;
            }

            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(film()) };
            answer.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=\"film.mp4\"");
            answer.Content.Headers.ContentType = new("video/mp4");
            return answer;
        };
        return (app, student, fileId);
    }

    /// <summary>A chunk every so often, then the end, or nothing ever again.</summary>
    private sealed class SlowStream(int chunks, TimeSpan every, bool ends) : Stream
    {
        private int _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent == chunks)
            {
                if (ends)
                {
                    return 0;
                }

                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await Task.Delay(every, cancellationToken);
            _sent++;
            buffer.Span[..1000].Fill((byte)_sent);
            return 1000;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [PostgresFact]
    public async Task A_download_may_take_longer_than_other_requests()
    {
        var (app, student, file) = await WithFile(factory, () => new SlowStream(8, TimeSpan.FromMilliseconds(400), ends: true)); // 3.2 s, the limit is 1 s
        using var _ = app;

        var response = await app.Get(student, $"/me/campus-virtual/files/{file}");

        Assert.Equal(8000, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [PostgresFact]
    public async Task A_download_that_stands_still_is_cut()
    {
        var (app, student, file) = await WithFile(factory, () => new SlowStream(2, TimeSpan.FromMilliseconds(100), ends: false));
        using var _ = app;
        var started = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await app.Get(student, $"/me/campus-virtual/files/{file}");
            await response.Content.ReadAsByteArrayAsync();
        });

        Assert.InRange(started.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(15));
    }
}
