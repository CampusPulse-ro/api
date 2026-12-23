using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's quizzes (C2, course 4): ids, course modules and the labels their fixtures were recorded under.</summary>
public static class LabQuizzes
{
    public static readonly Dictionary<long, (long Cmid, string Label)> ById = new()
    {
        [1] = (109, "alltypes"),
        [2] = (110, "onepage"),
        [3] = (111, "sequential"),
        [4] = (112, "timed"),
        [5] = (113, "password"),
        [6] = (114, "interactive"),
        [7] = (115, "immediate"),
        [8] = (116, "twoattempts"),
        [10] = (118, "closed"),
        [11] = (119, "notopen"),
        [12] = (120, "essayfiles"),
        [14] = (173, "securewindow"),
    };

    /// <summary>When the fixtures were recorded (2026-12-07): the quizzes' dates are relative to it.</summary>
    public static readonly DateTimeOffset Recorded = new(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);

    public static JsonElement Settings(long quizId) =>
        LabFixtures.Element("mod_quiz_get_quizzes_by_courses").GetProperty("quizzes").EnumerateArray().Single(q => q.GetProperty("id").GetInt64() == quizId);

    public static JsonNode Labelled(string function, string label)
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Moodle", function + ".json")))!;
        var call = document["calls"]!.AsArray().LastOrDefault(c => ((string?)c!["label"] ?? "").StartsWith(label, StringComparison.Ordinal));
        return call?["response"]!.DeepClone() ?? throw new InvalidOperationException($"No {function} recorded for {label}.");
    }

    private static readonly HashSet<string> TimeFields = new(StringComparer.Ordinal)
    {
        "timeopen", "timeclose", "timestart", "timefinish", "timemodified", "timemodifiedoffline", "endtime",
    };

    /// <summary>The recorded answer with its times moved by <paramref name="seconds"/>: a quiz open when recorded is open now.</summary>
    public static JsonNode? Shifted(JsonNode? node, long seconds)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                {
                    if (TimeFields.Contains(key) && value is JsonValue v && v.TryGetValue<long>(out var t) && t > 0)
                    {
                        o[key] = t + seconds;
                    }
                    else
                    {
                        Shifted(value, seconds);
                    }
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    Shifted(item, seconds);
                }

                break;
        }

        return node;
    }

    /// <summary>Makes <paramref name="moodle"/> answer the lab's quizzes as recorded for student1, their times moved so
    /// that now is when they were recorded (the app's clock is the real one: its tokens are checked against it).</summary>
    public static void Use(FakeMoodle moodle)
    {
        var offset = (long)Math.Round((DateTimeOffset.UtcNow - Recorded).TotalSeconds);
        JsonNode Moved(JsonNode node) => Shifted(node, offset)!;
        string LabelOf(IReadOnlyDictionary<string, string> fields) => ById[long.Parse(fields["quizid"])].Label;
        moodle.Answers["core_course_get_course_module"] = fields =>
        {
            var cmid = long.Parse(fields["cmid"]);
            var quiz = ById.FirstOrDefault(q => q.Value.Cmid == cmid);
            return quiz.Value.Label is null
                ? LabForums.Error("invalidcoursemodule")
                : new JsonObject
                {
                    ["cm"] = new JsonObject { ["id"] = cmid, ["course"] = 4, ["modname"] = "quiz", ["name"] = quiz.Value.Label, ["instance"] = quiz.Key },
                    ["warnings"] = new JsonArray(),
                };
        };
        moodle.Answers["mod_quiz_get_quizzes_by_courses"] = _ => Moved(LabFixtures.Response("mod_quiz_get_quizzes_by_courses"));
        moodle.Answers["mod_quiz_get_quiz_access_information"] = fields => Labelled("mod_quiz_get_quiz_access_information", LabelOf(fields));
        moodle.Answers["mod_quiz_get_attempt_access_information"] = fields => Moved(Labelled("mod_quiz_get_attempt_access_information", LabelOf(fields)));
        moodle.Answers["mod_quiz_get_quiz_required_qtypes"] = fields => fields["quizid"] == "1"
            ? LabFixtures.Response("mod_quiz_get_quiz_required_qtypes")
            : new JsonObject { ["questiontypes"] = new JsonArray("multichoice", "truefalse", "ordering"), ["warnings"] = new JsonArray() };
        moodle.Answers["mod_quiz_get_user_attempts"] = fields => Moved(Labelled("mod_quiz_get_user_attempts", LabelOf(fields)));
        moodle.Answers["mod_quiz_get_user_best_grade"] = _ => new JsonObject { ["hasgrade"] = false, ["warnings"] = new JsonArray() };
        moodle.Answers["mod_quiz_get_quiz_feedback_for_grade"] = _ => LabFixtures.Response("mod_quiz_get_quiz_feedback_for_grade");
        moodle.Answers["mod_quiz_get_attempt_review"] = fields => fields["attemptid"] switch
        {
            "99" => Moved(Labelled("mod_quiz_get_attempt_review", "alltypes")),
            "105" => Labelled("mod_quiz_get_attempt_review", "twoattempts review 1"),
            "107" => Moved(Labelled("mod_quiz_get_attempt_review", "essayfiles")),
            _ => LabForums.Error("invalidrecord"),
        };
    }
}

/// <summary>Quiz rules, review windows and the review's question HTML, against the lab's recorded answers.</summary>
public sealed class CampusVirtualQuizRulesTests
{
    private static readonly DateTimeOffset Now = LabQuizzes.Recorded;

    [Fact]
    public void Rules_come_from_the_settings_and_the_active_access_rules()
    {
        var secure = QuizRules.Rules(LabQuizzes.Settings(14), ["quizaccess_openclosedate", "quizaccess_securewindow", "quizaccess_timelimit"]);
        Assert.Equal((true, 600, false, (bool?)false), (secure.SecureWindow, secure.TimeLimitSeconds, secure.Password, secure.Sequential));
        Assert.True(QuizRules.Rules(LabQuizzes.Settings(5), ["quizaccess_password"]).Password);
        Assert.True(QuizRules.Rules(LabQuizzes.Settings(3), []).Sequential);
        Assert.Equal((CampusVirtualQuizOverdue?)CampusVirtualQuizOverdue.AutoSubmit, QuizRules.Rules(LabQuizzes.Settings(1), []).Overdue);

        // Closed: Moodle hides navigation, overdue handling and review settings; nothing is guessed.
        var closed = QuizRules.Rules(LabQuizzes.Settings(10), ["quizaccess_numattempts"]);
        Assert.Equal(((bool?)null, (CampusVirtualQuizOverdue?)null, (int?)1), (closed.Sequential, closed.Overdue, closed.AttemptsAllowed));
        Assert.True(QuizRules.Rules(LabQuizzes.Settings(10), ["quizaccess_seb"]).SafeExamBrowser);
    }

    [Fact]
    public void A_review_opens_as_the_quiz_review_options_say()
    {
        var closes = Now + TimeSpan.FromDays(5);
        // Every time (the lab's default): right after, later, after close.
        Assert.Equal(((bool?)true, (DateTimeOffset?)null), QuizRules.Review(69904, true, Now - TimeSpan.FromSeconds(30), closes, Now));
        Assert.Equal(((bool?)true, (DateTimeOffset?)null), QuizRules.Review(69904, true, Now - TimeSpan.FromHours(1), closes, Now));
        // "Only after the quiz closes" (twoattempts: during + after close): later while open, then after close.
        Assert.Equal(((bool?)false, (DateTimeOffset?)closes), QuizRules.Review(65552, true, Now - TimeSpan.FromHours(1), closes, Now));
        Assert.Equal(((bool?)true, (DateTimeOffset?)null), QuizRules.Review(65552, true, Now - TimeSpan.FromHours(1), closes, closes + TimeSpan.FromMinutes(1)));
        // Never after the attempt; unknown settings; no review capability; not finished.
        Assert.Equal(((bool?)false, (DateTimeOffset?)null), QuizRules.Review(QuizRules.During, true, Now - TimeSpan.FromHours(1), closes, Now));
        Assert.Equal(((bool?)null, (DateTimeOffset?)null), QuizRules.Review(null, true, Now - TimeSpan.FromHours(1), closes, Now));
        Assert.Equal(((bool?)false, (DateTimeOffset?)null), QuizRules.Review(69904, false, Now - TimeSpan.FromHours(1), closes, Now));
        Assert.Equal(((bool?)false, (DateTimeOffset?)null), QuizRules.Review(69904, true, null, closes, Now));
    }

    private static Dictionary<int, (string Type, string Html)> Recorded() =>
        LabQuizzes.Labelled("mod_quiz_get_attempt_review", "alltypes")["questions"]!.AsArray()
            .ToDictionary(q => (int)q!["slot"]!, q => ((string)q!["type"]!, (string)q["html"]!));

    [Fact]
    public void A_reviewed_question_becomes_its_text_response_feedback_and_right_answer()
    {
        var questions = Recorded();
        (string Text, CampusVirtualQuizResponse Response, string Feedback, string? Right) Parse(int slot) =>
            QuizReviewHtml.Parse(questions[slot].Type, questions[slot].Html, html => html.Trim());

        var one = Parse(2);
        Assert.Equal("<div class=\"clearfix\">Which is the oddest number?</div>", one.Text);
        Assert.Equal(CampusVirtualQuizResponseKind.OneChoice, one.Response.Kind);
        Assert.Equal([("1.", "Three", true, (bool?)false), ("2.", "Two", false, null), ("3.", "One", false, null), ("4.", "Four", false, null)],
            one.Response.Choices!.Select(c => (c.Label, c.Html, c.Selected, c.Correct)));
        Assert.Contains("That is not right at all.", one.Feedback);
        Assert.Contains("The oddest number is One.", one.Feedback);
        Assert.Equal("Răspunsul corect este: One", one.Right);

        Assert.Equal(CampusVirtualQuizResponseKind.SeveralChoices, Parse(3).Response.Kind);
        Assert.Equal([("Adevărat", true, (bool?)true), ("Fals", false, null)],
            Parse(4).Response.Choices!.Select(c => (c.Html, c.Selected, c.Correct)));

        var shortAnswer = Parse(5);
        Assert.Equal("frog", shortAnswer.Response.Text);
        Assert.Contains("Name an amphibian:", shortAnswer.Text);
        Assert.DoesNotContain("<input", shortAnswer.Text);
        Assert.Equal(("29.7", "cm"), (Parse(7).Response.Text, Parse(7).Response.Unit));
        Assert.Contains("<strong>bold</strong>", Parse(8).Response.EssayHtml);

        var match = Parse(11).Response.Matches!;
        Assert.Equal(("newt", "insect", (bool?)false), (match[0].StemHtml, match[0].Chosen, match[0].Correct));
        Assert.Equal(["insect", "amphibian", "mammal"], match[0].Options);

        var order = Parse(21);
        Assert.Equal(CampusVirtualQuizResponseKind.Ordering, order.Response.Kind);
        Assert.Contains("Learning", order.Response.Order!);
        Assert.DoesNotContain("sortablelist", order.Text);

        Assert.Equal(CampusVirtualQuizResponseKind.None, Parse(1).Response.Kind);
        Assert.Equal(CampusVirtualQuizResponseKind.Html, Parse(16).Response.Kind); // drag markers: Moodle's own, read-only
    }

    [Fact]
    public void The_words_a_student_dragged_are_in_their_gaps()
    {
        static string Response(string html) => System.Text.RegularExpressions.Regex.Replace(
            QuizReviewHtml.Parse("ddwtos", html, h => h).Response.Html!, "\\s+", " ");

        // The lab's answer: the second word of group 1, a number group 2 doesn't have, and the first word of group 3.
        var recorded = Recorded()[13].Html;
        var html = Response(recorded);
        Assert.Contains("The <select disabled=\"disabled\"><option selected=\"selected\">slow</option></select> brown "
            + "<select disabled=\"disabled\"></select> jumped over the <select disabled=\"disabled\"><option selected=\"selected\">lazy</option></select> dog.",
            html.Replace("  ", " ", StringComparison.Ordinal), StringComparison.Ordinal);
        // The words left are the ones they didn't use.
        var unused = html[html.IndexOf("answercontainer", StringComparison.Ordinal)..];
        Assert.All(new[] { "quick", "fox", "dog", "assiduous" }, word => Assert.Contains($">{word}</span>", unused, StringComparison.Ordinal));
        Assert.All(new[] { "slow", "lazy" }, word => Assert.DoesNotContain($">{word}</span>", unused, StringComparison.Ordinal));

        // Never answered: every gap is empty, and no word is missing from the list.
        var blank = Response(System.Text.RegularExpressions.Regex.Replace(recorded, "(class=\"placeinput[^>]*value=)\"\\d+\"", "$1\"0\""));
        Assert.Equal(3, blank.Split("<select disabled=\"disabled\"></select>").Length - 1);
        Assert.Contains(">slow</span>", blank, StringComparison.Ordinal);

        // A word that can be used again stays in the list; a picture goes in as it is.
        var infinite = Response(recorded.Replace("choice2 group1\">slow", "choice2 group1 infinite\">slow", StringComparison.Ordinal)
            .Replace("choice1 group3\">lazy", "choice1 group3\"><img src=\"lazy.png\" alt=\"\">", StringComparison.Ordinal));
        Assert.Contains(">slow</option>", infinite, StringComparison.Ordinal);
        Assert.Contains(">slow</span>", infinite, StringComparison.Ordinal);
        Assert.Equal(1, infinite.Split("lazy.png").Length - 1);
    }

    [Fact]
    public void Nothing_of_moodles_page_machinery_reaches_the_client()
    {
        foreach (var (slot, (type, html)) in Recorded())
        {
            var (text, response, feedback, right) = QuizReviewHtml.Parse(type, html, h => h);
            var all = string.Join("\n", text, feedback, right, response.Html, response.EssayHtml,
                string.Join("\n", response.Choices?.Select(c => c.Html) ?? []));
            Assert.False(all.Contains("<script", StringComparison.Ordinal), $"slot {slot}");
            Assert.False(all.Contains("questionflag", StringComparison.Ordinal), $"slot {slot}");
            Assert.False(all.Contains("type=\"hidden\"", StringComparison.Ordinal), $"slot {slot}");
            Assert.False(all.Contains("sesskey", StringComparison.Ordinal), $"slot {slot}");
        }
    }
}

/// <summary>The quiz endpoints against the lab's recorded answers (student1, Moodle id 3).</summary>
public sealed class CampusVirtualQuizzesApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private CampusVirtualApp Lab(IReadOnlyDictionary<string, string>? settings = null)
    {
        var app = new CampusVirtualApp(factory, settings: settings, baseUrl: LabFixtures.Site);
        LabFixtures.Use(app.Moodle);
        LabQuizzes.Use(app.Moodle);
        return app;
    }

    [PostgresFact]
    public async Task A_secure_window_quiz_is_taken_in_the_app_with_the_window_for_the_client_to_enforce()
    {
        using var app = Lab();
        var student = await app.ConnectedStudent(moodleUserId: 3);

        var quiz = await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/173"));
        Assert.Equal((CampusVirtualQuizAttemptMode.InApp, (CampusVirtualQuizAttemptReason?)null, true), (quiz.AttemptMode, quiz.Reason, quiz.Rules.SecureWindow));
        Assert.Equal(new CampusVirtualQuizRestrictions(SecureWindow: true, OpenBook: false), quiz.Restrictions);
        Assert.Equal((CampusVirtualQuizState.Open, true, 600, 4L), (quiz.State, quiz.CanStart, quiz.Rules.TimeLimitSeconds, quiz.CourseId));
        Assert.Equal(["Limită de timp: 10 min"], quiz.AccessRules);
        Assert.Equal(LabFixtures.Site + "/mod/quiz/view.php?id=173", quiz.CvUrl);

        // Every function read; nothing viewed, the student's own attempts and grade asked for by their own id.
        Assert.DoesNotContain(app.Moodle.Functions, f => f.Contains("_view_", StringComparison.Ordinal));
        Assert.All(app.Moodle.CallsOf("mod_quiz_get_user_attempts").Concat(app.Moodle.CallsOf("mod_quiz_get_user_best_grade")),
            c => Assert.Equal("3", c.Fields["userid"]));
    }

    [PostgresFact]
    public async Task The_server_can_keep_secure_window_quizzes_on_campus_virtual_or_make_them_open_book()
    {
        using (var kept = Lab(new Dictionary<string, string> { ["CampusVirtual:SecureWindowQuizzes"] = "CampusVirtual" }))
        {
            var student = await kept.ConnectedStudent(moodleUserId: 3);
            var quiz = await kept.Read<CampusVirtualQuiz>(await kept.Get(student, "/me/campus-virtual/quizzes/173"));
            Assert.Equal((CampusVirtualQuizAttemptMode.CampusVirtual, (CampusVirtualQuizAttemptReason?)CampusVirtualQuizAttemptReason.SecureWindow),
                (quiz.AttemptMode, quiz.Reason));
            Assert.Equal(new CampusVirtualQuizRestrictions(false, false), quiz.Restrictions);
        }

        using var openBook = Lab(new Dictionary<string, string> { ["CampusVirtual:QuizOpenBook"] = "true" });
        var other = await openBook.ConnectedStudent(moodleUserId: 3);
        var open = await openBook.Read<CampusVirtualQuiz>(await openBook.Get(other, "/me/campus-virtual/quizzes/173"));
        Assert.Equal((CampusVirtualQuizAttemptMode.InApp, new CampusVirtualQuizRestrictions(SecureWindow: false, OpenBook: true)),
            (open.AttemptMode, open.Restrictions));
    }

    [PostgresFact]
    public async Task Where_an_attempt_is_taken_and_why_not_now()
    {
        using var app = Lab();
        var student = await app.ConnectedStudent(moodleUserId: 3);

        var allTypes = await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/109"));
        Assert.Equal((CampusVirtualQuizAttemptReason?)CampusVirtualQuizAttemptReason.UnsupportedTypes, allTypes.Reason);
        Assert.Equal(["ddimageortext", "ddmarker"], allTypes.UnsupportedTypes);

        // Every type drawn, no secure window: taken in the app.
        var sequential = await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/111"));
        Assert.Equal((CampusVirtualQuizAttemptMode.InApp, (CampusVirtualQuizAttemptReason?)null, (bool?)true),
            (sequential.AttemptMode, sequential.Reason, sequential.Rules.Sequential));

        var closed = await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/118"));
        Assert.Equal((CampusVirtualQuizState.Closed, false), (closed.State, closed.CanStart));
        Assert.Equal(["Acest test nu este disponibil acum."], closed.PreventReasons);
        Assert.Null(closed.Rules.Sequential);

        Assert.Equal(CampusVirtualQuizState.NotOpen, (await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/119"))).State);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/quizzes/48")).StatusCode); // not a quiz
    }

    [PostgresFact]
    public async Task Attempts_say_when_their_review_opens_and_a_review_comes_question_by_question()
    {
        using var app = Lab();
        var student = await app.ConnectedStudent(moodleUserId: 3);

        // Review only after the quiz closes: two finished attempts, their review opens at the close.
        var two = await app.Read<CampusVirtualQuiz>(await app.Get(student, "/me/campus-virtual/quizzes/116"));
        Assert.Equal([(1, CampusVirtualQuizAttemptState.Finished, (bool?)false), (2, CampusVirtualQuizAttemptState.Finished, (bool?)false)],
            two.Attempts.Select(a => (a.Number, a.State, a.ReviewAvailable)));
        Assert.All(two.Attempts, a => Assert.Equal(two.ClosesAt, a.ReviewOpensAt));
        var (status, type, _) = await CampusVirtualApp.ProblemOf(await app.Get(student, "/me/campus-virtual/quizzes/116/attempts/105/review"));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-review-unavailable"), (status, type));

        var review = await app.Read<CampusVirtualQuizReview>(await app.Get(student, "/me/campus-virtual/quizzes/109/attempts/99/review"));
        Assert.Equal((99L, 1, 21), (review.AttemptId, review.Number, review.Questions.Count));
        var first = review.Questions.Single(q => q.Slot == 2);
        Assert.Equal(("1", CampusVirtualQuestionState.Incorrect, (double?)0, 1d), (first.Number, first.State, first.Mark, first.MaxMark));
        Assert.Equal((CampusVirtualQuestionState.Partial, (double?)0.5), (review.Questions.Single(q => q.Slot == 3).State, review.Questions.Single(q => q.Slot == 3).Mark));
        Assert.Equal(CampusVirtualQuestionState.NeedsGrading, review.Questions.Single(q => q.Slot == 8).State);
        Assert.Equal(CampusVirtualQuestionState.Info, review.Questions.Single(q => q.Slot == 1).State);
        // A calculated multichoice that Moodle numbers "ERR" (a numbering style it doesn't know): no label.
        Assert.Equal([("", "5,5 + 5,5", true), ("", "5,5 - 5,5", false)],
            review.Questions.Single(q => q.Slot == 20).Response.Choices!.Take(2).Select(c => (c.Label, c.Html, c.Selected)));
        Assert.Equal(["1.", "2.", "3.", "4."], first.Response.Choices!.Select(c => c.Label));

        // An attempt of another quiz isn't this one's.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/quizzes/116/attempts/99/review")).StatusCode);
    }

    [PostgresFact]
    public async Task An_essays_attachments_open_through_the_file_proxy()
    {
        using var app = Lab();
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var review = await app.Read<CampusVirtualQuizReview>(await app.Get(student, "/me/campus-virtual/quizzes/120/attempts/107/review"));

        var files = review.Questions.Single(q => q.Slot == 1).Files;
        Assert.Equal(["diagram.png", "Lab 1 - Statement.pdf"], files.Select(f => f.Name));
        const string pdf = "/webservice/pluginfile.php/143/question/response_attachments/107/1/2076/Lab%201%20-%20Statement.pdf?forcedownload=1";
        app.Moodle.FileBytes[pdf] = ("%PDF-1.4 x"u8.ToArray(), "application/pdf");
        var file = await app.Get(student, $"/me/campus-virtual/files/{files[1].FileId}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode); // Moodle's bare /pluginfile.php/ link, fetched through the web service one
    }
}

/// <summary>The quiz policy's settings (<c>CampusVirtual__SecureWindowQuizzes</c>, <c>__QuizOpenBook</c>): a value it doesn't
/// know stops the API at startup rather than fall back silently.</summary>
public sealed class CampusVirtualQuizPolicyTests
{
    private sealed class Factory(string secureWindowQuizzes) : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=2");
            builder.UseSetting("Reminders:Enabled", "false");
            builder.UseSetting("CampusVirtual:SecureWindowQuizzes", secureWindowQuizzes);
        }
    }

    [Fact]
    public void An_unknown_value_stops_the_api_and_a_known_one_starts_it()
    {
        using (var wrong = new Factory("Elsewhere"))
        {
            Assert.ThrowsAny<Exception>(() => wrong.CreateClient());
        }

        using var right = new Factory("CampusVirtual");
        right.CreateClient();
        var policy = right.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CampusVirtualQuizPolicy>>().Value;
        Assert.Equal((CampusVirtualSecureWindowQuizzes.CampusVirtual, false), (policy.SecureWindowQuizzes, policy.QuizOpenBook));
    }
}
