using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;

namespace CampusPulse.Api.Tests;

/// <summary>What <see cref="CampusVirtualQuizAttempts.HandInTries"/> sends, one after the other.</summary>
public sealed class CampusVirtualQuizHandInTriesTests
{
    private static string[] Tries(int answers) =>
        [.. CampusVirtualQuizAttempts.HandInTries([.. Enumerable.Range(1, answers)]).Select(t => string.Join(',', t))];

    [Fact]
    public void All_then_without_each_then_without_the_oldest_then_none()
    {
        Assert.Equal([""], Tries(0));
        Assert.Equal(["1", ""], Tries(1));
        Assert.Equal(["1,2", "2", "1", ""], Tries(2));
        Assert.Equal(["1,2,3,4", "2,3,4", "1,3,4", "1,2,4", "1,2,3", "3,4", "4", ""], Tries(4));
    }

    [Fact]
    public void Many_answers_go_in_groups_so_that_the_tries_stay_few()
    {
        var tries = Tries(200);
        Assert.Equal(16, tries.Length); // all, 8 without a group, 6 without the oldest groups, none
        Assert.Equal((200, 175, 25, ""), (tries[0].Split(',').Length, tries[1].Split(',').Length, tries[^2].Split(',').Length, tries[^1]));
    }
}

/// <summary>An attempt at its end: only the hand-in goes out, and as many of the last answers as possible go in with it. The fake ends an attempt
/// as Moodle does, at the first call that looks at it after its time (<see cref="LabAttempts"/>).</summary>
public sealed class CampusVirtualQuizEndTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Timed = "/me/campus-virtual/quizzes/112";
    private const string TimedAttempt = Timed + "/attempts/103";
    private const string HandIn = "campus-virtual-quiz-hand-in";

    private sealed record Attempt(CampusVirtualApp App, LabAttempts Lab, CampusVirtualApp.Student Student) : IDisposable
    {
        public DateTimeOffset Now => App.Accounts.Clock.GetUtcNow();

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null) => App.Accounts.Send(method, path, body ?? new { }, Student.AccessToken);

        public Task<HttpResponseMessage> Finish(object body, string attempt = TimedAttempt) => Send(HttpMethod.Post, attempt + "/finish", body);

        public async Task<CampusVirtualQuizAttemptFinish> Finished(object body, string attempt = TimedAttempt) =>
            await App.Read<CampusVirtualQuizAttemptFinish>(await Finish(body, attempt));

        public string? State(long attempt = 103) => (string?)Lab.Open(attempt)["state"];

        public void Dispose() => App.Dispose();
    }

    /// <summary>An attempt begun at the lab's quiz <paramref name="cmid"/>, whose time is up as <paramref name="overdue"/> says.</summary>
    private async Task<Attempt> Begun(string overdue = "autosubmit", long cmid = 112)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        var lab = new LabAttempts(app.Moodle) { Overdue = overdue };
        app.Moodle.Answers["mod_quiz_get_quizzes_by_courses"] = _ =>
        {
            var all = LabQuizzes.Shifted(LabFixtures.Response("mod_quiz_get_quizzes_by_courses"), (long)(app.Accounts.Clock.GetUtcNow() - LabQuizzes.Recorded).TotalSeconds)!;
            foreach (var quiz in all["quizzes"]!.AsArray())
            {
                (quiz!["overduehandling"], quiz["graceperiod"]) = (overdue, LabAttempts.Grace);
            }

            return all;
        };
        app.Moodle.Answers["mod_quiz_get_attempt_review"] = _ => LabForums.Error("noreview"); // the recorded one is of other answers
        var attempt = new Attempt(app, lab, await app.ConnectedStudent(moodleUserId: 3));
        await app.Read<CampusVirtualQuizAttemptStart>(await attempt.Send(HttpMethod.Post, $"/me/campus-virtual/quizzes/{cmid}/attempts", new { confirm = true }));
        return attempt;
    }

    private static object Answer(int slot, string choice, DateTimeOffset? typedAt = null, DateTimeOffset? savedAt = null, int sequenceCheck = 1) =>
        new { slot, sequenceCheck, choice, typedAt, savedAt };

    private static async Task AssertHandIn(HttpResponseMessage response, DateTimeOffset endsAt)
    {
        var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
        Assert.Equal((HttpStatusCode.Conflict, HandIn), (status, type));
        Assert.Equal((endsAt.ToUnixTimeSeconds(), false), (body.GetProperty("endsAt").GetDateTimeOffset().ToUnixTimeSeconds(), body.GetProperty("filesKept").GetBoolean()));
    }

    /// <summary>In a quiz that doesn't count late attempts, any other call around the end would lose the whole attempt.</summary>
    [PostgresTheory]
    [InlineData(-7)]
    [InlineData(1)]
    [InlineData(55)]
    [InlineData(200)]
    public async Task Around_the_end_only_the_hand_in_goes_out(int after)
    {
        using var a = await Begun("autoabandon");
        a.Lab.Ends(103, TimeSpan.FromSeconds(-after));
        var endsAt = a.Now.AddSeconds(-after);
        var calls = a.App.Moodle.Calls.Count;
        var answer = Answer(1, "1");
        foreach (var (method, path, body) in ((HttpMethod, string, object?)[])
            [(HttpMethod.Post, Timed + "/attempts", new { confirm = true }), (HttpMethod.Put, TimedAttempt + "/answers", new { answers = new[] { answer } }),
                (HttpMethod.Post, TimedAttempt + "/check", answer), (HttpMethod.Post, TimedAttempt + "/try-again", new { slot = 1, sequenceCheck = 1 }),
                (HttpMethod.Put, TimedAttempt + "/flags/1", new { flagged = true })])
        {
            await AssertHandIn(await a.Send(method, path, body), endsAt);
        }

        await AssertHandIn(await a.App.Get(a.Student, TimedAttempt), endsAt);
        await AssertHandIn(await a.App.Get(a.Student, TimedAttempt + "?page=0"), endsAt);
        await AssertHandIn(await a.App.Get(a.Student, TimedAttempt + "/summary"), endsAt);

        // The card says it too, and stays readable; opening it ends nothing.
        var quiz = await a.App.Read<CampusVirtualQuiz>(await a.App.Get(a.Student, Timed));
        Assert.True(quiz.AttemptEnds);
        var card = Assert.Single(quiz.Attempts);
        Assert.Equal((CampusVirtualQuizAttemptState.InProgress, true, endsAt.ToUnixTimeSeconds()), (card.State, card.HandIn, card.EndsAt!.Value.ToUnixTimeSeconds()));
        Assert.Equal(("inprogress", false), (a.State(), a.Lab.EndedByALook));
        Assert.DoesNotContain(a.App.Moodle.Calls.Skip(calls), c => c.Function is "mod_quiz_get_attempt_data" or "mod_quiz_get_attempt_summary" or "mod_quiz_save_attempt"
            or "mod_quiz_process_attempt" or "mod_quiz_view_attempt" or "mod_quiz_get_attempt_access_information" or "core_question_update_flag");

        // Handed in: counted, with the answer when it came within the minute.
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(Math.Max(0, -after)));
        var finish = await a.Finished(new { timeUp = true, answers = new[] { answer } });
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        Assert.Equal(after < 60 ? [] : [1], finish.LeftOut);
        Assert.Equal(after < 60 ? [1] : [], a.Lab.GotIn);
    }

    [PostgresFact]
    public async Task Before_that_everything_goes_as_ever_and_long_after_it_moodle_says_what_became_of_it()
    {
        using var a = await Begun();
        a.Lab.Ends(103, TimeSpan.FromSeconds(9));
        await a.App.Read<CampusVirtualQuizAttemptUpdate>(await a.Send(HttpMethod.Put, TimedAttempt + "/answers", new { answers = new[] { Answer(1, "1") } }));
        var card = Assert.Single((await a.App.Read<CampusVirtualQuiz>(await a.App.Get(a.Student, Timed))).Attempts);
        Assert.False(card.HandIn);
        Assert.NotEmpty(a.App.Moodle.CallsOf("mod_quiz_get_attempt_access_information"));

        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(9) + QuizRules.HandInTime);
        var (_, type, body) = await CampusVirtualApp.ProblemOf(await a.App.Get(a.Student, TimedAttempt));
        Assert.Equal(("campus-virtual-quiz-not-allowed", "notInProgress"), (type, body.GetProperty("refusal").GetString()));
    }

    /// <summary>The teacher gave more time: the end the API knew is asked for again before anything is refused.</summary>
    [PostgresFact]
    public async Task An_extended_attempt_goes_on()
    {
        using var a = await Begun();
        a.Lab.Ends(103, TimeSpan.FromSeconds(20));
        await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, TimedAttempt));
        a.Lab.Ends(103, TimeSpan.FromMinutes(10));
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(25));
        var page = await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, TimedAttempt));
        Assert.Equal(a.Now.AddSeconds(575).ToUnixTimeSeconds(), page.Attempt.EndsAt!.Value.ToUnixTimeSeconds());
    }

    /// <summary>A request that begins in time and is overtaken by the end: the save after a slow read isn't sent, and the page after a slow save
    /// isn't read, but the save is said to be made.</summary>
    [PostgresTheory]
    [InlineData("mod_quiz_get_attempt_data", HandIn, 0)]
    [InlineData("mod_quiz_save_attempt", "campus-virtual-written", 1)]
    public async Task A_slow_campus_virtual_isnt_asked_again_near_the_end(string slow, string type, int saves)
    {
        using var a = await Begun();
        a.Lab.Ends(103, TimeSpan.FromSeconds(12));
        a.App.Moodle.Override = call =>
        {
            if (call.Function == slow)
            {
                a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(8));
            }

            return null;
        };
        var (_, answered, _) = await CampusVirtualApp.ProblemOf(await a.Send(HttpMethod.Put, TimedAttempt + "/answers", new { answers = new[] { Answer(1, "1") } }));
        Assert.Equal((type, saves), (answered, a.App.Moodle.CallsOf("mod_quiz_save_attempt").Count()));

        // Handed in at the end: in either way; an answer that was saved isn't sent again.
        a.App.Moodle.Override = null;
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Empty((await a.Finished(new { timeUp = true, answers = new[] { Answer(1, "1") } })).LeftOut);
        Assert.Equal(saves == 0 ? [1] : [], a.Lab.GotIn);
        Assert.False(a.Lab.EndedByALook);
    }

    /// <summary>The student submits as the time runs out, also when the app doesn't say that it does: no read first.</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_in_the_last_seconds_nothing_reads_the_attempt_first(bool timeUp)
    {
        using var a = await Begun("autoabandon");
        a.Lab.Ends(103, TimeSpan.FromSeconds(6));
        var reads = a.App.Moodle.CallsOf("mod_quiz_get_attempt_data").Count();
        var finish = await a.Finished(new { confirm = true, timeUp, answers = new[] { Answer(1, "1") } });
        Assert.Equal((CampusVirtualQuizAttemptState.Finished, 0), (finish.State, finish.LeftOut.Count));
        Assert.Equal([1], a.Lab.GotIn);
        Assert.Equal("1", a.App.Moodle.CallsOf("mod_quiz_process_attempt").Single().Fields["finishattempt"]);
        Assert.Equal(reads, a.App.Moodle.CallsOf("mod_quiz_get_attempt_data").Count());
    }

    [PostgresFact]
    public async Task A_hand_in_sent_again_says_the_same_and_always_what_was_left_out()
    {
        using var a = await Begun();
        a.Lab.Ends(103, TimeSpan.FromSeconds(-30));
        var first = await a.Finish(new { timeUp = true, answers = new[] { Answer(1, "1") } });
        using (var json = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, json.RootElement.GetProperty("leftOut").GetArrayLength()); // there, and empty
        }

        Assert.Equal([2], (await a.Finished(new { timeUp = true, answers = new[] { Answer(1, "1"), Answer(2, "1") } })).LeftOut);
        Assert.Equal([], (await a.Finished(new { timeUp = true })).LeftOut);
        Assert.Single(a.App.Moodle.CallsOf("mod_quiz_process_attempt"));
    }

    /// <summary>Moodle takes none of the answers when one question was submitted elsewhere, and doesn't say which.</summary>
    [PostgresTheory]
    [InlineData(new[] { 2 }, new[] { 2 }, 3)] // all, without 1 (read first), without 2
    [InlineData(new[] { 1, 2 }, new[] { 1, 2 }, 6)] // the ones read longest ago
    [InlineData(new[] { 1, 2, 4, 5 }, new[] { 1, 2, 4, 5 }, 8)]
    public async Task One_answer_moodle_refuses_doesnt_take_the_others_with_it(int[] elsewhere, int[] leftOut, int calls)
    {
        using var a = await Begun(cmid: 109);
        int[] slots = [2, 3, 4, 5];
        const string attempt = "/me/campus-virtual/quizzes/109/attempts/99";
        foreach (var slot in slots)
        {
            a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(1));
            await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, $"{attempt}?page={slot - 1}"));
        }

        var questions = new List<object>();
        foreach (var slot in slots)
        {
            questions.Add(Given(slot, (await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, $"{attempt}?page={slot - 1}"))).Questions.Single(q => q.Slot == slot)));
        }

        foreach (var index in elsewhere)
        {
            a.Lab.Sequence[index == 1 ? 2 : index == 2 ? 3 : index] = 2;
        }

        a.Lab.Ends(99, TimeSpan.FromSeconds(-1));
        var finish = await a.Finished(new { timeUp = true, answers = questions }, attempt);
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        int[] expected = [.. leftOut.Select(i => i == 1 ? 2 : i == 2 ? 3 : i)];
        Assert.Equal(expected, finish.LeftOut);
        Assert.Equal(slots.Except(expected), a.Lab.GotIn.Order());
        Assert.Equal(calls, a.App.Moodle.CallsOf("mod_quiz_process_attempt").Count());

        static object Given(int slot, CampusVirtualQuizQuestion question) => question.Input!.Kind == CampusVirtualQuizInputKind.OneChoice
            ? new { slot, sequenceCheck = question.SequenceCheck, choice = question.Input.Options![0].Value }
            : question.Input.Kind == CampusVirtualQuizInputKind.SeveralChoices
                ? new { slot, sequenceCheck = question.SequenceCheck, choices = new[] { question.Input.Options![0].Value } }
                : new { slot, sequenceCheck = question.SequenceCheck, text = "4" };
    }

    [PostgresFact]
    public async Task An_answer_that_cant_go_in_is_left_out_and_the_attempt_ends()
    {
        using var a = await Begun(cmid: 109);
        const string attempt = "/me/campus-virtual/quizzes/109/attempts/99";
        var seen = a.Now.AddMinutes(-2);
        a.Lab.LastAction[2] = seen.AddMinutes(1).ToUnixTimeSeconds(); // saved in a browser, and read again since
        await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, attempt + "?page=1"));
        var order = (await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, attempt + "?page=20"))).Questions
            .Single(q => q.Slot == 21).Input!.Items!.Select(i => i.Key).Reverse().ToArray();
        a.Lab.Ends(99, TimeSpan.FromSeconds(-1));
        var finish = await a.Finished(new
        {
            timeUp = true,
            answers = new object[]
            {
                Answer(2, "2", savedAt: seen), // changed since
                new { slot = 3, sequenceCheck = 1, choices = new[] { "0" } }, // never read by the API
                new { slot = 21, sequenceCheck = 1, order },
                new { slot = 15, sequenceCheck = 1 }, // takes no answer
            },
        }, attempt);
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        Assert.Equal([2, 3, 15], finish.LeftOut);
        Assert.Equal([21], a.Lab.GotIn);
    }

    // --- a grace period ---

    [PostgresFact]
    public async Task With_a_grace_period_time_up_starts_it_and_the_attempt_is_then_only_submitted()
    {
        using var a = await Begun("graceperiod");
        a.Lab.Ends(103, TimeSpan.FromSeconds(-1));
        var endsAt = a.Now.AddSeconds(-1).ToUnixTimeSeconds();
        var body = new { timeUp = true, answers = new[] { Answer(1, "1") } };
        var timeUp = await a.Finished(body);
        Assert.Equal((CampusVirtualQuizAttemptState.Overdue, 0), (timeUp.State, timeUp.LeftOut.Count));
        var process = a.App.Moodle.CallsOf("mod_quiz_process_attempt").Single();
        Assert.Equal(("0", "1"), (process.Fields["finishattempt"], process.Fields["timeup"]));

        // The same again after a lost reply: the answer is in, and nothing is sent.
        timeUp = await a.Finished(body);
        Assert.Equal((CampusVirtualQuizAttemptState.Overdue, 0), (timeUp.State, timeUp.LeftOut.Count));
        Assert.Single(a.App.Moodle.CallsOf("mod_quiz_process_attempt"));

        var page = await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, TimedAttempt));
        Assert.Equal((CampusVirtualQuizAttemptState.Overdue, 0, endsAt + LabAttempts.Grace), (page.Attempt.State, page.Questions.Count,
            page.Attempt.GraceEndsAt!.Value.ToUnixTimeSeconds()));
        var (_, _, refused) = await CampusVirtualApp.ProblemOf(await a.Finish(new { confirm = true, answers = new[] { Answer(1, "0") } }));
        Assert.Equal("overdue", refused.GetProperty("refusal").GetString());
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, (await a.Finished(new { confirm = true })).State);
    }

    /// <summary>Submitted by the student as the time runs out: handed in, not left to the grace period.</summary>
    [PostgresTheory]
    [InlineData(6)]
    [InlineData(-1)]
    public async Task With_a_grace_period_a_confirmed_hand_in_hands_in(int seconds)
    {
        using var a = await Begun("graceperiod");
        a.Lab.Ends(103, TimeSpan.FromSeconds(seconds));
        var finish = await a.Finished(new { confirm = true, timeUp = true, answers = new[] { Answer(1, "1") } });
        Assert.Equal((CampusVirtualQuizAttemptState.Finished, 0), (finish.State, finish.LeftOut.Count));
        Assert.Equal((1, "finished"), (Assert.Single(a.Lab.GotIn), a.State()));
    }

    /// <summary>At the grace period's end a look would lose the attempt: only the student's own Submit goes out, in its last seconds and just
    /// after.</summary>
    [PostgresTheory]
    [InlineData(-5)]
    [InlineData(10)]
    public async Task At_the_grace_periods_end_the_attempt_can_still_be_submitted(int after)
    {
        using var a = await Begun("graceperiod");
        a.Lab.Ends(103, TimeSpan.FromSeconds(-1));
        await a.Finished(new { timeUp = true });
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(LabAttempts.Grace + after - 1)); // it was up a second ago
        var graceEnd = a.Now.AddSeconds(-after);
        await AssertHandIn(await a.App.Get(a.Student, TimedAttempt + "/summary"), graceEnd);
        Assert.True(Assert.Single((await a.App.Read<CampusVirtualQuiz>(await a.App.Get(a.Student, Timed))).Attempts).HandIn);
        Assert.Equal("overdue", a.State());
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, (await a.Finished(new { confirm = true })).State);
    }

    /// <summary>Moodle's clock is behind the API's, so the time isn't up there yet: it is asked again, and an attempt that still goes on is never
    /// said to be handed in.</summary>
    [PostgresTheory]
    [InlineData(1)]
    [InlineData(9)]
    public async Task An_attempt_that_goes_on_is_not_handed_in(int behind)
    {
        using var a = await Begun("graceperiod");
        a.Lab.Ends(103, TimeSpan.FromSeconds(-1));
        var process = a.App.Moodle.Answers["mod_quiz_process_attempt"];
        a.App.Moodle.Answers["mod_quiz_process_attempt"] = fields => behind-- > 0
            ? new JsonObject { ["state"] = "inprogress", ["warnings"] = new JsonArray() } : process(fields);
        var response = await a.Finish(new { timeUp = true, answers = new[] { Answer(1, "1") } });
        var calls = a.App.Moodle.CallsOf("mod_quiz_process_attempt").ToList();
        Assert.True(calls[0].Fields.ContainsKey("data[0][name]") && calls.Skip(1).All(c => !c.Fields.ContainsKey("data[0][name]"))); // the answers once
        if (response.StatusCode == HttpStatusCode.OK)
        {
            var finish = await a.App.Read<CampusVirtualQuizAttemptFinish>(response);
            Assert.Equal((CampusVirtualQuizAttemptState.Overdue, 0, 2), (finish.State, finish.LeftOut.Count, calls.Count));
            return;
        }

        var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-allowed", "timeNotUp", 4), (status, type, body.GetProperty("refusal").GetString(), calls.Count));
        Assert.True(body.TryGetProperty("endsAt", out _));
    }

    // --- the answer given last ---

    /// <summary>The phone's save got no reply and the phone went offline; the laptop answered later. When the phone hands in, its answer is the
    /// older one, however late it comes; and the other way round.</summary>
    [PostgresTheory]
    [InlineData(10, 20, false)]
    [InlineData(30, 20, true)]
    public async Task At_the_end_the_answer_given_last_counts(int phone, int laptop, bool phoneGetsIn)
    {
        using var a = await Begun();
        var start = a.Now;
        a.Lab.Ends(103, TimeSpan.FromSeconds(100));
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(40));
        a.App.Moodle.Override = call =>
        {
            if (call.Function == "mod_quiz_save_attempt")
            {
                a.Lab.Answered.Add(1);
                a.Lab.LastAction[1] = a.Now.ToUnixTimeSeconds();
            }

            return null;
        };
        await a.App.Read<CampusVirtualQuizAttemptUpdate>(await a.Send(HttpMethod.Put, TimedAttempt + "/answers",
            new { answers = new[] { Answer(1, "1", typedAt: start.AddSeconds(laptop)) } }));

        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(61));
        var finish = await a.Finished(new { timeUp = true, answers = new[] { Answer(1, "0", typedAt: start.AddSeconds(phone), savedAt: null) } });
        Assert.Empty(finish.LeftOut); // the older one isn't missing: the student replaced it (api#256)
        Assert.Equal(phoneGetsIn ? [1] : [], a.Lab.GotIn);
    }

    /// <summary>An answer changed on Campus Virtual's website counts from when Moodle saved it; its sequence check may have moved on too.</summary>
    [PostgresFact]
    public async Task With_the_time_it_was_typed_a_later_answer_replaces_one_made_elsewhere_and_an_earlier_one_doesnt()
    {
        using var a = await Begun();
        a.Lab.Answered.Add(1);
        a.Lab.LastAction[1] = a.Now.ToUnixTimeSeconds();
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(60));
        async Task<string?> Save(DateTimeOffset? typedAt) => (await CampusVirtualApp.ProblemOf(await a.Send(HttpMethod.Put, TimedAttempt + "/answers",
            new { answers = new[] { Answer(1, "1", typedAt, sequenceCheck: 0) } }))).Type;

        Assert.Equal("campus-virtual-quiz-changed", await Save(a.Now.AddSeconds(-90)));
        Assert.Equal("campus-virtual-quiz-changed", await Save(null));
        await a.App.Read<CampusVirtualQuizAttemptUpdate>(await a.Send(HttpMethod.Put, TimedAttempt + "/answers",
            new { answers = new[] { Answer(1, "1", a.Now.AddSeconds(-30), sequenceCheck: 0) } }));
        Assert.Contains(("q103:1_:sequencecheck", "1"), a.Lab.Sent("mod_quiz_save_attempt").Single()); // Moodle's own, from the fresh read
    }

    /// <summary>A save that got no reply was made all the same: what the student typed after it is no older than it.</summary>
    [PostgresFact]
    public async Task An_unanswered_save_of_ones_own_is_no_change_made_elsewhere()
    {
        using var a = await Begun();
        var typed = a.Now;
        a.App.Moodle.Override = call => call.Function == "mod_quiz_save_attempt" ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout) : null;
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(20)); // it travelled for a while
        await a.Send(HttpMethod.Put, TimedAttempt + "/answers", new { answers = new[] { Answer(1, "1", typed) } });
        a.App.Moodle.Override = null;
        a.Lab.Answered.Add(1);
        a.Lab.LastAction[1] = a.Now.ToUnixTimeSeconds();

        await a.App.Read<CampusVirtualQuizAttemptUpdate>(await a.Send(HttpMethod.Put, TimedAttempt + "/answers",
            new { answers = new[] { Answer(1, "0", typed.AddSeconds(5)) } })); // typed while the first was on its way
    }

    /// <summary>A phone whose idea of the clock is wrong doesn't win for ever, nor lose.</summary>
    [PostgresFact]
    public async Task A_time_still_to_come_is_now_and_one_before_the_attempt_is_none()
    {
        using var a = await Begun();
        async Task<HttpResponseMessage> Save(string choice, DateTimeOffset typedAt, DateTimeOffset? savedAt = null)
        {
            var response = await a.Send(HttpMethod.Put, TimedAttempt + "/answers", new { answers = new[] { Answer(1, choice, typedAt, savedAt) } });
            if (response.StatusCode == HttpStatusCode.OK)
            {
                a.Lab.Answered.Add(1);
                a.Lab.LastAction[1] = a.Now.ToUnixTimeSeconds();
            }

            return response;
        }

        Assert.Equal(HttpStatusCode.OK, (await Save("1", a.Now.AddHours(3))).StatusCode); // the phone, three hours ahead
        a.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await Save("0", a.Now)).StatusCode); // the laptop, a minute later

        a.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        var saved = DateTimeOffset.FromUnixTimeSeconds(a.Lab.LastAction[1]);
        Assert.Equal(HttpStatusCode.Conflict, (await Save("1", a.Now.AddDays(-1), saved.AddSeconds(-30))).StatusCode); // savedAt decides, as without it
        Assert.Equal(HttpStatusCode.OK, (await Save("1", a.Now.AddDays(-1), saved)).StatusCode);
    }

    // --- a quiz that ends at its closing time ---

    /// <summary>The quiz closes <paramref name="closes"/>, instead of a time limit. From then on (with a grace period, from its end on) Moodle doesn't say its
    /// rules any more, as measured on the lab (api#277).</summary>
    private static void Closes(Attempt a, string overdue, DateTimeOffset closes, DateTimeOffset? opens = null)
    {
        var quizzes = a.App.Moodle.Answers["mod_quiz_get_quizzes_by_courses"];
        a.App.Moodle.Answers["mod_quiz_get_quizzes_by_courses"] = fields =>
        {
            var all = quizzes(fields)!;
            var hidden = a.Now < opens || a.Now > (overdue == "graceperiod" ? closes.AddSeconds(LabAttempts.Grace) : closes);
            foreach (var quiz in all["quizzes"]!.AsArray().OfType<JsonObject>().Where(q => (long)q["coursemodule"]! == 112))
            {
                (quiz["timelimit"], quiz["timeclose"], quiz["timeopen"], quiz["navmethod"]) = (0, closes.ToUnixTimeSeconds(), opens?.ToUnixTimeSeconds() ?? 0, "sequential");
                foreach (var name in hidden ? (string[])["overduehandling", "graceperiod", "navmethod", "questionsperpage", "reviewattempt"] : [])
                {
                    quiz.Remove(name);
                }
            }

            return all;
        };
        a.Lab.Ends(103, closes - a.Now);
    }

    [PostgresTheory]
    [InlineData("autosubmit", CampusVirtualQuizOverdue.AutoSubmit)]
    [InlineData("autoabandon", CampusVirtualQuizOverdue.AutoAbandon)]
    public async Task A_closed_quiz_keeps_the_rules_it_had(string rule, CampusVirtualQuizOverdue overdue)
    {
        using var a = await Begun(rule);
        async Task<CampusVirtualQuizRules> Rules(CampusVirtualApp.Student student) => (await a.App.Read<CampusVirtualQuiz>(await a.App.Get(student, Timed))).Rules;
        var closes = a.Now.AddMinutes(5);

        // Not open yet: nothing is said of it, whatever it was before.
        Closes(a, rule, closes, opens: a.Now.AddMinutes(1));
        Assert.Null((await Rules(a.Student)).Overdue);

        a.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal((overdue, true), ((await Rules(a.Student)).Overdue, (await Rules(a.Student)).Sequential));

        // Closed: also for a student who didn't look before, and the hand-in goes as ever.
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(63));
        var late = await a.App.ConnectedStudent(moodleUserId: 3);
        Assert.Equal((overdue, true), ((await Rules(a.Student)).Overdue, (await Rules(late)).Sequential));
        Assert.Equal((CampusVirtualQuizAttemptState.Finished, 0), await a.Finished(new { timeUp = true, answers = new[] { Answer(1, "1") } }) is var finish
            ? (finish.State, finish.LeftOut.Count) : default);
        Assert.Equal([1], a.Lab.GotIn);
    }

    /// <summary>In the minute after a grace period Moodle still takes the student's Submit, and a look would lose the attempt: the API knows when it
    /// ended although Moodle has stopped saying how long it was.</summary>
    [PostgresFact]
    public async Task After_a_grace_period_that_began_at_the_closing_only_the_submit_goes_out()
    {
        using var a = await Begun("graceperiod");
        Closes(a, "graceperiod", a.Now.AddMinutes(3));
        a.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1));
        var timeUp = await a.Finished(new { timeUp = true, answers = new[] { Answer(1, "1") } });
        Assert.Equal((CampusVirtualQuizAttemptState.Overdue, 0), (timeUp.State, timeUp.LeftOut.Count)); // its time to submit begins: nothing submits it by itself

        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(LabAttempts.Grace + 20));
        Assert.Equal(HandIn, (await CampusVirtualApp.ProblemOf(await a.App.Get(a.Student, TimedAttempt + "/summary"))).Type);
        Assert.Equal("overdue", a.State());
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, (await a.Finished(new { confirm = true })).State);
    }

    // --- files ---

    /// <summary>nginx holds an upload until it has all of it, so files sent in time can arrive when only the hand-in may go out: they wait for it.</summary>
    [PostgresTheory]
    [InlineData(-5)]
    [InlineData(10)]
    public async Task Files_that_arrive_at_the_end_go_in_with_the_hand_in(int after)
    {
        using var a = await Begun(cmid: 120);
        const string attempt = "/me/campus-virtual/quizzes/120/attempts/107";
        a.Lab.Ends(107, TimeSpan.FromSeconds(-after));
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Attach(a, 1, ("sketch.txt", "hello"u8.ToArray())));
        Assert.Equal((HttpStatusCode.Conflict, HandIn, true), (status, type, body.GetProperty("filesKept").GetBoolean()));
        Assert.Equal("sketch.txt", Assert.Single(a.App.Moodle.Drafts[912345678]).FileName);
        Assert.Empty(a.App.Moodle.CallsOf("mod_quiz_save_attempt"));

        // The essay's own rules still hold, and files for an older version of it aren't kept.
        Assert.Equal(HttpStatusCode.BadRequest, (await Attach(a, 1, ("a.txt", [1]), ("b.txt", [2]), ("c.txt", [3]), ("d.txt", [4]))).StatusCode);
        Assert.Equal("campus-virtual-quiz-changed", (await CampusVirtualApp.ProblemOf(await Attach(a, 0, ("a.txt", [1])))).Type);

        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(Math.Max(0, -after)));
        var finish = await a.Finished(new { timeUp = true }, attempt);
        Assert.Equal((CampusVirtualQuizAttemptState.Finished, 0), (finish.State, finish.LeftOut.Count));
        Assert.Contains(("q107:1_attachments", "912345678"), a.Lab.Sent("mod_quiz_process_attempt").Single());
        Assert.False(a.Lab.EndedByALook);
    }

    /// <summary>Too late for them, or gone with an API that restarted: the student hears which are missing, also when asked again.</summary>
    [PostgresFact]
    public async Task Files_that_dont_get_in_are_named_too()
    {
        using var a = await Begun(cmid: 120);
        a.Lab.Ends(107, TimeSpan.FromSeconds(-10));
        Assert.Equal(HttpStatusCode.Conflict, (await Attach(a, 1, ("sketch.txt", [1]))).StatusCode);
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(70));
        for (var time = 0; time < 2; time++)
        {
            Assert.Equal([1], (await a.Finished(new { timeUp = true }, "/me/campus-virtual/quizzes/120/attempts/107")).LeftOut);
        }

        using var restarted = await Begun(cmid: 120);
        restarted.Lab.Ends(107, TimeSpan.FromSeconds(-10));
        Assert.Equal([1], (await restarted.Finished(new { timeUp = true, filesKept = new[] { 1 } }, "/me/campus-virtual/quizzes/120/attempts/107")).LeftOut);
    }

    /// <summary>Files wait for the hand-in only: not once the attempt goes on (the teacher gave more time), nor once others were saved
    /// (api#256).</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_that_waited_dont_come_back_when_the_attempt_went_on(bool savedOthers)
    {
        using var a = await Begun(cmid: 120);
        const string attempt = "/me/campus-virtual/quizzes/120/attempts/107";
        a.Lab.Ends(107, TimeSpan.FromSeconds(5));
        a.App.Moodle.Answers["core_files_get_unused_draft_itemid"] = _ => new JsonObject { ["itemid"] = 111, ["warnings"] = new JsonArray() };
        var (_, type, body) = await CampusVirtualApp.ProblemOf(await Attach(a, 1, ("old.txt", [1])));
        Assert.Equal((HandIn, true), (type, body.GetProperty("filesKept").GetBoolean()));

        a.Lab.Ends(107, TimeSpan.FromMinutes(2));
        a.App.Moodle.Answers["core_files_get_unused_draft_itemid"] = _ => new JsonObject { ["itemid"] = 222, ["warnings"] = new JsonArray() };
        if (savedOthers)
        {
            Assert.Equal(HttpStatusCode.OK, (await Attach(a, 1, ("new.txt", [2]))).StatusCode);
        }
        else
        {
            await a.App.Read<CampusVirtualQuizAttemptPage>(await a.App.Get(a.Student, attempt));
        }

        a.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(2));
        var finish = await a.Finished(new { timeUp = true, filesKept = savedOthers ? Array.Empty<int>() : [1] }, attempt);
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        Assert.Equal(savedOthers ? [] : [1], finish.LeftOut); // a client that still counts on them hears that they aren't in
        Assert.DoesNotContain(a.App.Moodle.CallsOf("mod_quiz_process_attempt"), c => c.Fields.Values.Contains("111"));
    }

    // --- what is left out goes by answer ---

    /// <summary>The phone hands in first. The laptop, with a newer answer to the same question, hears that it isn't in; with an older one, or
    /// the same, nothing is missing (api#256). Without the time of both, a different answer is named.</summary>
    [PostgresTheory]
    [InlineData(10, 20, "0", true)]
    [InlineData(20, 10, "0", false)]
    [InlineData(10, 20, "1", false)]
    [InlineData(10, null, "0", true)]
    public async Task Another_devices_answer_to_the_same_question_is_not_this_ones(int phone, int? laptop, string laptops, bool named)
    {
        using var a = await Begun();
        var start = a.Now;
        a.Lab.Ends(103, TimeSpan.FromSeconds(60));
        a.App.Accounts.Clock.Advance(TimeSpan.FromSeconds(61));
        var fromPhone = new { timeUp = true, answers = new[] { Answer(1, "1", typedAt: start.AddSeconds(phone)) } };
        Assert.Empty((await a.Finished(fromPhone)).LeftOut);
        var fromLaptop = new { timeUp = true, answers = new[] { Answer(1, laptops, typedAt: laptop is { } at ? start.AddSeconds(at) : null) } };
        Assert.Equal(named ? [1] : [], (await a.Finished(fromLaptop)).LeftOut);
        Assert.Empty((await a.Finished(fromPhone)).LeftOut); // asked again after a lost reply
        Assert.Single(a.App.Moodle.CallsOf("mod_quiz_process_attempt"));
    }

    // --- an answer whose save got no reply, and an attempt that ended meanwhile ---

    /// <summary>The save went through, its reply didn't, and Campus Virtual closed the attempt before the student was back: the answer isn't named as
    /// missing (api#256). The API saw it (true), or restarted since and reads the review (false). Another answer is named.</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_saved_answer_isnt_named_when_the_attempt_ended_meanwhile(bool seen)
    {
        using var a = await Begun(cmid: 109);
        const string attempt = "/me/campus-virtual/quizzes/109/attempts/99";
        var posted = LabAttempts.Posted().Single(p => p.Slot == 5).Posted.Single(p => p.Name == "q99:5_answer").Value;
        object Text(string text) => new { slot = 5, sequenceCheck = 1, text };
        if (seen)
        {
            await a.App.Read<CampusVirtualQuizAttemptUpdate>(await a.Send(HttpMethod.Put, attempt + "/answers", new { answers = new[] { Text("as saved") } }));
        }

        var reviews = 0;
        a.App.Moodle.Answers["mod_quiz_get_attempt_review"] = _ =>
        {
            reviews++;
            return LabAttempts.Call("mod_quiz_get_attempt_review", "alltypes all pages");
        };
        (a.Lab.Open(99)["state"], a.Lab.Open(99)["timefinish"]) = ("finished", a.Now.ToUnixTimeSeconds());
        Assert.Empty((await a.Finished(new { timeUp = true, answers = new[] { Text(seen ? "as saved" : posted) } }, attempt)).LeftOut);
        Assert.Equal(seen ? 0 : 1, reviews);
        Assert.Equal([5], (await a.Finished(new { timeUp = true, answers = new[] { Text("typed since") } }, attempt)).LeftOut);

        // A review that can't be read doesn't tell: named, as before.
        a.App.Moodle.Answers["mod_quiz_get_attempt_review"] = _ => LabForums.Error("noreview");
        Assert.Equal(seen ? [] : [5], (await a.Finished(new { timeUp = true, answers = new[] { Text(seen ? "as saved" : posted) } }, attempt)).LeftOut);
        Assert.Empty(a.App.Moodle.CallsOf("mod_quiz_process_attempt"));
    }

    private static async Task<HttpResponseMessage> Attach(Attempt a, int sequenceCheck, params (string Name, byte[] Bytes)[] files)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(sequenceCheck.ToString(CultureInfo.InvariantCulture)), "sequenceCheck" },
            { new StringContent(a.Now.ToString("O", CultureInfo.InvariantCulture)), "typedAt" },
            { new StringContent(JsonSerializer.Serialize(files.Select(f => new { name = f.Name, bytes = f.Bytes.Length }))), "files" },
        };
        foreach (var (name, bytes) in files)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "file", name);
        }

        var request = new HttpRequestMessage(HttpMethod.Put, "/me/campus-virtual/quizzes/120/attempts/107/attachments/1") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", a.Student.AccessToken);
        return await a.App.Accounts.Client.SendAsync(request);
    }
}
