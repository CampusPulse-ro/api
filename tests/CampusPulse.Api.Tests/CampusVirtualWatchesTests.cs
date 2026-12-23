using System.Net;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>When the poller reads Campus Virtual for a watch (api#99).</summary>
public sealed class CampusVirtualWatchRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static CampusVirtualWatch Watch(CampusVirtualWatchKind kind, TimeSpan opensIn) =>
        new(Guid.NewGuid(), kind, 119, 4, "Software testing and quality", "Exam quiz", Now + opensIn, null, Now);

    [Fact]
    public void A_watch_is_due_ten_minutes_before_a_quiz_opens_at_its_opening_and_every_few_hours_before()
    {
        // Far away: read again in six hours, in case the teacher moved it.
        var quiz = Watch(CampusVirtualWatchKind.QuizOpens, TimeSpan.FromDays(2));
        Assert.Equal(Now + CampusVirtualWatches.RefreshEvery, CampusVirtualWatches.DueAt(quiz));

        // An hour away: ten minutes before it, then at the opening.
        quiz.Read("Exam quiz", Now.AddHours(1), null, Now);
        Assert.Equal(Now.AddMinutes(50), CampusVirtualWatches.DueAt(quiz));
        quiz.Soon(Now.AddMinutes(50));
        Assert.Equal(Now.AddHours(1), CampusVirtualWatches.DueAt(quiz));

        // Moved to later: the "soon" notice goes again, for the new time.
        quiz.Read("Exam quiz", Now.AddHours(3), null, Now.AddMinutes(55));
        Assert.Null(quiz.SoonAt);
        Assert.Equal(Now.AddHours(3).AddMinutes(-10), CampusVirtualWatches.DueAt(quiz));

        // Watched five minutes before it opens: no "soon", the opening. A sign-up: the opening only.
        Assert.Equal(Now.AddMinutes(5), CampusVirtualWatches.DueAt(Watch(CampusVirtualWatchKind.QuizOpens, TimeSpan.FromMinutes(5))));
        var signup = Watch(CampusVirtualWatchKind.SignupOpens, TimeSpan.FromHours(1));
        Assert.Equal(Now.AddHours(1), CampusVirtualWatches.DueAt(signup));

        // One the poller follows on its own (api#101): its "soon" only, without refreshes of its own; then nothing.
        var followed = new CampusVirtualWatch(Guid.NewGuid(), CampusVirtualWatchKind.QuizOpens, 119, 4, "Course", "Exam quiz", Now.AddDays(2), null, Now,
            asked: false);
        Assert.Equal(Now.AddDays(2).AddMinutes(-10), CampusVirtualWatches.DueAt(followed));
        followed.Soon(Now.AddDays(2).AddMinutes(-10));
        Assert.Null(CampusVirtualWatches.DueAt(followed));

        // Never read twice within a minute; done once it notified.
        Assert.Equal(Now.AddMinutes(1), CampusVirtualWatches.DueAt(Watch(CampusVirtualWatchKind.SignupOpens, TimeSpan.FromSeconds(10))));
        signup.Notified(Now.AddHours(1));
        Assert.Null(CampusVirtualWatches.DueAt(signup));
    }
}

/// <summary>Watches through the API and the poller's notices, against the lab's recorded quizzes and choices.</summary>
public sealed class CampusVirtualWatchesApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long ExamQuiz = 119; // "Exam quiz (opens later)", course 4
    private const long LabSlots = 104; // "Pick your lab slot", course 3: places 2 + 2 + 0 left

    private sealed class Lab : IDisposable
    {
        public Lab(PostgresAppFactory factory, Dictionary<string, string>? settings = null)
        {
            // The check reads every student's due watches: each test starts without the earlier tests' (one at a time here).
            using (var db = factory.CreateDbContext())
            {
                db.Database.ExecuteSqlRaw("DELETE FROM campus_virtual_watches; DELETE FROM campus_virtual_connections;");
            }

            App = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site, settings: settings);
            var moodle = App.Moodle;
            LabFixtures.Use(moodle);
            LabForums.Use(moodle, LabForums.Posts(), LabForums.Forums()); // the choices
            var modules = moodle.Answers["core_course_get_course_module"];
            LabQuizzes.Use(moodle);
            var quizModules = moodle.Answers["core_course_get_course_module"];
            moodle.Answers["core_course_get_course_module"] = fields =>
                Hidden.Contains(long.Parse(fields["cmid"])) ? LabForums.Error("invalidcoursemodule")
                : LabQuizzes.ById.Values.Any(q => q.Cmid == long.Parse(fields["cmid"])) ? quizModules(fields) : modules(fields);

            // The windows a test sets (the teacher's), on the recorded answers.
            var quizzes = moodle.Answers["mod_quiz_get_quizzes_by_courses"];
            moodle.Answers["mod_quiz_get_quizzes_by_courses"] = fields =>
            {
                var body = quizzes(fields)!;
                var exam = body["quizzes"]!.AsArray().Single(q => (long)q!["coursemodule"]! == ExamQuiz)!;
                (exam["timeopen"], exam["timeclose"]) = (QuizOpens?.ToUnixTimeSeconds() ?? (long)exam["timeopen"]!, QuizCloses?.ToUnixTimeSeconds() ?? 0);
                return body;
            };
            var choices = moodle.Answers["mod_choice_get_choices_by_courses"];
            moodle.Answers["mod_choice_get_choices_by_courses"] = fields =>
            {
                var body = choices(fields)!;
                if (body["choices"]!.AsArray().SingleOrDefault(c => (long)c!["coursemodule"]! == LabSlots) is JsonObject slots)
                {
                    (slots["timeopen"], slots["timeclose"]) = (SlotsOpen?.ToUnixTimeSeconds() ?? 0, SlotsClose?.ToUnixTimeSeconds() ?? 0);
                }

                return body;
            };
        }

        public CampusVirtualApp App { get; }

        public DateTimeOffset? QuizOpens { get; set; }

        public DateTimeOffset? QuizCloses { get; set; }

        public DateTimeOffset? SlotsOpen { get; set; }

        public DateTimeOffset? SlotsClose { get; set; }

        /// <summary>Course modules Campus Virtual no longer shows the student.</summary>
        public HashSet<long> Hidden { get; } = [];

        public TestClock Clock => App.Accounts.Clock;

        public DateTimeOffset Now => Clock.GetUtcNow();

        /// <summary>One run of the poller's watch check.</summary>
        public async Task<int> Check(int max = 20)
        {
            await using var scope = App.Accounts.App.Services.CreateAsyncScope();
            var watches = scope.ServiceProvider.GetRequiredService<CampusVirtualWatches>();
            var due = await watches.DueAsync(max, CancellationToken.None);
            foreach (var (userId, theirs) in due)
            {
                await watches.CheckStudentAsync(scope.ServiceProvider.GetRequiredService<CampusVirtualConnections>(), userId, theirs, CancellationToken.None);
            }

            return due.Sum(d => d.Watches.Count);
        }

        /// <summary>One poll of the student's upcoming quizzes (the poller's check).</summary>
        public async Task<PollChecks> PollQuizzes(Guid userId)
        {
            await using var scope = App.Accounts.App.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(userId, PollChecks.Quizzes, CancellationToken.None);
        }

        public async Task Forget()
        {
            await using var scope = App.Accounts.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CampusVirtualWatches>().ForgetNotifiedAsync(CancellationToken.None);
        }

        public Task<HttpResponseMessage> Watch(CampusVirtualApp.Student student, long cmid, string kind) =>
            App.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/watches", new { cmid, kind }, student.AccessToken);

        public async Task<IReadOnlyList<CampusVirtualWatchItem>> Watches(CampusVirtualApp.Student student) =>
            (await App.Read<CampusVirtualWatchList>(await App.Get(student, "/me/campus-virtual/watches"))).Items;

        public async Task<IReadOnlyList<NotificationItem>> Inbox(CampusVirtualApp.Student student) =>
            (await App.Read<NotificationPage>(await App.Get(student, "/me/notifications"))).Items;

        public CampusVirtualPoller Poller => App.Accounts.App.Services.GetRequiredService<CampusVirtualPoller>();

        public int Pushes => App.Moodle.Expo.Sends.Sum(s => s.Body.GetArrayLength());

        public void Dispose() => App.Dispose();
    }

    private static async Task<(HttpStatusCode Status, string? Type, string? Reason)> Refusal(HttpResponseMessage response)
    {
        var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
        return (status, type, body.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
    }

    [PostgresFact]
    public async Task A_watch_is_made_only_for_the_students_activity_of_that_kind_that_opens_later()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        lab.QuizOpens = DateTimeOffset.FromUnixTimeSeconds(lab.Now.AddDays(2).ToUnixTimeSeconds()); // to the second, as Moodle keeps times

        var watched = await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));
        Assert.Equal((CampusVirtualWatchKind.QuizOpens, ExamQuiz, 4L, "Exam quiz (opens later)", lab.QuizOpens, (DateTimeOffset?)null),
            (watched.Kind, watched.Cmid, watched.CourseId, watched.Name, (DateTimeOffset?)watched.OpensAt, watched.NotifiedAt));
        Assert.Equal("Software testing and quality", watched.CourseName);
        var again = await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens")); // again: the same one
        Assert.Equal((watched.Cmid, watched.OpensAt), (again.Cmid, again.OpensAt));
        Assert.Equal(watched.CreatedAt.ToUnixTimeMilliseconds(), again.CreatedAt.ToUnixTimeMilliseconds());

        // Open already (no opening time), closed, not of that kind, not a body: refused, nothing kept.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-watch-refused", "open"), await Refusal(await lab.Watch(student, 109, "quizOpens")));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-watch-refused", "closed"), await Refusal(await lab.Watch(student, 118, "quizOpens")));
        Assert.Equal(HttpStatusCode.NotFound, (await lab.Watch(student, LabSlots, "quizOpens")).StatusCode); // a choice
        Assert.Equal(HttpStatusCode.NotFound, (await lab.Watch(student, ExamQuiz, "signupOpens")).StatusCode); // a quiz
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-watch-refused", "open"), await Refusal(await lab.Watch(student, LabSlots, "signupOpens")));
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/watches", new { cmid = 119 }, student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await app.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/watches", new { cmid = 119, kind = "soon" }, student.AccessToken)).StatusCode);

        // The lab slots open in an hour: watched; listed soonest first.
        lab.SlotsOpen = lab.Now.AddHours(1);
        Assert.Equal(HttpStatusCode.OK, (await lab.Watch(student, LabSlots, "signupOpens")).StatusCode);
        Assert.Equal([(LabSlots, CampusVirtualWatchKind.SignupOpens), (ExamQuiz, CampusVirtualWatchKind.QuizOpens)],
            (await lab.Watches(student)).Select(w => (w.Cmid, w.Kind)));
        Assert.Empty(await lab.Watches(await app.ConnectedStudent(moodleUserId: 3))); // another student's are theirs

        // Removed (twice is fine); a removal needs both the activity and the kind.
        var remove = $"/me/campus-virtual/watches?cmid={ExamQuiz}&kind=quizOpens";
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, remove, bearer: student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, remove, bearer: student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await app.Accounts.Send(HttpMethod.Delete, $"/me/campus-virtual/watches?cmid={ExamQuiz}", bearer: student.AccessToken)).StatusCode);
        Assert.Equal([LabSlots], (await lab.Watches(student)).Select(w => w.Cmid));

        // Disconnecting Campus Virtual drops them.
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: student.AccessToken)).StatusCode);
        Assert.Empty(await lab.Watches(student));
    }

    /// <summary>A watch for an opening after the access to Campus Virtual ends says so (api#181).</summary>
    [PostgresFact]
    public async Task A_watch_past_the_end_of_the_access_says_when_that_is()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.QuizOpens = lab.Now.AddDays(10);
        lab.SlotsOpen = lab.Now.AddDays(100);

        var before = await lab.App.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));
        var after = await lab.App.Read<CampusVirtualWatchItem>(await lab.Watch(student, LabSlots, "signupOpens"));

        Assert.Null(before.AccessEndsAt);
        Assert.InRange(after.AccessEndsAt!.Value, lab.Now.AddDays(83), lab.Now.AddDays(85));
        Assert.Equal([null, after.AccessEndsAt], (await lab.Watches(student)).Select(w => w.AccessEndsAt));
    }

    /// <summary>The poller takes a few students at once (api#164): each of these two polls ends only once the other has
    /// begun.</summary>
    [PostgresFact]
    public async Task Students_are_polled_at_once()
    {
        using var lab = new Lab(factory);
        var (ana, bogdan) = (await lab.App.ConnectedStudent(moodleUserId: 3), await lab.App.ConnectedStudent(moodleUserId: 3));
        using var both = new Barrier(2);
        var met = 0;
        lab.App.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.Conversations && both.SignalAndWait(TimeSpan.FromSeconds(15)))
            {
                Interlocked.Increment(ref met);
            }

            return null;
        };

        await lab.Poller.TickAsync(CancellationToken.None);

        Assert.Equal(2, met);
        Assert.Equal(new HashSet<string?> { ana.MoodleToken, bogdan.MoodleToken }, lab.App.Moodle.CallsOf(MoodleFunctions.Conversations).Select(c => c.Token).ToHashSet());
    }

    /// <summary>An opening is told at its minute while a poll is still running, to everyone who waits for it, however few a round
    /// takes (api#164).</summary>
    [PostgresFact]
    public async Task An_opening_is_told_while_polls_run_and_to_everyone()
    {
        using var lab = new Lab(factory, new() { ["CampusVirtual:Poller:MaxWatchesPerTick"] = "1" });
        CampusVirtualApp.Student[] students = [await lab.App.ConnectedStudent(moodleUserId: 3), await lab.App.ConnectedStudent(moodleUserId: 3),
            await lab.App.ConnectedStudent(moodleUserId: 3)];
        lab.SlotsOpen = lab.Now.AddHours(1);
        foreach (var student in students)
        {
            Assert.Equal(HttpStatusCode.OK, (await lab.Watch(student, LabSlots, "signupOpens")).StatusCode);
        }

        lab.Clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1)));
        using var polling = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        lab.App.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.Conversations)
            {
                polling.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return null;
        };
        var polls = Task.Run(() => lab.Poller.TickAsync(CancellationToken.None));
        Assert.True(polling.Wait(TimeSpan.FromSeconds(20)));

        await lab.Poller.CheckWatchesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        foreach (var student in students)
        {
            Assert.Contains(await lab.Inbox(student), n => n.Kind == NotificationKind.SignupOpens);
        }

        Assert.False(polls.IsCompleted);
        release.Set();
        await polls;
    }

    [PostgresFact]
    public async Task A_watched_quiz_tells_ten_minutes_before_and_when_it_opens_once_each()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = PushTesting.NewToken(), platform = "android" },
            student.AccessToken)).IsSuccessStatusCode);
        var opens = lab.Now.AddHours(2);
        (lab.QuizOpens, lab.QuizCloses) = (opens, opens.AddHours(1));
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));
        var reads = app.Moodle.CallsOf("mod_quiz_get_quizzes_by_courses").Count();

        // Not due: nothing asked of Campus Virtual.
        Assert.Equal(0, await lab.Check());
        lab.Clock.Advance(TimeSpan.FromMinutes(109));
        Assert.Equal(0, await lab.Check());
        Assert.Equal(reads, app.Moodle.CallsOf("mod_quiz_get_quizzes_by_courses").Count());

        // Ten minutes before: "opens in 10 min", inbox and push.
        lab.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await lab.Check());
        var soon = Assert.Single(await lab.Inbox(student));
        Assert.Equal((NotificationKind.QuizOpens, "Software testing and quality", $"quiz:{ExamQuiz}", 4L), (soon.Kind, soon.Title, soon.Target, soon.CourseId));
        Assert.StartsWith("Exam quiz (opens later) opens in 10 min, at ", soon.Body, StringComparison.Ordinal);
        Assert.Equal(1, lab.Pushes);
        Assert.Equal(0, await lab.Check()); // read a moment ago

        // At the opening: "is open, closes …"; then done.
        lab.Clock.Advance(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, await lab.Check());
        var inbox = await lab.Inbox(student);
        Assert.Equal(2, inbox.Count);
        Assert.StartsWith("Exam quiz (opens later) is open, closes ", inbox[0].Body, StringComparison.Ordinal);
        Assert.Equal(2, lab.Pushes);
        Assert.NotNull(Assert.Single(await lab.Watches(student)).NotifiedAt);
        lab.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await lab.Check());
        Assert.Equal(2, (await lab.Inbox(student)).Count);

        // A day on, the notified watch goes.
        lab.Clock.Advance(TimeSpan.FromDays(1));
        await lab.Forget();
        Assert.Empty(await lab.Watches(student));
    }

    [PostgresFact]
    public async Task A_moved_opening_is_followed_and_a_closed_or_hidden_activity_ends_its_watch_quietly()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var start = lab.Now;
        lab.QuizOpens = start.AddHours(2);
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));

        // Told it opens soon; then the teacher moves it three hours on: followed, and told again before the new time.
        lab.Clock.Advance(TimeSpan.FromMinutes(110));
        Assert.Equal(1, await lab.Check());
        lab.QuizOpens = start.AddHours(5);
        lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await lab.Check());
        Assert.Equal(start.AddHours(5).ToUnixTimeSeconds(), Assert.Single(await lab.Watches(student)).OpensAt.ToUnixTimeSeconds());
        Assert.Single(await lab.Inbox(student)); // nothing at the old time
        lab.Clock.Advance(TimeSpan.FromMinutes(170));
        Assert.Equal(1, await lab.Check());
        Assert.Equal(2, (await lab.Inbox(student)).Count(i => i.Body.Contains("opens in 10 min", StringComparison.Ordinal)));

        // Hidden from the student before it opens: the watch ends, nothing told.
        lab.Hidden.Add(ExamQuiz);
        lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await lab.Check());
        Assert.Empty(await lab.Watches(student));
        Assert.Equal(2, (await lab.Inbox(student)).Count);

        // A sign-up that closes before the poller sees it open (an outage of Campus Virtual, say): ended quietly.
        (lab.SlotsOpen, lab.SlotsClose) = (lab.Now.AddHours(1), lab.Now.AddHours(1).AddMinutes(1));
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, LabSlots, "signupOpens"));
        lab.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await lab.Check());
        Assert.Empty(await lab.Watches(student));
        Assert.Equal(2, (await lab.Inbox(student)).Count);
    }

    [PostgresFact]
    public async Task A_watched_signup_tells_when_it_opens_with_its_places_pushed_only_with_reminders_on()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = PushTesting.NewToken(), platform = "android" },
            student.AccessToken)).IsSuccessStatusCode);

        // Reminders off; a settings PUT that doesn't name them keeps them as they are.
        Assert.Equal(new NotificationSettingsBody(true, true, true, true, false), await app.Read<NotificationSettingsBody>(await app.Accounts.Send(
            HttpMethod.Put, "/me/notification-settings", new NotificationSettingsBody(true, true, true, true, false), student.AccessToken)));
        Assert.Equal(new NotificationSettingsBody(true, true, true, true, false), await app.Read<NotificationSettingsBody>(await app.Accounts.Send(
            HttpMethod.Put, "/me/notification-settings", new { messages = true, grades = true, announcements = true, campusVirtual = true }, student.AccessToken)));

        lab.SlotsOpen = lab.Now.AddHours(1);
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, LabSlots, "signupOpens"));
        lab.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await lab.Check()); // a sign-up has no "soon"
        lab.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await lab.Check());

        var open = Assert.Single(await lab.Inbox(student));
        Assert.Equal((NotificationKind.SignupOpens, "Distributed systems and algorithms", "Pick your lab slot: open now. 4 places", $"choice:{LabSlots}"),
            (open.Kind, open.Title, open.Body, open.Target));
        Assert.Equal(0, lab.Pushes); // reminders are off: the inbox only
    }

    [PostgresFact]
    public async Task A_signup_whose_places_cant_be_read_is_still_told_it_opened()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        lab.SlotsOpen = lab.Now.AddHours(1);
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, LabSlots, "signupOpens"));

        app.Moodle.Answers["mod_choice_get_choice_options"] = _ => LabForums.Error("invalidrecord"); // a moment's trouble on Campus Virtual
        lab.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await lab.Check());
        Assert.Equal("Pick your lab slot: open now", Assert.Single(await lab.Inbox(student)).Body);
        Assert.NotNull(Assert.Single(await lab.Watches(student)).NotifiedAt);
    }

    [PostgresFact]
    public async Task Watches_of_a_refused_connection_wait_without_holding_up_the_others_and_go_a_day_after_their_opening()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var refused = await app.ConnectedStudent(moodleUserId: 3);
        var other = await app.ConnectedStudent(moodleUserId: 3);
        lab.SlotsOpen = lab.Now.AddHours(1);
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(refused, LabSlots, "signupOpens"));
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(other, LabSlots, "signupOpens"));
        using (var db = factory.CreateDbContext())
        {
            (await db.CampusVirtualConnections.SingleAsync(c => c.UserId == refused.Id)).Refused(lab.Now); // as when Campus Virtual refuses the token
            await db.SaveChangesAsync();
        }

        // One read a tick: it is the other student's, though the refused one's is as overdue.
        lab.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await lab.Check(max: 1));
        Assert.Single(await lab.Inbox(other));
        Assert.Equal(0, await lab.Check(max: 1));
        Assert.Empty(await lab.Inbox(refused));

        // Untold a day after its opening: gone (told that late, it would mislead).
        lab.Clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
        await lab.Forget();
        Assert.Empty(await lab.Watches(refused));
    }

    [PostgresFact]
    public async Task The_quiz_choice_and_signups_reads_say_what_the_student_watches()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        (lab.QuizOpens, lab.SlotsOpen) = (lab.Now.AddDays(2), lab.Now.AddHours(1));
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));
        await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, LabSlots, "signupOpens"));

        Assert.True((await app.Read<CampusVirtualQuiz>(await app.Get(student, $"/me/campus-virtual/quizzes/{ExamQuiz}"))).Watched);
        Assert.False((await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/109"))).Watched);
        Assert.True((await app.Read<CampusVirtualChoice>(await app.Get(student, $"/me/campus-virtual/choices/{LabSlots}"))).Watched);
        Assert.False((await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/105"))).Watched);
        var signups = await app.Read<CampusVirtualSignups>(await app.Get(student, "/me/campus-virtual/signups"));
        Assert.Equal([(LabSlots, true), (105L, false)], signups.Items.Where(i => i.Cmid is LabSlots or 105).OrderBy(i => i.Cmid).Select(i => (i.Cmid, i.Watched)));

        // Another student's reads: theirs only.
        var other = await app.ConnectedStudent(moodleUserId: 3);
        Assert.False((await app.Read<CampusVirtualQuiz>(await app.Get(other, $"/me/campus-virtual/quizzes/{ExamQuiz}"))).Watched);
    }

    /// <summary>A quiz's opening is one item (api#195): Campus Virtual's notice of the days before, until ours of the last minutes takes its
    /// place; and one read after ours isn't added.</summary>
    [PostgresFact]
    public async Task Campus_virtuals_notice_of_an_opening_gives_way_to_ours()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = PushTesting.NewToken(), platform = "android" }, student.AccessToken)).IsSuccessStatusCode);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        var popups = new System.Text.Json.Nodes.JsonArray();
        app.Moodle.Answers["message_popup_get_popup_notifications"] = _ => new System.Text.Json.Nodes.JsonObject { ["notifications"] = popups.DeepClone(), ["unreadcount"] = popups.Count };
        (lab.QuizOpens, lab.QuizCloses) = (lab.Now.AddHours(5), lab.Now.AddHours(6));
        void Moodles(long id) => popups.Insert(0, CampusVirtualPollingRulesTests.Popup(id, "mod_quiz", "quiz_open_soon", null, "Se deschide în …: Exam quiz (opens later)",
            $"{LabFixtures.Site}/mod/quiz/view.php?id={ExamQuiz}", "Exam quiz (opens later)", $$"""{"quizid":"9","timeopen":"{{lab.QuizOpens!.Value.ToUnixTimeSeconds()}}","overridetype":"none"}"""));
        async Task Poll(PollChecks checks)
        {
            await using var scope = app.Accounts.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(student.Id, checks, CancellationToken.None);
        }

        await Poll(PollChecks.Popups | PollChecks.Quizzes); // the first read is the baseline
        Moodles(900);
        await Poll(PollChecks.Popups);
        var early = Assert.Single(await lab.Inbox(student));
        Assert.Equal((NotificationKind.CampusVirtual, "Software testing and quality", $"quiz:{ExamQuiz}", 4L), (early.Kind, early.Title, early.Target, early.CourseId));
        Assert.StartsWith("Exam quiz (opens later) opens ", early.Body, StringComparison.Ordinal);
        Assert.Equal(1, lab.Pushes);

        lab.Clock.Advance(TimeSpan.FromMinutes(290));
        Assert.Equal(1, await lab.Check());
        var soon = Assert.Single(await lab.Inbox(student));
        Assert.Equal(NotificationKind.QuizOpens, soon.Kind);
        Assert.StartsWith("Exam quiz (opens later) opens in 10 min, at ", soon.Body, StringComparison.Ordinal);

        Moodles(901);
        await Poll(PollChecks.Popups);
        Assert.Equal(soon.Id, Assert.Single(await lab.Inbox(student)).Id);
        Assert.Equal(1, lab.Pushes);
    }

    [PostgresFact]
    public async Task An_upcoming_quiz_the_student_didnt_watch_is_told_soon_in_the_inbox_only()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = PushTesting.NewToken(), platform = "android" },
            student.AccessToken)).IsSuccessStatusCode);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses")); // the app's home: the course rows
        (lab.QuizOpens, lab.QuizCloses) = (lab.Now.AddHours(2), lab.Now.AddHours(3));

        // The poller finds it and follows it on its own: not the student's watch, not "watched".
        Assert.Equal(PollChecks.Quizzes, await lab.PollQuizzes(student.Id));
        Assert.Empty(await lab.Watches(student));
        Assert.False((await app.Read<CampusVirtualQuiz>(await app.Get(student, $"/me/campus-virtual/quizzes/{ExamQuiz}"))).Watched);

        // Ten minutes before: "opens in 10 min" in the inbox, no push; then nothing more, not even at the opening.
        lab.Clock.Advance(TimeSpan.FromMinutes(110));
        Assert.Equal(1, await lab.Check());
        var soon = Assert.Single(await lab.Inbox(student));
        Assert.Equal((NotificationKind.QuizOpens, $"quiz:{ExamQuiz}"), (soon.Kind, soon.Target));
        Assert.StartsWith("Exam quiz (opens later) opens in 10 min, at ", soon.Body, StringComparison.Ordinal);
        Assert.Equal(0, lab.Pushes);
        lab.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(0, await lab.Check());
        Assert.Single(await lab.Inbox(student));
    }

    [PostgresFact]
    public async Task Watching_a_quiz_the_poller_follows_makes_it_the_students_and_reminders_off_follows_none()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var quiet = await app.ConnectedStudent(moodleUserId: 3); // keeps reminders off (below)
        foreach (var each in new[] { student, quiet })
        {
            await app.Read<CampusVirtualCourseList>(await app.Get(each, "/me/campus-virtual/courses"));
        }

        await app.Accounts.Send(HttpMethod.Put, "/me/notification-settings", new NotificationSettingsBody(true, true, true, true, false), quiet.AccessToken);
        lab.QuizOpens = lab.Now.AddHours(2);
        await lab.PollQuizzes(student.Id);

        // Asked for: the student's (listed, watched), told as theirs (pushed, opening included).
        var watched = await app.Read<CampusVirtualWatchItem>(await lab.Watch(student, ExamQuiz, "quizOpens"));
        Assert.Equal(ExamQuiz, watched.Cmid);
        Assert.Equal([ExamQuiz], (await lab.Watches(student)).Select(w => w.Cmid));
        lab.Clock.Advance(TimeSpan.FromMinutes(121));
        Assert.Equal(1, await lab.Check());
        Assert.StartsWith("Exam quiz (opens later) is open", (await lab.Inbox(student))[0].Body, StringComparison.Ordinal);

        // Reminders off: a student's upcoming quizzes aren't followed at all.
        lab.QuizOpens = lab.Now.AddHours(2);
        await lab.PollQuizzes(quiet.Id);
        lab.Clock.Advance(TimeSpan.FromMinutes(110));
        Assert.Equal(0, await lab.Check());
        using var db = factory.CreateDbContext();
        Assert.False(await db.CampusVirtualWatches.AnyAsync(w => w.UserId == quiet.Id));
    }
}
