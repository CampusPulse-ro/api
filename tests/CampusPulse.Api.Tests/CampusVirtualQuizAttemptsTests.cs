using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>
/// The lab's recorded attempts (student1, Moodle id 3; <c>quiz/mod_quiz_*</c> fixtures, scripts left out), and a fake of the
/// attempt functions that keeps the state a test changes: attempts started, the current page of a sequential one, a Check
/// done, finished ones; every write's fields kept for the test to read.
/// </summary>
public sealed class LabAttempts
{
    /// <summary>Recorded attempt id → its quiz's label, and how its pages were recorded.</summary>
    public static readonly Dictionary<long, (long QuizId, string Label)> Attempts = new()
    {
        [99] = (1, "alltypes"),
        [100] = (2, "onepage"),
        [101] = (3, "sequential"),
        [102] = (5, "password, right"),
        [103] = (4, "timed, no preflight"),
        [104] = (6, "interactive"),
        [107] = (12, "essayfiles"),
    };

    public const string Password = "lab-quiz-pass";

    private readonly FakeMoodle _moodle;
    private readonly long _offset;
    private readonly Dictionary<long, JsonObject> _open = [];
    private readonly HashSet<long> _checked = [];

    public static JsonNode Call(string function, string label)
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Moodle", function + ".json")))!;
        var call = document["calls"]!.AsArray().FirstOrDefault(c => (string?)c!["label"] == label)
            ?? throw new InvalidOperationException($"No {function} recorded as {label}.");
        return call["response"]!.DeepClone();
    }

    /// <summary>A recorded page: <c>alltypes page 3</c>, <c>sequential page 0</c>…</summary>
    public static JsonNode Page(string label) => Call("mod_quiz_get_attempt_data", label);

    /// <summary>What the lab posted for each question type (<c>quiz-questions/</c>).</summary>
    public static IReadOnlyList<(string Type, int Slot, int Page, IReadOnlyList<(string Name, string Value)> Posted)> Posted() =>
        [.. Call("quiz_questions_posted", "what the lab posted per type").AsArray().Select(q => ((string)q!["qtype"]!, (int)q["slot"]!, (int)q["page"]!,
            (IReadOnlyList<(string, string)>)[.. q["posted"]!.AsArray().Select(p => ((string)p!["name"]!, (string)p["value"]!))]))];

    /// <summary>The fields the writes of <paramref name="function"/> sent, as name → value, in order.</summary>
    public IReadOnlyList<IReadOnlyList<(string Name, string Value)>> Sent(string function) =>
        [.. _moodle.CallsOf(function).Select(c => (IReadOnlyList<(string, string)>)[.. c.Fields.Where(f => f.Key.StartsWith("data[", StringComparison.Ordinal)
            && f.Key.EndsWith("[name]", StringComparison.Ordinal)).Select(f => (f.Value, c.Fields[f.Key.Replace("[name]", "[value]", StringComparison.Ordinal)]))])];

    /// <summary>Slot → when Moodle last changed it (a save elsewhere), put in every read.</summary>
    public Dictionary<int, long> LastAction { get; } = [];

    /// <summary>The slots Moodle has an answer to (saved elsewhere), whatever was recorded.</summary>
    public HashSet<int> Answered { get; } = [];

    /// <summary>The attempt in progress the fake keeps for <paramref name="attemptId"/> (to move its times).</summary>
    public JsonObject Open(long attemptId) => _open[attemptId];

    public LabAttempts(FakeMoodle moodle)
    {
        _moodle = moodle;
        _offset = (long)Math.Round((moodle.Now() - LabQuizzes.Recorded).TotalSeconds);
        LabFixtures.Use(moodle);
        LabQuizzes.Use(moodle);
        var users = moodle.Answers["mod_quiz_get_user_attempts"];
        moodle.Answers["mod_quiz_get_user_attempts"] = fields =>
        {
            var quiz = long.Parse(fields["quizid"]);
            var mine = _open.Values.Where(a => (long)a["quiz"]! == quiz).ToList();
            return mine.Count == 0 ? users(fields)
                : new JsonObject { ["attempts"] = new JsonArray([.. mine.Select(a => a.DeepClone())]), ["warnings"] = new JsonArray() };
        };
        // Only the supported types, so the quizzes run in the app (the every-type quizzes' dd questions are read, never answered).
        moodle.Answers["mod_quiz_get_quiz_required_qtypes"] = fields => fields["quizid"] == "14"
            ? new JsonObject { ["questiontypes"] = new JsonArray("multichoice"), ["warnings"] = new JsonArray() }
            : new JsonObject { ["questiontypes"] = new JsonArray("multichoice", "truefalse", "essay", "ordering"), ["warnings"] = new JsonArray() };
        moodle.Answers["mod_quiz_start_attempt"] = Start;
        moodle.Answers["mod_quiz_get_attempt_data"] = Data;
        var newAttempt = moodle.Answers["mod_quiz_get_attempt_access_information"];
        moodle.Answers["mod_quiz_get_attempt_access_information"] = fields =>
        {
            foreach (var attempt in _open.Values.Where(a => (long)a["quiz"]! == long.Parse(fields["quizid"])))
            {
                LookAt(attempt);
            }

            return newAttempt(fields);
        };
        moodle.Answers["mod_quiz_save_attempt"] = fields => Guarded(fields) ?? new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        moodle.Answers["mod_quiz_process_attempt"] = Process;
        moodle.Answers["mod_quiz_view_attempt"] = fields =>
        {
            if (Guarded(fields) is { } refused)
            {
                return refused;
            }

            var attempt = _open[long.Parse(fields["attemptid"])];
            attempt["currentpage"] = int.Parse(fields["page"]);
            return new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        };
        moodle.Answers["mod_quiz_get_attempt_summary"] = fields => Guarded(fields) ?? (fields["attemptid"] == "101"
            ? Call("mod_quiz_get_attempt_summary", "sequential") : Call("mod_quiz_get_attempt_summary", "alltypes"));
        moodle.Answers["core_question_update_flag"] = _ => new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        moodle.Answers["core_files_get_unused_draft_itemid"] = _ => new JsonObject { ["itemid"] = 912345678, ["warnings"] = new JsonArray() };
    }

    private JsonNode Moved(JsonNode node) => LabQuizzes.Shifted(node, _offset)!;

    /// <summary>The recorded start for the quiz, kept as in progress; Moodle's own refusals for a password quiz.</summary>
    private JsonNode? Start(IReadOnlyDictionary<string, string> fields)
    {
        var quiz = long.Parse(fields["quizid"]);
        if (quiz == 5 && fields.GetValueOrDefault("preflightdata[0][value]") != Password)
        {
            return Call("mod_quiz_start_attempt", "password, wrong");
        }

        if (_open.Values.Any(a => (long)a["quiz"]! == quiz))
        {
            return LabForums.Error("attemptstillinprogress");
        }

        var (id, (_, label)) = Attempts.First(a => a.Value.QuizId == quiz);
        var started = Moved(Call("mod_quiz_start_attempt", label));
        var attempt = started["attempt"]!.AsObject();
        var later = Now - (long)attempt["timestart"]!; // it starts now, and its deadline moves with the start
        attempt["timestart"] = Now;
        if ((long?)attempt["timecheckstate"] is > 0 and var check)
        {
            attempt["timecheckstate"] = check + _offset + later;
        }

        _open[id] = attempt;
        return started;
    }

    /// <summary>A password quiz's attempt refuses a call without it; a closed one refuses everything.</summary>
    private JsonNode? Guarded(IReadOnlyDictionary<string, string> fields)
    {
        var attempt = long.Parse(fields["attemptid"]);
        if (attempt == 102 && fields.GetValueOrDefault("preflightdata[0][value]") != Password)
        {
            return Call("mod_quiz_start_attempt", "password, wrong");
        }

        if (!_open.TryGetValue(attempt, out var open))
        {
            return null;
        }

        LookAt(open);
        return (string?)open["state"] switch
        {
            "finished" or "abandoned" => LabForums.Error("attemptalreadyclosed"),
            "overdue" => LabForums.Error("stateoverdue"),
            _ => null,
        };
    }

    /// <summary>What a quiz does with an attempt whose time is up, as its settings say it (a test changes them): <c>autosubmit</c>,
    /// <c>graceperiod</c> (<see cref="Grace"/> seconds) or <c>autoabandon</c>.</summary>
    public string Overdue { get; set; } = "autosubmit";

    public const int Grace = 600;

    /// <summary>The slots whose answers got into the attempt at its hand-in.</summary>
    public List<int> GotIn { get; } = [];

    /// <summary>Slot → its sequence check now, when it was submitted somewhere else since the recorded page.</summary>
    public Dictionary<int, int> Sequence { get; } = [];

    /// <summary>Whether something looked at an attempt after its time and so ended it, or began its grace period.</summary>
    public bool EndedByALook { get; private set; }

    private long Now => _moodle.Now().ToUnixTimeSeconds();

    private static long? EndOf(JsonObject attempt) => (long?)attempt["ends"] ?? ((long?)attempt["timecheckstate"] is > 0 and var check ? check : null);

    /// <summary>The attempt's time is up <paramref name="after"/> from the app's now (before it, when negative).</summary>
    public void Ends(long attemptId, TimeSpan after)
    {
        var attempt = _open[attemptId];
        attempt["ends"] = (_moodle.Now() + after).ToUnixTimeSeconds();
        (attempt["timecheckstate"], attempt["timestart"]) = ((long)attempt["ends"]!, (long)attempt["ends"]! - 300);
    }

    /// <summary>Moodle's <c>handle_if_time_expired</c>: any call that looks at an attempt after its time ends it, without what is still on its
    /// way (measured on the lab, and read in its source).</summary>
    private void LookAt(JsonObject attempt)
    {
        if (EndOf(attempt) is not { } end || Now < end || (string?)attempt["state"] is "finished" or "abandoned")
        {
            return;
        }

        if ((string?)attempt["state"] == "overdue")
        {
            (attempt["state"], attempt["timecheckstate"]) = Now - end >= Grace ? ("abandoned", (JsonNode?)null) : ("overdue", end + Grace);
            return;
        }

        EndedByALook = true;
        (attempt["state"], attempt["timecheckstate"]) = Overdue switch
        {
            "graceperiod" => ("overdue", (JsonNode?)Now),
            "autoabandon" => ("abandoned", null),
            _ => ("finished", null),
        };
    }

    private JsonNode? Data(IReadOnlyDictionary<string, string> fields)
    {
        if (Guarded(fields) is { } refused)
        {
            return refused;
        }

        var attemptId = long.Parse(fields["attemptid"]);
        var page = int.Parse(fields["page"]);
        if (!_open.TryGetValue(attemptId, out var attempt))
        {
            return LabForums.Error("invalidrecord");
        }

        var current = (int)attempt["currentpage"]!;
        var label = Attempts[attemptId].Label.Split(',')[0];
        if (attemptId == 101 && (page < current || page > current + 1))
        {
            return Call("mod_quiz_get_attempt_data", "sequential jump ahead to page 2"); // Out of sequence access
        }

        var recorded = attemptId switch
        {
            101 when page == current + 1 => "sequential next page 1 before answering 0",
            102 => "password, data with preflight",
            103 => "timed page 0 (endtime, timeleft)",
            104 => _checked.Contains(1) ? "interactive after Check (feedback, Try again)" : "interactive page 0",
            _ => $"{label} page {page}",
        };
        var data = Moved(Page(recorded));
        data["attempt"] = attempt.DeepClone();
        foreach (var question in data["questions"]!.AsArray().OfType<JsonObject>())
        {
            if (LastAction.TryGetValue((int)question["slot"]!, out var at))
            {
                question["lastactiontime"] = at;
            }

            if (Answered.Contains((int)question["slot"]!))
            {
                question.Remove("state");
                question["stateclass"] = "answersaved";
            }
        }

        return data;
    }

    /// <summary>Moodle's <c>process_attempt</c>: it doesn't look at the time before it takes the answers, takes them for a minute after the end, and
    /// takes none of them when one question was submitted since (its sequence check).</summary>
    private JsonNode? Process(IReadOnlyDictionary<string, string> fields)
    {
        var attemptId = long.Parse(fields["attemptid"]);
        if (attemptId == 102 && fields.GetValueOrDefault("preflightdata[0][value]") != Password)
        {
            return Call("mod_quiz_start_attempt", "password, wrong");
        }

        var attempt = _open[attemptId];
        if ((string?)attempt["state"] is "finished" or "abandoned")
        {
            return LabForums.Error("attemptalreadyclosed");
        }

        var end = EndOf(attempt);
        var (timeUp, tooLate) = (Now > end - 2, Now > end + 60);
        var finish = fields["finishattempt"] == "1" || (timeUp && Overdue != "graceperiod");
        var slots = new List<int>();
        foreach (var (key, name) in fields.Where(f => f.Key.StartsWith("data[", StringComparison.Ordinal) && f.Value.EndsWith("_:sequencecheck", StringComparison.Ordinal)))
        {
            var slot = int.Parse(name.Split(':')[1].Split('_')[0]);
            if (!tooLate && Sequence.TryGetValue(slot, out var now) && now.ToString() != fields[key.Replace("[name]", "[value]", StringComparison.Ordinal)])
            {
                return LabForums.Error("submissionoutofsequencefriendlymessage");
            }

            slots.Add(slot);
        }

        if (fields.Values.Contains("q104:1_-submit"))
        {
            _checked.Add(1);
        }

        if (fields.Values.Contains("q104:1_-tryagain"))
        {
            _checked.Remove(1);
        }

        if (!tooLate)
        {
            GotIn.AddRange(slots);
        }

        if (finish)
        {
            (attempt["state"], attempt["timefinish"], attempt["timecheckstate"]) = ("finished", Now, null);
        }
        else if (timeUp)
        {
            (attempt["state"], attempt["timecheckstate"]) = ("overdue", Now); // the moment, not the grace period's end
        }

        return new JsonObject { ["state"] = (string?)attempt["state"], ["warnings"] = new JsonArray() };
    }
}

/// <summary>Each question type of the lab, from Moodle's HTML to typed data and back to the fields Moodle takes, as the
/// lab posted them (<c>quiz-questions/</c>).</summary>
public sealed class CampusVirtualQuizQuestionTests
{
    private static (JsonNode Raw, ParsedQuizQuestion Parsed) Question(string page, int slot)
    {
        var raw = LabAttempts.Page(page)["questions"]!.AsArray().Single(q => (int)q!["slot"]! == slot)!;
        return (raw, QuizQuestionHtml.Parse((string)raw["type"]!, (string)raw["html"]!, (string?)raw["settings"], html => html.Trim()));
    }

    private static ParsedQuizQuestion AllTypes(int slot) => Question($"alltypes page {slot - 1}", slot).Parsed;

    /// <summary>Moodle writes <c>ERR</c> as the numbering of a calculated multichoice whose numbering style it doesn't know
    /// (the lab's question 17 of quiz 188, recorded): no label, as with no numbering; a multichoice keeps "1.".</summary>
    [Fact]
    public void A_choices_numbering_moodle_couldnt_write_is_no_label()
    {
        var calculated = AllTypes(20).Input!;
        Assert.Equal(CampusVirtualQuizInputKind.OneChoice, calculated.Kind);
        Assert.Equal([("", "5,5 + 5,5"), ("", "5,5 - 5,5"), ("", "*")], calculated.Options!.Select(o => (o.Label, o.Html)));
        Assert.Equal(["1.", "2.", "3.", "4."], AllTypes(2).Input!.Options!.Select(o => o.Label));
    }

    private static IReadOnlyList<(string Name, string Value)> Fields(ParsedQuizQuestion question, CampusVirtualQuizAnswer answer)
    {
        var (fields, problem) = QuizAnswers.Fields(question, answer);
        Assert.Null(problem);
        return [.. fields.Select(f => (f.Key, f.Value))];
    }

    private static CampusVirtualInputProblem Problem(ParsedQuizQuestion question, CampusVirtualQuizAnswer answer)
    {
        var (fields, problem) = QuizAnswers.Fields(question, answer);
        Assert.Empty(fields);
        return Assert.IsType<CampusVirtualInputProblem>(problem);
    }

    private static Dictionary<string, IReadOnlyList<string>> Parts(params (string Id, string[] Values)[] parts) =>
        parts.ToDictionary(p => p.Id, p => (IReadOnlyList<string>)p.Values);

    /// <summary>What the lab posted for a question, as the API takes it.</summary>
    private static CampusVirtualQuizAnswer PostedAnswer(ParsedQuizQuestion question, int slot, IReadOnlyList<(string Name, string Value)> posted)
    {
        string Value(string local) => posted.Single(p => p.Name == $"q99:{slot}_{local}").Value;
        var answer = new CampusVirtualQuizAnswer(slot, 1);
        return question.Input!.Kind switch
        {
            CampusVirtualQuizInputKind.OneChoice => answer with { Choice = Value("answer") },
            CampusVirtualQuizInputKind.SeveralChoices => answer with
            {
                Choices = [.. posted.Where(p => p.Name.Contains("_choice", StringComparison.Ordinal) && p.Value == "1").Select(p => p.Name.Split("_choice")[1])],
            },
            CampusVirtualQuizInputKind.Text => answer with
            {
                Text = Value("answer"),
                Unit = posted.Any(p => p.Name.EndsWith("_unit", StringComparison.Ordinal)) ? Value("unit") : null,
            },
            CampusVirtualQuizInputKind.Essay => answer with { Text = Value("answer") },
            CampusVirtualQuizInputKind.Matching => answer with { Parts = question.Input.Stems!.ToDictionary(s => s.Id, s => (IReadOnlyList<string>)[Value(s.Id)]) },
            CampusVirtualQuizInputKind.Ordering => answer with { Order = [.. Value(question.Form!.Fields[QuizQuestionForm.Answer]).Split(',')] },
            CampusVirtualQuizInputKind.Gaps when question.Input.Gaps![0].Kind == CampusVirtualQuizGapKind.Drop => answer with { Parts = Parts(("p1", ["2"]), ("p2", ["1"]), ("p3", ["1"])) },
            CampusVirtualQuizInputKind.Gaps => answer with
            {
                Parts = question.Input.Gaps!.ToDictionary(g => g.Id, g => (IReadOnlyList<string>)[Value(question.Form!.Fields[QuizQuestionForm.PartKey(g.Id)])]),
            },
            _ => answer,
        };
    }

    /// <summary>The answer the lab posted for each type, given as the API takes it, posts the same fields (less the flag, which
    /// writes never carry, and the sequence check, which the write adds).</summary>
    [Fact]
    public void Every_supported_type_posts_what_the_lab_posted()
    {
        foreach (var (type, slot, _, posted) in LabAttempts.Posted().Where(p => QuizRules.InAppTypes.Contains(p.Type)))
        {
            var question = AllTypes(slot);
            var answer = PostedAnswer(question, slot, posted);
            var expected = posted.Where(p => !p.Name.EndsWith(":flagged", StringComparison.Ordinal) && !p.Name.EndsWith(":sequencecheck", StringComparison.Ordinal))
                .ToList();
            var fields = Fields(question, answer);
            switch (type)
            {
                case "multichoice" when question.Input!.Kind == CampusVirtualQuizInputKind.SeveralChoices:
                    // Every choice is sent, unticked ones as 0 (Moodle's hidden field does the same on its page).
                    Assert.Equal([("q99:3_choice0", "1"), ("q99:3_choice1", "1"), ("q99:3_choice2", "0"), ("q99:3_choice3", "0")], fields);
                    break;
                case "ddwtos":
                    // The lab posted 3 for a place of a group with two words, which Moodle took as wrong; the API takes only words of the place's group.
                    Assert.Equal([("q99:13_p1", "2"), ("q99:13_p2", "1"), ("q99:13_p3", "1")], fields);
                    break;
                default:
                    Assert.Equal(expected, fields);
                    break;
            }
        }
    }

    /// <summary>The finished attempt's review says of each type whether an answer is in it (api#256): the one the lab posted is, another isn't.</summary>
    [Fact]
    public void A_review_says_whether_an_answer_is_in_it()
    {
        var review = LabAttempts.Call("mod_quiz_get_attempt_review", "alltypes all pages")["questions"]!.AsArray();
        foreach (var (type, slot, _, posted) in LabAttempts.Posted().Where(p => QuizRules.InAppTypes.Contains(p.Type) && p.Type != "description"))
        {
            var question = AllTypes(slot);
            var (answer, raw) = (PostedAnswer(question, slot, posted), review.Single(q => (int)q!["slot"]! == slot)!);
            bool Given(CampusVirtualQuizAnswer a) => QuizAnswers.IsGiven(type, (string)raw["html"]!, (string?)raw["settings"], a);
            // The lab posted a word of another group there, which the API doesn't take.
            Assert.True(type == "ddwtos" || Given(answer), $"{type}, question {slot}");
            CampusVirtualQuizAnswer? other = question.Input!.Kind switch
            {
                CampusVirtualQuizInputKind.OneChoice => answer with { Choice = question.Input.Options!.First(o => o.Value != answer.Choice).Value },
                CampusVirtualQuizInputKind.SeveralChoices => answer with { Choices = [] },
                CampusVirtualQuizInputKind.Text or CampusVirtualQuizInputKind.Essay => answer with { Text = answer.Text + " 7" },
                CampusVirtualQuizInputKind.Matching or CampusVirtualQuizInputKind.Gaps => answer with { Parts = Parts() },
                CampusVirtualQuizInputKind.Ordering => answer with { Order = [.. answer.Order!.Reverse()] },
                _ => null,
            };
            Assert.False(other is not null && Given(other), $"{type}, question {slot}: another answer");
        }
    }

    [Fact]
    public void Choices_keep_their_numbering_content_and_the_clear_choice()
    {
        var one = AllTypes(2).Input!;
        Assert.Equal((CampusVirtualQuizInputKind.OneChoice, true, false), (one.Kind, one.CanClear, one.ReadOnly));
        Assert.Equal([("0", "1.", "Three"), ("1", "2.", "Two"), ("2", "3.", "One"), ("3", "4.", "Four")], one.Options!.Select(o => (o.Value, o.Label, o.Html)));
        Assert.All(one.Options!, o => Assert.False(o.Selected)); // the -1 radio (no choice) is checked: it is "Clear my choice", not an option
        Assert.Equal([("q99:2_answer", "-1")], Fields(AllTypes(2), new CampusVirtualQuizAnswer(2, 1, Choice: null)));

        var trueFalse = AllTypes(4).Input!;
        Assert.Equal((CampusVirtualQuizInputKind.OneChoice, (bool?)false), (trueFalse.Kind, trueFalse.CanClear));
        Assert.Equal([("1", "Adevărat"), ("0", "Fals")], trueFalse.Options!.Select(o => (o.Value, o.Html)));
        Assert.Empty(QuizAnswers.Fields(AllTypes(4), new CampusVirtualQuizAnswer(4, 1)).Fields); // nothing chosen, nothing to clear

        var several = AllTypes(3).Input!;
        Assert.Equal(CampusVirtualQuizInputKind.SeveralChoices, several.Kind);
        Assert.Equal(["0", "1", "2", "3"], several.Options!.Select(o => o.Value));
        Assert.Equal(CampusVirtualQuizInputKind.OneChoice, AllTypes(20).Input!.Kind); // calculated multichoice

        Assert.Equal((CampusVirtualInputProblemKind.Answer, 2, "choice"), Problem(AllTypes(2), new CampusVirtualQuizAnswer(2, 1, Choice: "7")) is var p ? (p.Kind, p.Slot, p.Name) : default);
        Assert.Equal("choices", Problem(AllTypes(3), new CampusVirtualQuizAnswer(3, 1, Choices: ["0", "9"])).Name);
    }

    [Fact]
    public void A_blank_in_the_text_stays_in_place_and_units_are_offered()
    {
        var shortAnswer = AllTypes(5);
        Assert.Equal((CampusVirtualQuizInputKind.Text, (bool?)true, (int?)11), (shortAnswer.Input!.Kind, shortAnswer.Input.Inline, shortAnswer.Input.Size));
        Assert.Equal("<div class=\"clearfix\">Name an amphibian: <span data-cp-gap=\"answer\"></span></div>", shortAnswer.Html);

        var numerical = AllTypes(6).Input!;
        Assert.Equal(((bool?)false, (IReadOnlyList<string>?)null), (numerical.Inline, numerical.Units));
        var unit = AllTypes(7).Input!;
        Assert.Equal(["cm", "mm", "m"], unit.Units!);
        Assert.Equal(((string?)null, (bool?)false), (unit.Unit, unit.UnitsBefore));
        Assert.Equal("unit", Problem(AllTypes(7), new CampusVirtualQuizAnswer(7, 1, Text: "29,7", Unit: "km")).Name);
        Assert.Equal([("q99:7_answer", "29,7"), ("q99:7_unit", "mm")], Fields(AllTypes(7), new CampusVirtualQuizAnswer(7, 1, Text: "29,7", Unit: "mm")));
        Assert.Equal(CampusVirtualInputProblemKind.TooLong, Problem(AllTypes(5), new CampusVirtualQuizAnswer(5, 1, Text: new string('a', 10_001))).Kind);
        Assert.Equal(CampusVirtualQuizInputKind.Text, AllTypes(18).Input!.Kind);
        Assert.Equal(CampusVirtualQuizInputKind.Text, AllTypes(19).Input!.Kind);
    }

    [Fact]
    public void Essays_carry_their_format_limits_and_draft_areas()
    {
        var editor = AllTypes(8).Input!.Essay!;
        Assert.Equal((CampusVirtualQuizEssayFormat.Editor, true, 10, (CampusVirtualQuizAttachmentRules?)null), (editor.Format, editor.TextRequired, editor.Lines, editor.Attachments));

        var files = AllTypes(9);
        Assert.Equal(new CampusVirtualQuizAttachmentRules(3, 0, 0, [], false) with { Types = files.Input!.Essay!.Attachments!.Types }, files.Input.Essay.Attachments);
        Assert.Empty(files.Input.Essay.Attachments!.Types);
        // A text save carries the draft areas of the fresh read, or Moodle drops the text and the files (measured on the lab).
        Assert.Equal([("q99:9_answer", "<p>x</p>"), ("q99:9_answerformat", "1"), ("q99:9_answer:itemid", "338511134"), ("q99:9_attachments", "759732997")],
            Fields(files, new CampusVirtualQuizAnswer(9, 1, Text: "<p>x</p>")));
        Assert.Empty(QuizAnswers.Fields(files, new CampusVirtualQuizAnswer(9, 1)).Fields); // no text: nothing changes

        Assert.Equal(CampusVirtualQuizEssayFormat.Plain, AllTypes(10).Input!.Essay!.Format);
        Assert.DoesNotContain("filemanager", files.Html, StringComparison.Ordinal);
    }

    /// <summary>An attachments-only essay (<c>noinline</c>: no answer box) takes its files while its file area is there.</summary>
    [Fact]
    public void An_attachments_only_essay_takes_files_and_no_text()
    {
        var raw = LabAttempts.Page("alltypes page 8")["questions"]![0]!;
        // As Moodle renders a noinline essay: no answer box (nor its format and draft area), only the attachments.
        var html = System.Text.RegularExpressions.Regex.Replace((string)raw["html"]!, "<div class=\"answer\">.*?(?=<div class=\"attachments\">)", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.DoesNotContain("<textarea", html, StringComparison.Ordinal);
        var settings = ((string)raw["settings"]!).Replace("\"editorfilepicker\"", "\"noinline\"", StringComparison.Ordinal);
        var question = QuizQuestionHtml.Parse("essay", html, settings, h => h);
        Assert.Equal((CampusVirtualQuizEssayFormat.None, false), (question.Input!.Essay!.Format, question.Input.ReadOnly));
        Assert.Equal(3, question.Input.Essay.Attachments!.Max);
        Assert.Equal("text", Problem(question, new CampusVirtualQuizAnswer(9, 1, Text: "words")).Name);
        // It has no text to empty: nothing to send, and nothing wrong (CampusPulse-ro/api#215).
        foreach (var none in (string?[])["", " \n", null])
        {
            var empty = QuizAnswers.Fields(question, new CampusVirtualQuizAnswer(9, 1, Text: none));
            Assert.Equal((0, (CampusVirtualInputProblem?)null), (empty.Fields.Count, empty.Problem));
        }

        var (fields, problem) = QuizAnswers.Essay(question, question.Form!, question.Input.Essay, 9, null, "555");
        Assert.Null(problem);
        Assert.Equal([("q99:9_attachments", "555")], fields.Select(f => (f.Key, f.Value)));

        var closed = QuizQuestionHtml.Parse("essay", html.Replace("name=\"q99:9_attachments\"", "name=\"gone\"", StringComparison.Ordinal), settings, h => h);
        Assert.True(closed.Input!.ReadOnly);
    }

    [Fact]
    public void An_essay_with_images_pasted_on_campus_virtual_keeps_its_text()
    {
        var raw = LabAttempts.Page("alltypes page 7")["questions"]![0]!;
        var html = ((string)raw["html"]!).Replace("></textarea>",
            ">&lt;p&gt;See &lt;img src=\"http://localhost:8095/draftfile.php/5/user/draft/338511134/a.png\"&gt;&lt;/p&gt;</textarea>", StringComparison.Ordinal);
        var question = QuizQuestionHtml.Parse("essay", html, (string?)raw["settings"], h => h);
        Assert.True(question.Input!.Essay!.TextHasEmbeddedFiles);
        Assert.Equal(CampusVirtualInputProblemKind.EmbeddedFiles, Problem(question, new CampusVirtualQuizAnswer(8, 1, Text: "<p>changed</p>")).Kind);
        Assert.Empty(QuizAnswers.Fields(question, new CampusVirtualQuizAnswer(8, 1, Text: question.Input.Essay.Text)).Fields);
    }

    [Fact]
    public void Matching_ordering_and_gaps_become_rows_items_and_places()
    {
        var match = AllTypes(11).Input!;
        Assert.Equal([("sub0", "newt"), ("sub1", "cat"), ("sub2", "frog")], match.Stems!.Select(s => (s.Id, s.Html)));
        Assert.Equal([("1", "insect"), ("2", "amphibian"), ("3", "mammal")], match.Options!.Select(o => (o.Value, o.Html)));
        Assert.Equal([("q99:11_sub0", "2"), ("q99:11_sub1", "0"), ("q99:11_sub2", "0")],
            Fields(AllTypes(11), new CampusVirtualQuizAnswer(11, 1, Parts: Parts(("sub0", ["2"])))));
        Assert.Equal("sub9", Problem(AllTypes(11), new CampusVirtualQuizAnswer(11, 1, Parts: Parts(("sub9", ["1"])))).Name);
        Assert.Equal(CampusVirtualQuizInputKind.Matching, AllTypes(12).Input!.Kind);

        var ordering = AllTypes(21);
        Assert.Equal((CampusVirtualQuizInputKind.Ordering, (bool?)true, 6), (ordering.Input!.Kind, ordering.Input.Horizontal, ordering.Input.Items!.Count));
        Assert.Contains(ordering.Input.Items!, i => i.Html == "Object");
        Assert.Equal("Put these words in order.", System.Text.RegularExpressions.Regex.Replace(ordering.Html, "<[^>]+>", "").Trim());
        var keys = ordering.Input.Items!.Select(i => i.Key).ToList();
        Assert.Equal([("q99:21_response_27", string.Join(',', keys))], Fields(ordering, new CampusVirtualQuizAnswer(21, 1))); // as shown
        Assert.Equal("order", Problem(ordering, new CampusVirtualQuizAnswer(21, 1, Order: keys[..5])).Name);
        Assert.Equal("order", Problem(ordering, new CampusVirtualQuizAnswer(21, 1, Order: [.. keys[..5], keys[0]])).Name);

        var gapSelect = AllTypes(14);
        Assert.Equal([("p1", CampusVirtualQuizGapKind.Select, (int?)1), ("p2", CampusVirtualQuizGapKind.Select, (int?)1)],
            gapSelect.Input!.Gaps!.Select(g => (g.Id, g.Kind, g.Group)));
        Assert.Equal(["cat", "mat"], gapSelect.Input.Gaps![0].Options.Select(o => o.Html));
        Assert.Contains("The <span data-cp-gap=\"p1\"></span> sat on the <span data-cp-gap=\"p2\"></span>.", gapSelect.Html, StringComparison.Ordinal);
        Assert.Equal([("q99:14_p1", "2"), ("q99:14_p2", "")], Fields(gapSelect, new CampusVirtualQuizAnswer(14, 1, Parts: Parts(("p1", ["2"])))));

        var dragWords = AllTypes(13);
        Assert.Equal([("p1", 1), ("p2", 2), ("p3", 3)], dragWords.Input!.Gaps!.Select(g => (g.Id, g.Group!.Value)));
        Assert.Equal([("1", 1, "quick"), ("2", 1, "slow"), ("1", 2, "fox"), ("2", 2, "dog"), ("1", 3, "lazy"), ("2", 3, "assiduous")],
            dragWords.Input.DragChoices!.Select(c => (c.Value, c.Group, c.Html)));
        Assert.Contains("The <span data-cp-gap=\"p1\"></span>", dragWords.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("draghome", dragWords.Html, StringComparison.Ordinal);
        Assert.Equal("p2", Problem(dragWords, new CampusVirtualQuizAnswer(13, 1, Parts: Parts(("p2", ["3"])))).Name); // group 2 has two words
        Assert.Equal([("q99:13_p1", "0"), ("q99:13_p2", "0"), ("q99:13_p3", "0")], Fields(dragWords, new CampusVirtualQuizAnswer(13, 1)));

        var cloze = AllTypes(17);
        Assert.Equal([("sub1", CampusVirtualQuizGapKind.Text, (int?)3), ("sub2", CampusVirtualQuizGapKind.Select, (int?)null)],
            cloze.Input!.Gaps!.Select(g => (g.Id, g.Kind, g.Size)));
        Assert.Equal(["Bow-wow", "Wiggly worm", "Pussy-cat"], cloze.Input.Gaps![1].Options.Select(o => o.Html));
        Assert.Contains("Complete this opening line of verse: \"The <span data-cp-gap=\"sub1\"></span> and the <span data-cp-gap=\"sub2\"></span> went to sea\".",
            cloze.Html, StringComparison.Ordinal);
    }

    /// <summary>A cloze's multiple choice parts laid out in the text (none in the lab: the HTML Moodle 5.2's renderer writes for
    /// them): radios and checkboxes as gaps, each checkbox its own field.</summary>
    [Fact]
    public void A_cloze_with_radio_and_checkbox_parts()
    {
        const string html = """
            <div class="que multianswer deferredfeedback notyetanswered"><div class="content"><div class="formulation clearfix">
            <input type="hidden" name="q5:3_:sequencecheck" value="2" />Pick: <fieldset class="answer"><legend class="visually-hidden">Answer</legend>
            <div class="form-check"><input type="radio" name="q5:3_sub1_answer" class="form-check-input" value="0" id="q5:3_sub1_answer0" /><label for="q5:3_sub1_answer0" class="form-check-label">red</label></div>
            <div class="form-check"><input type="radio" name="q5:3_sub1_answer" class="form-check-input" value="1" id="q5:3_sub1_answer1" checked="checked" /><label for="q5:3_sub1_answer1" class="form-check-label">blue</label></div>
            </fieldset> and all that fly: <div class="answer"><div class="form-check"><input type="checkbox" value="1" class="form-check-input" name="q5:3_sub2_choice0" id="q5:3_sub2_choice0" /><label for="q5:3_sub2_choice0">bat</label></div>
            <div class="form-check"><input type="checkbox" value="1" class="form-check-input" name="q5:3_sub2_choice1" id="q5:3_sub2_choice1" /><label for="q5:3_sub2_choice1">owl</label></div></div>.
            </div></div></div>
            """;
        var question = QuizQuestionHtml.Parse("multianswer", html, null, h => h);
        Assert.Equal([("sub1", CampusVirtualQuizGapKind.Radio), ("sub2", CampusVirtualQuizGapKind.Checkbox)], question.Input!.Gaps!.Select(g => (g.Id, g.Kind)));
        Assert.Equal(["1"], question.Input.Gaps![0].Values);
        Assert.Equal([("0", "red"), ("1", "blue")], question.Input.Gaps[0].Options.Select(o => (o.Value, o.Html)));
        Assert.Contains("Pick: <span data-cp-gap=\"sub1\"></span> and all that fly: <span data-cp-gap=\"sub2\"></span>.", question.Html, StringComparison.Ordinal);
        Assert.Equal([("q5:3_sub1_answer", "0"), ("q5:3_sub2_choice0", "1"), ("q5:3_sub2_choice1", "1")],
            Fields(question, new CampusVirtualQuizAnswer(3, 2, Parts: Parts(("sub1", ["0"]), ("sub2", ["0", "1"])))));
        Assert.Empty(Fields(question, new CampusVirtualQuizAnswer(3, 2))); // nothing chosen: the radios and boxes post nothing
        Assert.Equal("sub2", Problem(question, new CampusVirtualQuizAnswer(3, 2, Parts: Parts(("sub2", ["5"])))).Name);
    }

    [Fact]
    public void After_a_check_the_question_shows_its_feedback_tries_and_try_again()
    {
        var after = Question("interactive after Check (feedback, Try again)", 1).Parsed;
        Assert.Equal((true, false, (int?)2), (after.Form!.CanTryAgain, after.Form.CanCheck, after.TriesLeft));
        Assert.True(after.Input!.ReadOnly);
        Assert.Contains("That is not right at all.", after.FeedbackHtml, StringComparison.Ordinal);
        Assert.Contains("Hint 1.", after.FeedbackHtml, StringComparison.Ordinal);
        Assert.Equal("Three is odd.", after.Input.Options!.Single(o => o.Selected).FeedbackHtml);
        Assert.Equal(2, after.Form.SequenceCheck);

        var check = Question("interactive page 0", 2).Parsed;
        Assert.Equal((true, false, (int?)2), (check.Form!.CanCheck, check.Form.CanTryAgain, check.TriesLeft));
        Assert.Equal(new QuizFlagKey(104, 5, 785, 2, "6825093d5d67f032597cf70e6852884f"), Question("interactive after Check (feedback, Try again)", 2).Parsed.Form!.Flag);
    }

    /// <summary>Nothing of Moodle's page machinery reaches a client, even before the sanitiser: scripts, session keys, flag
    /// controls, hidden fields, field names, file pickers, buttons.</summary>
    [Fact]
    public void Nothing_of_moodles_page_machinery_reaches_the_client()
    {
        foreach (var page in Enumerable.Range(0, 21).Select(p => $"alltypes page {p}").Append("interactive after Check (feedback, Try again)").Append("essayfiles page 0"))
        {
            foreach (var raw in LabAttempts.Page(page)["questions"]!.AsArray())
            {
                var parsed = QuizQuestionHtml.Parse((string)raw!["type"]!, (string)raw["html"]!, (string?)raw["settings"], h => h);
                var all = JsonSerializer.Serialize(new { parsed.Html, parsed.Input, parsed.FeedbackHtml, parsed.RightAnswerHtml, parsed.ValidationError });
                foreach (var leak in new[] { "<script", "sesskey", "questionflag", "type=\\u0022hidden", "name=\\u0022q", "filemanager", "<button", "<input", "<textarea" })
                {
                    Assert.False(all.Contains(leak, StringComparison.Ordinal), $"{page}, slot {raw["slot"]}: {leak}");
                }
            }
        }
    }

    [Fact]
    public void A_teachers_own_gap_marks_are_dropped_and_unknown_types_have_no_controls()
    {
        var question = QuizQuestionHtml.Parse("description",
            "<div class=\"que\"><div class=\"formulation\"><input type=\"hidden\" name=\"q1:1_:sequencecheck\" value=\"1\" /><div class=\"qtext\">"
            + "<span data-cp-gap=\"answer\">x</span></div></div></div>", null, h => h);
        Assert.DoesNotContain("data-cp-gap", question.Html, StringComparison.Ordinal);
        Assert.Null(AllTypes(15).Input); // drag onto an image: Campus Virtual's
        Assert.Null(AllTypes(16).Input);
        Assert.Equal(("", (CampusVirtualQuizInput?)null), (QuizQuestionHtml.Parse("truefalse", "", null, h => h).Html, QuizQuestionHtml.Parse("truefalse", "", null, h => h).Input));
    }

    [Fact]
    public void An_attempts_layout_is_pages_of_slots()
    {
        Assert.Equal([[1, 2], [3, 4]], QuizLayout.Pages("1,2,0,3,4,0"));
        Assert.Equal([[1], [2], [3]], QuizLayout.Pages("1,0,2,0,3,0"));
        Assert.Equal((int?)1, QuizLayout.PageOf(QuizLayout.Pages("1,2,0,3,4,0"), 4));
        Assert.Null(QuizLayout.PageOf(QuizLayout.Pages("1,0"), 9));
    }

    [Fact]
    public void Where_the_attempt_is_taken()
    {
        var rules = QuizRules.Rules(LabQuizzes.Settings(3), []);
        var policy = new CampusVirtualQuizPolicy(); // the default: secure-window quizzes in the app
        Assert.Equal(((CampusVirtualQuizAttemptReason?)null, 0), QuizRules.AttemptMode(rules, ["quizaccess_openclosedate"], ["multichoice"], policy) is var m ? (m.Reason, m.UnsupportedTypes.Count) : default);
        Assert.Equal(CampusVirtualQuizAttemptReason.NotInAppYet, QuizRules.AttemptMode(rules, ["quizaccess_ipaddress"], ["multichoice"], policy).Reason);
        Assert.Equal(CampusVirtualQuizAttemptReason.NotInAppYet, QuizRules.AttemptMode(rules with { Behaviour = "deferredcbm" }, [], ["multichoice"], policy).Reason);
        Assert.Equal(CampusVirtualQuizAttemptReason.UnsupportedTypes, QuizRules.AttemptMode(rules, [], ["ddmarker", "multichoice"], policy).Reason);

        // The secure window: in the app by default (its access rule handled), on Campus Virtual where the server keeps it there.
        var secure = rules with { SecureWindow = true };
        string[] secureRules = ["quizaccess_openclosedate", QuizRules.SecureWindowRule, "quizaccess_timelimit"];
        Assert.Null(QuizRules.AttemptMode(secure, secureRules, ["multichoice", "truefalse"], policy).Reason);
        Assert.Equal(CampusVirtualQuizAttemptReason.UnsupportedTypes, QuizRules.AttemptMode(secure, secureRules, ["ddmarker"], policy).Reason);
        var onCampusVirtual = new CampusVirtualQuizPolicy { SecureWindowQuizzes = CampusVirtualSecureWindowQuizzes.CampusVirtual };
        Assert.Equal(CampusVirtualQuizAttemptReason.SecureWindow, QuizRules.AttemptMode(secure, secureRules, ["multichoice"], onCampusVirtual).Reason);
        Assert.Equal(CampusVirtualQuizAttemptReason.NotInAppYet, QuizRules.AttemptMode(rules, [QuizRules.SecureWindowRule], ["multichoice"], onCampusVirtual).Reason);
        // Safe Exam Browser never runs in the app, whatever the policy.
        Assert.Equal(CampusVirtualQuizAttemptReason.SafeExamBrowser, QuizRules.AttemptMode(secure with { SafeExamBrowser = true }, secureRules, ["multichoice"], policy).Reason);
    }

    [Fact]
    public void The_client_enforces_the_secure_window_in_the_app_unless_the_quiz_is_open_book()
    {
        var rules = QuizRules.Rules(LabQuizzes.Settings(3), []);
        var secure = rules with { SecureWindow = true };
        var openBook = new CampusVirtualQuizPolicy { QuizOpenBook = true };
        Assert.Equal(new CampusVirtualQuizRestrictions(true, false), QuizRules.RestrictionsOf(secure, null, new CampusVirtualQuizPolicy()));
        Assert.Equal(new CampusVirtualQuizRestrictions(false, true), QuizRules.RestrictionsOf(secure, null, openBook));
        Assert.Equal(new CampusVirtualQuizRestrictions(false, false), QuizRules.RestrictionsOf(rules, null, new CampusVirtualQuizPolicy()));
        // Taken on Campus Virtual: nothing for the client to enforce.
        Assert.Equal(new CampusVirtualQuizRestrictions(false, false), QuizRules.RestrictionsOf(secure, CampusVirtualQuizAttemptReason.SecureWindow,
            new CampusVirtualQuizPolicy { SecureWindowQuizzes = CampusVirtualSecureWindowQuizzes.CampusVirtual }));
    }
}

/// <summary>The attempt functions go out only with their own parameters: the quiz password the only preflight data, a
/// question's own fields (never its flag), and <c>mod_quiz_view_attempt</c> only to move a page forward.</summary>
public sealed class QuizAttemptCallTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly MoodleSession Session = new(Guid.Parse("01938a4b-0000-7000-8000-000000000001"), Token, 3301);

    private static (MoodleClient Client, FakeMoodle Moodle) Make()
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        moodle.Answers["mod_quiz_view_attempt"] = _ => new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        moodle.Answers["mod_quiz_save_attempt"] = _ => new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        return (new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            NullLogger<MoodleClient>.Instance), moodle);
    }

    [Fact]
    public async Task Only_the_attempts_own_parameters_go_out()
    {
        var (client, moodle) = Make();
        foreach (var (function, parameters) in new (string, MoodleParams)[]
                 {
                     (MoodleFunctions.QuizStartAttempt, new MoodleParams().Add("quizid", 1).Add("forcenew", true)),
                     (MoodleFunctions.QuizStartAttempt, new MoodleParams().Add("quizid", 1).Add("preflightdata[0][name]", "confirmdatasaved").Add("preflightdata[0][value]", "1")),
                     (MoodleFunctions.QuizSaveAttempt, new MoodleParams().Add("attemptid", 9).AddData([new("q9:1_:flagged", "1")])),
                     (MoodleFunctions.QuizSaveAttempt, new MoodleParams().Add("attemptid", 9).AddData([new("redo1", "1")])),
                     (MoodleFunctions.QuizSaveAttempt, new MoodleParams().Add("attemptid", 9).Add("data[1][name]", "q9:1_answer").Add("data[1][value]", "1")),
                     (MoodleFunctions.QuizProcessAttempt, new MoodleParams().Add("attemptid", 9).Add("finishattempt", true)),
                     (MoodleFunctions.UpdateQuestionFlag, new MoodleParams().Add("qubaid", 9).Add("questionid", 2).Add("qaid", 3).Add("slot", 1).Add("checksum", "x")
                         .Add("newstate", true).AddPassword("p")),
                     (MoodleFunctions.QuizViewAttempt, new MoodleParams().Add("attemptid", 9).Add("page", 1)),
                 })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(Session, function, parameters, CancellationToken.None));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(Session, MoodleFunctions.QuizAttemptData,
            new MoodleParams().Add("attemptid", 9).Add("page", 0).Add("preflightdata[0][name]", "quizpassword"), CancellationToken.None));
        Assert.Empty(moodle.Calls);

        await client.WriteAsync(Session, MoodleFunctions.QuizSaveAttempt, new MoodleParams().Add("attemptid", 9)
            .AddData([new("q9:1_:sequencecheck", "1"), new("q9:1_answer", "2")]).AddPassword("secret"), CancellationToken.None);
        await client.MoveQuizAttemptForwardAsync(Session, 9, 1, new MoodleParams().AddPassword("secret"), CancellationToken.None);
        Assert.Equal(["mod_quiz_save_attempt", "mod_quiz_view_attempt"], moodle.Functions);
        Assert.Equal("1", moodle.CallsOf("mod_quiz_view_attempt").Single().Fields["page"]);
    }

    [Fact]
    public void Only_mod_quiz_view_attempt_of_the_view_functions_is_allowed()
    {
        Assert.False(MoodleFunctions.IsNever(MoodleFunctions.QuizViewAttempt));
        Assert.Contains(MoodleFunctions.QuizViewAttempt, MoodleFunctions.Write);
        Assert.True(MoodleFunctions.IsNever("mod_quiz_view_attempt_review"));
        Assert.True(MoodleFunctions.IsNever("mod_quiz_view_attempt_summary"));
        Assert.True(MoodleFunctions.IsNever("mod_quiz_view_quiz"));
    }

    [Fact]
    public async Task Moodles_sentence_codes_become_slugs()
    {
        var (client, moodle) = Make();
        moodle.Answers["mod_quiz_get_attempt_data"] = fields => fields["page"] == "2"
            ? LabAttempts.Page("sequential jump ahead to page 2")
            : LabAttempts.Call("mod_quiz_start_attempt", "password, wrong");
        var outOfSequence = await Assert.ThrowsAsync<MoodleErrorException>(() =>
            client.ReadAsync(Session, MoodleFunctions.QuizAttemptData, new MoodleParams().Add("attemptid", 101).Add("page", 2), CancellationToken.None));
        Assert.Equal(MoodleClient.QuizOutOfSequence, outOfSequence.ErrorCode);
        var password = await Assert.ThrowsAsync<MoodleErrorException>(() =>
            client.ReadAsync(Session, MoodleFunctions.QuizAttemptData, new MoodleParams().Add("attemptid", 102).Add("page", 0), CancellationToken.None));
        Assert.Equal(MoodleClient.QuizPreflightFailed, password.ErrorCode);
    }
}

/// <summary>The in-app attempt through the API, against the lab's recorded attempts (student1, Moodle id 3): every write
/// after a fresh read, nothing sent when it refuses, the questions read again after.</summary>
public sealed class CampusVirtualQuizAttemptsApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Base = "/me/campus-virtual/quizzes";

    private (CampusVirtualApp App, LabAttempts Lab) Lab(DateTimeOffset? clock = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        var app = new CampusVirtualApp(factory, settings: settings, baseUrl: LabFixtures.Site, clockStart: clock);
        return (app, new LabAttempts(app.Moodle));
    }

    /// <summary>The body of a start the student confirmed.</summary>
    private static readonly object Confirmed = new { confirm = true };

    private static Task<HttpResponseMessage> Send(CampusVirtualApp app, CampusVirtualApp.Student student, HttpMethod method, string path, object? body = null) =>
        app.Accounts.Send(method, path, body ?? new { }, student.AccessToken);

    private static async Task<(HttpStatusCode Status, string? Type, string? Refusal)> Problem(HttpResponseMessage response)
    {
        var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
        return (status, type, body.TryGetProperty("refusal", out var refusal) ? refusal.GetString() : null);
    }

    private static string Values(IEnumerable<(string Name, string Value)> fields) => string.Join("&", fields.Select(f => $"{f.Name}={f.Value}"));

    [PostgresFact]
    public async Task A_free_quiz_starts_reads_pages_and_saves_answers_checked_against_a_fresh_read()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);

        // Not without the student's confirmation: a new attempt starts its timer and uses one of the quiz's attempts.
        foreach (var unconfirmed in new object?[] { null, new { confirm = false } })
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", unconfirmed));
            Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input", "confirm"), (status, type,
                body.GetProperty("inputProblems")[0].GetProperty("kind").GetString()));
        }

        Assert.Empty(app.Moodle.CallsOf("mod_quiz_start_attempt"));

        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        Assert.True(start.New);
        Assert.Equal((99L, CampusVirtualQuizAttemptState.InProgress, 21, false, 0), (start.Page.Attempt.Id, start.Page.Attempt.State,
            start.Page.Attempt.PageCount, start.Page.Attempt.Sequential, start.Page.Page));
        Assert.Equal(CampusVirtualQuizInputKind.None, Assert.Single(start.Page.Questions).Input!.Kind);
        Assert.NotNull(start.Page.Attempt.EndsAt); // the quiz's close

        // Starting again continues it, without a confirmation (nothing new is started).
        var again = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts"));
        Assert.False(again.New);
        Assert.Single(app.Moodle.CallsOf("mod_quiz_start_attempt"));

        var page = await app.Read<CampusVirtualQuizAttemptPage>(await app.Get(student, $"{Base}/109/attempts/99?page=1"));
        var choice = Assert.Single(page.Questions);
        Assert.Equal((2, "1", CampusVirtualQuestionState.NotAnswered, 1), (choice.Slot, choice.Number, choice.State, choice.SequenceCheck));
        Assert.Equal((int?)2, page.NextPage);

        // Answers on two pages: each page read first, every answer's fields with its sequence check, never a flag.
        var saved = await app.Read<CampusVirtualQuizAttemptUpdate>(await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers", new
        {
            answers = new object[]
            {
                new { slot = 2, sequenceCheck = 1, choice = "2" },
                new { slot = 7, sequenceCheck = 1, text = "29,7", unit = "cm" },
            },
        }));
        Assert.Equal([2, 7], saved.Questions.Select(q => q.Slot));
        Assert.Equal("q99:2_:sequencecheck=1&q99:2_answer=2&q99:7_:sequencecheck=1&q99:7_answer=29,7&q99:7_unit=cm",
            Values(lab.Sent("mod_quiz_save_attempt").Single()));
        Assert.DoesNotContain(app.Moodle.Functions, f => f.Contains("_view_", StringComparison.Ordinal));
    }

    /// <summary>An essay is more than the API's general body limit (16 KiB): the calls carrying answers take up to 2 MB (on Kestrel:
    /// <see cref="RequestLimitTests"/>), an essay up to its own limit.</summary>
    [PostgresFact]
    public async Task A_long_essay_fits_an_answers_call()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        var essay = "<p>" + string.Concat(Enumerable.Repeat("Ăsta e un eseu lung. ", 8_000)) + "</p>";
        await app.Read<CampusVirtualQuizAttemptUpdate>(await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers",
            new { answers = new[] { new { slot = 8, sequenceCheck = 1, text = essay } } }));
        Assert.Equal(essay, lab.Sent("mod_quiz_save_attempt").Single().Single(f => f.Name == "q99:8_answer").Value);
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers",
            new { answers = new[] { new { slot = 8, sequenceCheck = 1, text = new string('x', QuizAnswers.MaxEssayChars + 1) } } }));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input", "tooLong"), (status, type,
            body.GetProperty("inputProblems")[0].GetProperty("kind").GetString()));
        Assert.Single(lab.Sent("mod_quiz_save_attempt"));
    }

    [PostgresFact]
    public async Task A_write_refused_by_its_fresh_read_sends_nothing()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        async Task<(HttpStatusCode, string?, string?)> Save(params object[] answers) =>
            await Problem(await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers", new { answers }));

        // Saved somewhere else since: its sequence check moved on, or (an autosave keeps it) its savedAt did.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-changed", null), await Save(new { slot = 2, sequenceCheck = 0, choice = "2" }));
        var seen = app.Accounts.Clock.GetUtcNow().AddMinutes(-2);
        lab.LastAction[2] = seen.AddMinutes(1).ToUnixTimeSeconds();
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-changed", null), await Save(new { slot = 2, sequenceCheck = 1, choice = "2", savedAt = seen }));
        // Not one of its choices, an order that isn't every item: every problem at once.
        var invalid = await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers", new
        {
            answers = new object[] { new { slot = 2, sequenceCheck = 1, choice = "9" }, new { slot = 21, sequenceCheck = 1, order = new[] { "x" } } },
        });
        var (status, type, body) = await CampusVirtualApp.ProblemOf(invalid);
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal([(2, "choice"), (21, "order")], body.GetProperty("inputProblems").EnumerateArray()
            .Select(p => (p.GetProperty("slot").GetInt32(), p.GetProperty("name").GetString())));
        // A question the app doesn't draw takes no answer here.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-allowed", "questionClosed"), await Save(new { slot = 15, sequenceCheck = 1 }));
        // A question that isn't in the attempt.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers",
            new { answers = new[] { new { slot = 40, sequenceCheck = 1 } } })).StatusCode);
        // Another quiz's attempt.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/110/attempts/99?page=0")).StatusCode);

        Assert.Empty(lab.Sent("mod_quiz_save_attempt"));
    }

    [PostgresFact]
    public async Task A_sequential_attempt_moves_forward_only_one_page_at_a_time()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts", Confirmed));
        Assert.Equal((101L, true, 4, 0), (start.Page.Attempt.Id, start.Page.Attempt.Sequential, start.Page.Attempt.PageCount, start.Page.Attempt.CurrentPage));

        // The next page isn't shown before the student moves on (Moodle would let it be read).
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-allowed", "notThisPage"), await Problem(await app.Get(student, $"{Base}/111/attempts/101?page=1")));

        // Skipping a page, and moving a free quiz's pages, are refused before anything is sent.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-allowed", "notThisPage"),
            await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts/101/pages/2")));
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-allowed", "notSequential"),
            await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts/99/pages/1")));

        var next = await app.Read<CampusVirtualQuizAttemptPage>(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts/101/pages/1",
            new { answers = new[] { new { slot = 1, sequenceCheck = 1, choice = "0" } } }));
        Assert.Equal((1, 1), (next.Page, next.Attempt.CurrentPage));
        Assert.Equal("q101:1_:sequencecheck=1&q101:1_answer=0", Values(lab.Sent("mod_quiz_process_attempt").Single()));
        var moved = Assert.Single(app.Moodle.CallsOf("mod_quiz_view_attempt"));
        Assert.Equal(("101", "1"), (moved.Fields["attemptid"], moved.Fields["page"]));

        // No way back: the earlier page, and answers to it, are refused.
        Assert.Equal("notThisPage", (await Problem(await app.Get(student, $"{Base}/111/attempts/101?page=0"))).Refusal);
        Assert.Equal("notThisPage", (await Problem(await Send(app, student, HttpMethod.Put, $"{Base}/111/attempts/101/answers",
            new { answers = new[] { new { slot = 1, sequenceCheck = 2, choice = "1" } } }))).Refusal);
        Assert.Equal("notThisPage", (await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts/101/pages/1"))).Refusal);
        Assert.Single(app.Moodle.CallsOf("mod_quiz_view_attempt"));
        Assert.Empty(lab.Sent("mod_quiz_save_attempt"));
    }

    /// <summary>"Next" writes twice, the answers and then the move: when only the move fails, the answer says that something was written
    /// (api#182), whatever kind of failure it is.</summary>
    [PostgresTheory]
    [InlineData("dmlwriteexception", "campus-virtual-error")]
    [InlineData("attemptalreadyclosed", "campus-virtual-quiz-not-allowed")]
    [InlineData(null, "campus-virtual-unavailable")]
    public async Task A_next_whose_move_fails_says_that_the_answers_went(string? error, string type)
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts", Confirmed));
        app.Moodle.Override = call => call.Function != "mod_quiz_view_attempt" ? null
            : error is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : FakeMoodle.Json(new { exception = "moodle_exception", errorcode = error, message = "x" });

        var (_, answered, body) = await CampusVirtualApp.ProblemOf(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts/101/pages/1",
            new { answers = new[] { new { slot = 1, sequenceCheck = 1, choice = "0" } } }));

        Assert.Equal((type, true), (answered, body.GetProperty("mayBeWritten").GetBoolean()));
        Assert.Single(lab.Sent("mod_quiz_process_attempt"));

        // Nothing sent before: nothing written.
        var (_, _, first) = await CampusVirtualApp.ProblemOf(await Send(app, student, HttpMethod.Post, $"{Base}/111/attempts/101/pages/2"));
        Assert.False(first.TryGetProperty("mayBeWritten", out var _));
    }

    [PostgresFact]
    public async Task A_quiz_password_is_kept_encrypted_for_the_attempt_and_dropped_at_its_end()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);

        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-password-needed", null), await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts", Confirmed)));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts", new { password = new string('x', 256), confirm = true })).StatusCode);
        Assert.Empty(app.Moodle.CallsOf("mod_quiz_start_attempt")); // nothing sent without one, or with one no quiz password can be
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-quiz-password-wrong", null),
            await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts", new { password = "wrong", confirm = true })));
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.CampusVirtualQuizPasswords.AnyAsync(p => p.UserId == student.Id));
        }

        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts",
            new { password = LabAttempts.Password, confirm = true }));
        Assert.Equal(102L, start.Page.Attempt.Id);
        await using (var db = factory.CreateDbContext())
        {
            var kept = await db.CampusVirtualQuizPasswords.SingleAsync(p => p.UserId == student.Id);
            Assert.Equal(102L, kept.AttemptId);
            Assert.False(kept.Ciphertext.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(LabAttempts.Password)) >= 0);
        }

        // Every call of the attempt carries it; the response never does.
        var page = await app.Get(student, $"{Base}/113/attempts/102");
        Assert.DoesNotContain(LabAttempts.Password, await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.All(app.Moodle.CallsOf("mod_quiz_get_attempt_data"), c => Assert.Equal(LabAttempts.Password, c.Fields["preflightdata[0][value]"]));
        Assert.DoesNotContain(app.Logs.Entries, e => e.Message.Contains(LabAttempts.Password, StringComparison.Ordinal));

        var finish = await app.Read<CampusVirtualQuizAttemptFinish>(await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts/102/finish",
            new { confirm = true }));
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        Assert.Equal(LabAttempts.Password, app.Moodle.CallsOf("mod_quiz_process_attempt").Single().Fields["preflightdata[0][value]"]);
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.CampusVirtualQuizPasswords.AnyAsync(p => p.UserId == student.Id));
        }
    }

    [PostgresFact]
    public async Task A_password_for_a_quiz_without_one_is_neither_sent_nor_kept()
    {
        var (app, _) = Lab();
        using var __ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", new { password = "anything", confirm = true }));
        Assert.DoesNotContain("preflightdata[0][value]", app.Moodle.CallsOf("mod_quiz_start_attempt").Single().Fields.Keys);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.CampusVirtualQuizPasswords.AnyAsync(p => p.UserId == student.Id));
    }

    [PostgresFact]
    public async Task A_kept_password_goes_when_campus_virtual_is_disconnected()
    {
        var (app, _) = Lab();
        using var __ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/113/attempts", new { password = LabAttempts.Password, confirm = true }));
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: student.AccessToken)).StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.CampusVirtualQuizPasswords.AnyAsync(p => p.UserId == student.Id));
    }

    [PostgresFact]
    public async Task Finishing_needs_the_confirmation_or_the_time_to_be_up()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/112/attempts", Confirmed));
        Assert.Equal((103L, true), (start.Page.Attempt.Id, start.Page.Attempt.Timed));
        Assert.Equal(start.Page.Attempt.StartedAt!.Value.AddMinutes(5), start.Page.Attempt.EndsAt); // Moodle's own deadline
        lab.Open(103)["timecheckstate"] = app.Accounts.Clock.GetUtcNow().AddMinutes(4).ToUnixTimeSeconds(); // a minute into the five

        var unconfirmed = await Send(app, student, HttpMethod.Post, $"{Base}/112/attempts/103/finish", new { });
        var (status, type, body) = await CampusVirtualApp.ProblemOf(unconfirmed);
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input", "confirm"), (status, type,
            body.GetProperty("inputProblems")[0].GetProperty("kind").GetString()));
        Assert.Equal("timeNotUp", (await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/112/attempts/103/finish", new { timeUp = true }))).Refusal);
        Assert.Empty(app.Moodle.CallsOf("mod_quiz_process_attempt"));

        // Time up (Moodle's end passed): autosubmit, the last answers in the same call.
        lab.Open(103)["timecheckstate"] = app.Accounts.Clock.GetUtcNow().AddSeconds(-1).ToUnixTimeSeconds();
        var finish = await app.Read<CampusVirtualQuizAttemptFinish>(await Send(app, student, HttpMethod.Post, $"{Base}/112/attempts/103/finish",
            new { timeUp = true, answers = new[] { new { slot = 1, sequenceCheck = 1, choice = "1" } } }));
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, finish.State);
        var process = app.Moodle.CallsOf("mod_quiz_process_attempt").Single();
        Assert.Equal(("1", "1"), (process.Fields["finishattempt"], process.Fields["timeup"]));
        Assert.Equal("q103:1_:sequencecheck=1&q103:1_answer=1", Values(lab.Sent("mod_quiz_process_attempt").Single()));

        // Again (the answer was lost on the way): its result, nothing sent.
        Assert.Equal(CampusVirtualQuizAttemptState.Finished, (await app.Read<CampusVirtualQuizAttemptFinish>(await Send(app, student, HttpMethod.Post,
            $"{Base}/112/attempts/103/finish", new { confirm = true }))).State);
        Assert.Single(app.Moodle.CallsOf("mod_quiz_process_attempt"));
        Assert.Equal("notInProgress", (await Problem(await Send(app, student, HttpMethod.Put, $"{Base}/112/attempts/103/answers",
            new { answers = new[] { new { slot = 1, sequenceCheck = 1, choice = "0" } } }))).Refusal);
    }

    /// <summary>An untouched question gets a time when its page is first shown, so that alone is no change; an answer is.</summary>
    [PostgresFact]
    public async Task An_answer_made_on_a_question_never_saved_doesnt_replace_one_saved_since()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        Task<HttpResponseMessage> Save() => Send(app, student, HttpMethod.Put, $"{Base}/109/attempts/99/answers",
            new { answers = new[] { new { slot = 2, sequenceCheck = 1, choice = "2", savedAt = (DateTimeOffset?)null } } });
        lab.LastAction[2] = app.Accounts.Clock.GetUtcNow().ToUnixTimeSeconds();
        Assert.Equal(HttpStatusCode.OK, (await Save()).StatusCode);
        lab.Answered.Add(2);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-changed", null), await Problem(await Save()));
    }

    [PostgresFact]
    public async Task Check_try_again_and_flags_go_through_their_own_controls()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/114/attempts", Confirmed));
        Assert.Equal([(1, true, (int?)3), (2, true, (int?)2)], start.Page.Questions.Select(q => (q.Slot, q.CanCheck, q.TriesLeft)));

        var checkedOne = await app.Read<CampusVirtualQuizAttemptUpdate>(await Send(app, student, HttpMethod.Post, $"{Base}/114/attempts/104/check",
            new { slot = 1, sequenceCheck = 1, choice = "3" }));
        Assert.Equal("q104:1_:sequencecheck=1&q104:1_answer=3&q104:1_-submit=1", Values(lab.Sent("mod_quiz_process_attempt").Single()));
        var feedback = checkedOne.Questions.Single(q => q.Slot == 1);
        Assert.Equal((false, true, (int?)2, 2), (feedback.CanCheck, feedback.CanTryAgain, feedback.TriesLeft, feedback.SequenceCheck));
        Assert.Contains("That is not right at all.", feedback.FeedbackHtml, StringComparison.Ordinal);

        // Checked: no Check now, and its answer can't change until Try again.
        Assert.Equal("noCheck", (await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/114/attempts/104/check",
            new { slot = 1, sequenceCheck = 2, choice = "1" }))).Refusal);
        Assert.Equal("questionClosed", (await Problem(await Send(app, student, HttpMethod.Put, $"{Base}/114/attempts/104/answers",
            new { answers = new[] { new { slot = 1, sequenceCheck = 2, choice = "1" } } }))).Refusal);
        Assert.Equal("noTryAgain", (await Problem(await Send(app, student, HttpMethod.Post, $"{Base}/114/attempts/104/try-again",
            new { slot = 2, sequenceCheck = 1 }))).Refusal);
        await app.Read<CampusVirtualQuizAttemptUpdate>(await Send(app, student, HttpMethod.Post, $"{Base}/114/attempts/104/try-again", new { slot = 1, sequenceCheck = 2 }));
        Assert.Equal("q104:1_:sequencecheck=2&q104:1_-tryagain=1", Values(lab.Sent("mod_quiz_process_attempt")[1]));

        await app.Read<CampusVirtualQuizAttemptUpdate>(await Send(app, student, HttpMethod.Put, $"{Base}/114/attempts/104/flags/2", new { flagged = true }));
        var flag = app.Moodle.CallsOf("core_question_update_flag").Single().Fields;
        Assert.Equal(("104", "5", "785", "2", "6825093d5d67f032597cf70e6852884f", "1"),
            (flag["qubaid"], flag["questionid"], flag["qaid"], flag["slot"], flag["checksum"], flag["newstate"]));
    }

    [PostgresFact]
    public async Task The_summary_counts_what_isnt_answered_and_whats_flagged()
    {
        var (app, _) = Lab();
        using var __ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/109/attempts", Confirmed));
        var summary = await app.Read<CampusVirtualQuizAttemptSummary>(await app.Get(student, $"{Base}/109/attempts/99/summary"));
        Assert.Equal(21, summary.Questions.Count);
        Assert.Equal(CampusVirtualQuestionState.Info, summary.Questions[0].State);
        Assert.Equal(CampusVirtualQuestionState.Answered, summary.Questions[1].State);
        Assert.Equal(summary.Questions.Count(q => q.State == CampusVirtualQuestionState.NotAnswered), summary.NotAnswered);
    }

    [PostgresFact]
    public async Task A_secure_window_quiz_starts_here_by_default_and_never_where_the_server_keeps_it_on_campus_virtual()
    {
        var (app, _) = Lab();
        using (app)
        {
            var student = await app.ConnectedStudent(moodleUserId: 3);
            app.Moodle.Answers["mod_quiz_start_attempt"] = _ => LabForums.Error("attemptstillinprogress"); // no start recorded for it
            await Send(app, student, HttpMethod.Post, $"{Base}/173/attempts", Confirmed);
            Assert.Equal("14", Assert.Single(app.Moodle.CallsOf("mod_quiz_start_attempt")).Fields["quizid"]); // it went to Moodle
        }

        var (kept, _) = Lab(settings: new Dictionary<string, string> { ["CampusVirtual:SecureWindowQuizzes"] = "CampusVirtual" });
        using var __ = kept;
        var other = await kept.ConnectedStudent(moodleUserId: 3);
        var refused = await Send(kept, other, HttpMethod.Post, $"{Base}/173/attempts", Confirmed);
        var (status, type, body) = await CampusVirtualApp.ProblemOf(refused);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-quiz-not-in-app", "secureWindow"), (status, type, body.GetProperty("attemptReason").GetString()));
        Assert.Empty(kept.Moodle.CallsOf("mod_quiz_start_attempt"));
    }

    [PostgresFact]
    public async Task An_essays_attachments_are_replaced_through_a_new_draft_area()
    {
        var (app, lab) = Lab();
        using var _ = app;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var start = await app.Read<CampusVirtualQuizAttemptStart>(await Send(app, student, HttpMethod.Post, $"{Base}/120/attempts", Confirmed));
        var essay = start.Page.Questions.Single(q => q.Slot == 1).Input!.Essay!;
        Assert.Equal((3, 0L), (essay.Attachments!.Max, essay.Attachments.MaxBytes));

        async Task<HttpResponseMessage> Attach(int sequenceCheck, params (string Name, byte[] Bytes)[] files)
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(sequenceCheck.ToString(System.Globalization.CultureInfo.InvariantCulture)), "sequenceCheck" },
                { new StringContent(JsonSerializer.Serialize(files.Select(f => new { name = f.Name, bytes = f.Bytes.Length }))), "files" },
            };
            foreach (var (name, bytes) in files)
            {
                var part = new ByteArrayContent(bytes);
                part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(part, "file", name);
            }

            var request = new HttpRequestMessage(HttpMethod.Put, $"{Base}/120/attempts/107/attachments/1") { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
            return await app.Accounts.Client.SendAsync(request);
        }

        // Four files for an essay that takes three: refused, nothing uploaded.
        var (tooMany, tooManyType, _) = await CampusVirtualApp.ProblemOf(await Attach(1, ("a.txt", [1]), ("b.txt", [2]), ("c.txt", [3]), ("d.txt", [4])));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (tooMany, tooManyType));
        Assert.Equal(HttpStatusCode.Conflict, (await Attach(0, ("a.txt", [1]))).StatusCode); // changed since
        Assert.Empty(app.Moodle.CallsOf("upload"));

        var saved = await app.Read<CampusVirtualQuizAttemptUpdate>(await Attach(1, ("schiță ăîș.txt", "hello"u8.ToArray())));
        Assert.Equal("schiță ăîș.txt", Assert.Single(app.Moodle.Drafts[912345678]).FileName);
        var sent = lab.Sent("mod_quiz_save_attempt").Single();
        Assert.Contains(("q107:1_attachments", "912345678"), sent);
        Assert.Contains(sent, f => f.Name == "q107:1_answer:itemid");
        Assert.Contains(sent, f => f.Name == "q107:1_answer"); // the stored text goes back with them
        Assert.Single(saved.Questions, q => q.Slot == 1);
    }
}
