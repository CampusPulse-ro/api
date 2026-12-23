using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's questionnaires (C1, course 3; UPT's plugin version 5.0.3), as recorded for its student-api2: a three-page
/// questionnaire with every question type, one answered once only, a closed one and one not open yet
/// (CampusPulse-ro/api#103).</summary>
public static class LabQuestionnaires
{
    public const long Course = 3;
    public const long Full = 204;
    public const long Once = 205;
    public const long Closed = 199;
    public const long Later = 200;

    public static JsonNode Recorded(string label) => LabFixtures.Response("tool_mobile_get_content", label);

    public static (string Html, IReadOnlyDictionary<string, JsonElement> Data) Content(string label) =>
        Questionnaires.Content(JsonSerializer.SerializeToElement(Recorded(label)));

    public static QuestionnairePageForm Page(string label)
    {
        var (html, data) = Content(label);
        return Questionnaires.ParsePage(html, data);
    }

    public static QuestionnaireIndexForm Index(string label) => Questionnaires.ParseIndex(Content(label).Html);

    /// <summary>The args a recorded call sent, by name.</summary>
    public static Dictionary<string, string> Sent(string label) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Moodle", "tool_mobile_get_content.json")))!["calls"]!
            .AsArray().First(c => (string?)c!["label"] == label)!["request"]!["args"]!.AsArray()
            .ToDictionary(a => (string)a!["name"]!, a => a!["value"]!.ToString());

    /// <summary>The response id the lab gave the response in progress (in the recorded page 2's arguments).</summary>
    public static long ResponseId => Page("full: next from page 1").ResponseId;
}

/// <summary>
/// A stand-in for the lab's questionnaire handler on <see cref="FakeMoodle"/>: <c>tool_mobile_get_content</c> answered with
/// the recorded templates, by the call's action, page and the state the calls so far made (never answered, in progress,
/// submitted), and <c>core_course_get_course_module</c> for the four questionnaires. Records every call's arguments.
/// </summary>
public sealed class QuestionnaireLab
{
    public enum State
    {
        Blank,
        InProgress,
        Submitted,
    }

    public State Full { get; set; } = State.Blank;

    public bool OnceAnswered { get; set; }

    /// <summary>Makes the next save of a page answer Moodle's refusal (its notice on the same page) whatever was sent.</summary>
    public bool RefuseNextSave { get; set; }

    /// <summary>What the last page (3) holds, saved by a move from it: a list, since the plugin's submit only adds to it, as on the lab
    /// (#198). Moving from the page replaces it.</summary>
    public List<KeyValuePair<string, string>> LastPage { get; } = [];

    /// <summary>A plugin whose move back wouldn't replace the page's answers.</summary>
    public bool KeepsAnswers { get; set; }

    /// <summary>Closed, or closing just before a submission arrives (<see cref="ClosesOnSubmit"/>): its start page has the notice, no button, and
    /// lists every response, begun or sent, as the lab's does.</summary>
    public bool Closed { get; set; }

    public bool ClosesOnSubmit { get; set; }

    /// <summary>Students can't read their own responses: nothing listed, and no "resume" button either.</summary>
    public bool Unreadable { get; set; }

    /// <summary>When the response was last saved, as the start page lists it; null: as recorded.</summary>
    public DateTimeOffset? SavedAt { get; set; }

    /// <summary>An answer skips the last page: a move back from past it goes to page 2, though a move on from page 2 still shows it (#200).</summary>
    public bool SkipsLast { get; set; }

    /// <summary>Changes what the submitted response reads back.</summary>
    public Action<Dictionary<string, string>>? Review { get; set; }

    /// <summary>Replaces a recorded template's markup (a template the parser doesn't know).</summary>
    public Func<string, string>? Rewrite { get; set; }

    public List<Dictionary<string, string>> Sent { get; } = [];

    public QuestionnaireLab(FakeMoodle moodle)
    {
        moodle.Answers["core_course_get_course_module"] = fields => long.Parse(fields["cmid"]) switch
        {
            LabQuestionnaires.Full => Module(LabQuestionnaires.Full, "Lab feedback (every question type)"),
            LabQuestionnaires.Once => Module(LabQuestionnaires.Once, "Exam feedback (answered once)"),
            LabQuestionnaires.Closed => Module(LabQuestionnaires.Closed, "Mid-term poll (closed)"),
            LabQuestionnaires.Later => Module(LabQuestionnaires.Later, "End-of-term survey (opens later)"),
            777 => new JsonObject { ["cm"] = new JsonObject { ["id"] = 777, ["course"] = 3, ["modname"] = "quiz", ["name"] = "A quiz" } },
            _ => new JsonObject { ["exception"] = "dml_missing_record_exception", ["errorcode"] = "invalidrecord", ["message"] = "Not found" },
        };
        moodle.Answers["tool_mobile_get_content"] = Answer;
    }

    private static JsonObject Module(long cmid, string name) => new()
    {
        ["cm"] = new JsonObject { ["id"] = cmid, ["course"] = LabQuestionnaires.Course, ["modname"] = "questionnaire", ["name"] = name },
        ["warnings"] = new JsonArray(),
    };

    private JsonNode? Answer(IReadOnlyDictionary<string, string> fields)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; fields.TryGetValue($"args[{i}][name]", out var name); i++)
        {
            args[name] = fields[$"args[{i}][value]"];
        }

        Sent.Add(args);
        var cmid = long.Parse(args["cmid"]);
        var action = args.GetValueOrDefault("action");
        var page = args.GetValueOrDefault("pagenum");
        var label = cmid switch
        {
            LabQuestionnaires.Closed => "closed: index",
            LabQuestionnaires.Later => "later: index",
            LabQuestionnaires.Once => OnceLabel(action),
            _ => FullLabel(action, page, args),
        };
        var answer = LabQuestionnaires.Recorded(label);
        if (cmid == LabQuestionnaires.Full && Questionnaires.IsIndex((string)answer["templates"]![0]!["html"]!))
        {
            answer["templates"]![0]!["html"] = StartPage((string)answer["templates"]![0]!["html"]!);
        }

        if (cmid == LabQuestionnaires.Full && (action == "review" || (action == "resume" && page == "3") || (action == "nextpage" && page == "2")
            || (action == "previouspage" && page == "4" && !SkipsLast)))
        {
            // The answers as the plugin gives them: of two rows for a question, the first.
            var stored = LastPage.GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.First().Value);
            Review?.Invoke(stored);
            var data = answer["otherdata"]!.AsArray();
            foreach (var old in data.Where(d => LastPageFields.Contains((string)d!["name"]!)).ToList())
            {
                data.Remove(old);
            }

            if (action != "review")
            {
                stored.TryAdd(LastPageFields.Single(f => f.StartsWith("response_11_", StringComparison.Ordinal)), "5"); // a slider's starting value
            }

            foreach (var (name, value) in stored)
            {
                data.Add(new JsonObject { ["name"] = name, ["value"] = value });
            }
        }

        if (Rewrite is not null)
        {
            answer["templates"]![0]!["html"] = Rewrite((string)answer["templates"]![0]!["html"]!);
        }

        return answer;
    }

    private string StartPage(string html)
    {
        var listed = Regex.Match(html, @"<ion-card>(?:(?!</ion-card>).)*action: 'review'.*?</ion-card>", RegexOptions.Singleline).Value;
        if (SavedAt is { } saved)
        {
            var text = RomanianTime.Local(saved).ToString("dddd, d MMMM yyyy, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("en-GB"));
            html = Regex.Replace(html, @"\w+, \d{1,2} \w+ \d{4}, \d{2}:\d{2}", text);
            listed = Regex.Replace(listed, @"\w+, \d{1,2} \w+ \d{4}, \d{2}:\d{2}", text);
        }

        if (Unreadable)
        {
            html = Regex.Replace(html, @"<ion-card>(?:(?!</ion-card>).)*action: 'review'.*?</ion-card>", "", RegexOptions.Singleline).Replace("action: 'resume'", "action: 'respond'");
            listed = "";
        }

        if (!Closed)
        {
            return html;
        }

        var closed = (string)LabQuestionnaires.Recorded("closed: index")["templates"]![0]!["html"]!;
        return closed.Insert(closed.LastIndexOf("</div>", StringComparison.Ordinal), listed);
    }

    private static readonly HashSet<string> LastPageFields = [.. LabQuestionnaires.Page("full: page 3, blank").Questions.SelectMany(q => q.Fields)];

    private void Save(IReadOnlyDictionary<string, string> args, bool replace)
    {
        if (replace && !KeepsAnswers)
        {
            LastPage.Clear();
        }

        LastPage.AddRange(args.Where(a => a.Key.StartsWith("response_", StringComparison.Ordinal)));
    }

    private string OnceLabel(string? action)
    {
        if (OnceAnswered)
        {
            return action is null ? "once: index, answered" : "once: page 1, answered";
        }

        switch (action)
        {
            case "submit":
                OnceAnswered = true;
                return "once: submit";
            case "resume":
                return "once: page 1, blank";
            default:
                throw new InvalidOperationException($"The lab recorded no once-only questionnaire answer for {action ?? "its start page"} before it was answered.");
        }
    }

    private string FullLabel(string? action, string? page, IReadOnlyDictionary<string, string> args)
    {
        Closed |= ClosesOnSubmit && action == "submit";
        if (Closed && action is not (null or "review"))
        {
            action = null; // the start page with its notice, whatever was asked: nothing is saved
        }

        switch (action)
        {
            case null:
                return Full switch
                {
                    State.Blank => "full: index, never answered",
                    State.InProgress => "full: index, in progress",
                    _ => "full: index, submitted",
                };
            case "resume":
                return page switch
                {
                    "1" => Full == State.InProgress ? "full: page 1, saved" : "full: page 1, blank",
                    "2" => Full == State.InProgress ? "full: next from page 1" : "full: page 2, blank", // page 2 with the response's id
                    "3" => Full == State.InProgress ? "full: page 3, before submitting" : "full: page 3, blank",
                    _ => "full: page 4, past the last",
                };
            case "review":
                return "full: review";
            case "previouspage" when page == "4":
                Save(args, replace: true); // past the last page, the plugin empties the last
                return SkipsLast ? "full: next from page 1" : "full: page 3, before submitting";
            case "previouspage" when page == "3":
                Save(args, replace: true);
                return "full: next from page 1"; // page 2
            case "previouspage":
                return "full: back from page 2";
            case "nextpage" when RefuseNextSave:
                RefuseNextSave = false;
                return "full: next from page 1, required missing";
            case "nextpage" when page == "1":
                Full = State.InProgress;
                return "full: next from page 1";
            case "nextpage":
                return "full: next from page 2";
            case "submit" when args.Values.Any(v => v == "6,5") || RefuseNextSave:
                RefuseNextSave = false;
                return "full: submit, decimal comma";
            default:
                Save(args, replace: false);
                Full = State.Submitted;
                return "full: submit";
        }
    }
}

/// <summary>Reading the questionnaire's app templates and building its answers, on the lab's recorded answers.</summary>
public sealed class CampusVirtualQuestionnaireUnitTests
{
    private static CampusVirtualQuestionnaireQuestion Q(QuestionnairePageForm page, int index) => page.Questions[index].Question;

    [Fact]
    public void A_start_page_says_whether_the_student_may_answer_and_lists_what_they_submitted()
    {
        var blank = LabQuestionnaires.Index("full: index, never answered");
        Assert.Equal((true, false, (string?)null, 0), (blank.Respond, blank.Resume, blank.Notice, blank.Submissions.Count));
        Assert.Contains("how the labs went", blank.IntroHtml, StringComparison.Ordinal);

        var inProgress = LabQuestionnaires.Index("full: index, in progress");
        Assert.True(inProgress.Resume);
        Assert.Equal(LabQuestionnaires.ResponseId, Assert.Single(inProgress.Submissions).Id); // Moodle lists it among the submitted

        var answered = LabQuestionnaires.Index("once: index, answered");
        Assert.False(answered.Respond || answered.Resume);
        Assert.StartsWith("Ați completat deja", answered.Notice, StringComparison.Ordinal);
        Assert.Single(answered.Submissions);
        Assert.StartsWith("Chestionarul a fost închis", LabQuestionnaires.Index("closed: index").Notice, StringComparison.Ordinal);
        Assert.StartsWith("Acest chestionar nu se va deschide", LabQuestionnaires.Index("later: index").Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Page_one_has_a_label_and_every_choice_kind_with_their_options_and_other_choices()
    {
        var page = LabQuestionnaires.Page("full: page 1, blank");
        Assert.Equal((1, false, true, 0L, (string?)null), (page.Page, page.HasPrevious, page.HasNext, page.ResponseId, page.Notice));
        Assert.Null(page.Submit);
        Assert.Equal([CampusVirtualQuestionnaireKind.Label, CampusVirtualQuestionnaireKind.YesNo, CampusVirtualQuestionnaireKind.OneChoice,
            CampusVirtualQuestionnaireKind.SeveralChoices, CampusVirtualQuestionnaireKind.Dropdown], page.Questions.Select(q => q.Question.Kind));

        var label = Q(page, 0);
        Assert.Equal(((long?)null, (string?)null, false), (label.Id, label.Number, label.Required));
        Assert.Contains("<strong>this semester</strong>", label.Html, StringComparison.Ordinal);

        var yesNo = Q(page, 1);
        Assert.Equal(("1", true, (CampusVirtualQuestionnaireAnswer?)null), (yesNo.Number, yesNo.Required, yesNo.Answer));
        Assert.Equal([("0", "Nu"), ("1", "Da")], yesNo.Options.Select(o => (o.Value, o.Html)));
        Assert.DoesNotContain("1. ", yesNo.Html, StringComparison.Ordinal); // the number isn't repeated in the text

        var slot = Q(page, 2);
        Assert.Equal(["Morning", "Afternoon", "Another time:"], slot.Options.Select(o => o.Html));
        Assert.Equal([false, false, true], slot.Options.Select(o => o.Other));
        var helped = Q(page, 3);
        Assert.False(helped.Required);
        Assert.Equal(["Slides", "Videos", "Code samples", "Alte:"], helped.Options.Select(o => o.Html));
        Assert.True(helped.Options[^1].Other);
        Assert.Equal(["CTIEN4.1", "CTIEN4.2", "CTIEN4.3"], Q(page, 4).Options.Select(o => o.Html));
    }

    [Fact]
    public void Page_two_has_every_rating_scale()
    {
        var page = LabQuestionnaires.Page("full: page 2, blank");
        Assert.All(page.Questions, q => Assert.Equal(CampusVirtualQuestionnaireKind.Rate, q.Question.Kind));
        var (quality, na, order, osgood, agree) = (Q(page, 0), Q(page, 1), Q(page, 2), Q(page, 3), Q(page, 4));

        Assert.True(quality.Required);
        Assert.Equal(["Clarity", "Pace"], quality.Rows.Select(r => r.Html));
        Assert.Equal(["1", "2", "3", "4", "5"], quality.Columns.Select(c => c.Value));
        Assert.Equal(("-1", "N/A", true), (na.Columns[^1].Value, na.Columns[^1].Label, na.Columns[^1].NotApplicable));
        Assert.Equal(3, order.Columns.Count);
        // Osgood: no row text, the two ends instead; the header's empty end cells aren't columns.
        Assert.Equal([("", "Boring", "Exciting"), ("", "Hard", "Easy")], osgood.Rows.Select(r => (r.Html, r.LeftLabel!, r.RightLabel!)));
        Assert.Equal(5, osgood.Columns.Count);
        // Named degrees: the label is the value an answer sends (Moodle maps it back).
        Assert.Equal(["Deloc", "Puțin", "Mult", "Complet"], agree.Columns.Select(c => c.Value));
        Assert.Equal(agree.Columns.Select(c => c.Value), agree.Columns.Select(c => c.Label));
    }

    [Fact]
    public void Page_three_has_the_slider_number_date_text_and_essay_and_the_submit_ids()
    {
        var page = LabQuestionnaires.Page("full: page 3, blank");
        Assert.Equal((3, true, false), (page.Page, page.HasPrevious, page.HasNext));
        Assert.True(page.Submit is { QuestionnaireId: > 0, SurveyId: > 0 });
        Assert.Equal([CampusVirtualQuestionnaireKind.Slider, CampusVirtualQuestionnaireKind.Number, CampusVirtualQuestionnaireKind.Date,
            CampusVirtualQuestionnaireKind.Text, CampusVirtualQuestionnaireKind.Essay], page.Questions.Select(q => q.Question.Kind));
        var slider = Q(page, 0);
        Assert.Equal(new CampusVirtualQuestionnaireSlider(0, 10, 1, "Too little", "Too much", "Just right"), slider.Slider);
        Assert.Equal("5", slider.Answer!.Value); // the starting value: the app sends it as the answer
        Assert.True(Q(page, 1).Required);
    }

    [Fact]
    public void Saved_answers_come_back_on_their_page_and_in_a_review()
    {
        var page = LabQuestionnaires.Page("full: page 1, saved");
        Assert.Equal(LabQuestionnaires.ResponseId, page.ResponseId);
        Assert.Equal("1", Q(page, 1).Answer!.Value);
        var other = Q(page, 2).Options.Single(o => o.Other).Value;
        Assert.Equal((other, "Friday evening"), (Q(page, 2).Answer!.Value!, Q(page, 2).Answer!.Other!));
        Assert.Equal(2, Q(page, 3).Answer!.Values!.Count);
        Assert.Equal("Pair work", Q(page, 3).Answer!.Other);
        Assert.NotNull(Q(page, 4).Answer!.Value);

        var review = LabQuestionnaires.Page("full: review");
        Assert.True(review.Completed);
        Assert.Equal(15, review.Questions.Count);
        var questions = review.Questions.Select(q => q.Question).ToList();
        Assert.Equal("Mult", questions.Single(q => q.Kind == CampusVirtualQuestionnaireKind.Rate && q.Columns[0].Value == "Deloc").Answer!.Rows!.Single().Value);
        var answers = questions.Where(q => q.Kind != CampusVirtualQuestionnaireKind.Rate && q.Answer is not null)
            .ToDictionary(q => q.Kind.ToString(), q => q.Answer!);
        Assert.Equal("6.5", answers["Number"].Value);
        Assert.Equal("2026-11-20", answers["Date"].Value);
        Assert.Equal("Line one\nLine two", answers["Essay"].Value); // stored as HTML paragraphs, given as lines
        Assert.Equal("7", answers["Slider"].Value);
    }

    [Fact]
    public void A_refused_page_comes_back_with_moodles_notice_and_a_page_past_the_last_has_no_questions()
    {
        var refused = LabQuestionnaires.Page("full: next from page 1, required missing");
        Assert.Equal(1, refused.Page);
        Assert.StartsWith("Vă rugăm să răspundeți la întrebările obligatorii", refused.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("&", LabQuestionnaires.Page("full: submit, decimal comma").Notice, StringComparison.Ordinal); // entities decoded
        Assert.Empty(LabQuestionnaires.Page("full: page 4, past the last").Questions);
        Assert.True(Questionnaires.IsIndex(LabQuestionnaires.Content("once: page 1, answered").Html));
    }

    [Fact]
    public void The_answers_become_the_fields_the_lab_was_sent()
    {
        var page1 = LabQuestionnaires.Page("full: page 1, blank");
        var expected1 = LabQuestionnaires.Sent("full: next from page 1").Where(a => a.Key.StartsWith("response_", StringComparison.Ordinal)).ToDictionary();
        var (q1, q2, q3, q4) = (Q(page1, 1), Q(page1, 2), Q(page1, 3), Q(page1, 4));
        var otherChoice = q2.Options.Single(o => o.Other).Value;
        var checks = q3.Options.Where(o => expected1.ContainsKey($"response_5_{q3.Id}_{o.Value}")).Select(o => o.Value).ToList();
        var (fields, problems) = QuestionnaireAnswers.Fields(page1,
        [
            new(q1.Id!.Value, Value: "1"),
            new(q2.Id!.Value, Value: otherChoice, Other: "Friday evening"),
            new(q3.Id!.Value, Values: checks, Other: "Pair work"),
            new(q4.Id!.Value, Value: expected1[$"response_6_{q4.Id}"]),
        ], requireAll: true);
        Assert.Empty(problems);
        Assert.Equal(expected1.OrderBy(f => f.Key), fields.ToDictionary().OrderBy(f => f.Key));

        var page2 = LabQuestionnaires.Page("full: page 2, blank");
        var expected2 = LabQuestionnaires.Sent("full: next from page 2").Where(a => a.Key.StartsWith("response_", StringComparison.Ordinal)).ToDictionary();
        var answers2 = page2.Questions.Select(q => q.Question).Select(q => new CampusVirtualQuestionnaireAnswer(q.Id!.Value,
            Rows: q.Rows.Where(r => expected2.ContainsKey($"response_8_{q.Id}_{r.Id}")).ToDictionary(r => r.Id, r => expected2[$"response_8_{q.Id}_{r.Id}"]))).ToList();
        var (fields2, problems2) = QuestionnaireAnswers.Fields(page2, answers2, requireAll: true);
        Assert.Empty(problems2);
        Assert.Equal(expected2.OrderBy(f => f.Key), fields2.ToDictionary().OrderBy(f => f.Key));

        var page3 = LabQuestionnaires.Page("full: page 3, blank");
        var expected3 = LabQuestionnaires.Sent("full: submit").Where(a => a.Key.StartsWith("response_", StringComparison.Ordinal)).ToDictionary();
        var ids3 = page3.Questions.Select(q => q.Question.Id!.Value).ToList();
        var (fields3, problems3) = QuestionnaireAnswers.Fields(page3,
        [
            new(ids3[0], Value: "7"),
            new(ids3[1], Value: "6,5"), // a decimal comma, as a Romanian keyboard types it: sent as 6.5
            new(ids3[2], Value: "2026-11-20"),
            new(ids3[3], Value: "Useful"),
            new(ids3[4], Value: "Line one\nLine two"),
        ], requireAll: true);
        Assert.Empty(problems3);
        Assert.Equal(expected3.OrderBy(f => f.Key), fields3.ToDictionary().OrderBy(f => f.Key));
    }

    /// <summary>An essay begun on Campus Virtual, sent back as it was read, stays as Moodle stores it; changed, it is the new
    /// text; left out or emptied, it goes.</summary>
    [Fact]
    public void An_essay_sent_back_as_read_keeps_its_formatting()
    {
        var (html, blank) = LabQuestionnaires.Content("full: page 3, blank");
        var id = LabQuestionnaires.Page("full: page 3, blank").Questions.Single(q => q.Question.Kind == CampusVirtualQuestionnaireKind.Essay).Question.Id!.Value;
        const string stored = "<p>The <strong>best</strong> labs:</p><ul><li>one</li><li>two</li></ul>";
        QuestionnairePageForm Page(string essay) => Questionnaires.ParsePage(html,
            blank.Append(new($"response_3_{id}", JsonSerializer.SerializeToElement(essay))).GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.Last().Value));
        string? Sent(QuestionnairePageForm page, string? value)
        {
            var (fields, problems) = QuestionnaireAnswers.Fields(page, value is null ? [] : [new(id, Value: value)], requireAll: false);
            Assert.Empty(problems);
            return fields.SingleOrDefault().Value;
        }

        var page = Page(stored);
        var question = page.Questions.Single(q => q.Question.Id == id).Question;
        Assert.True(question.AnswerHasFormatting);
        var read = question.Answer!.Value!;
        Assert.Equal("The best labs:\none\ntwo", read);
        Assert.Equal(stored, Sent(page, read));
        Assert.Equal(stored, Sent(page, read.Replace("\n", "\r\n", StringComparison.Ordinal) + "\n"));
        Assert.Equal(stored, Sent(page, "The best labs: one two")); // as phone apps before api#169 send it untouched
        Assert.Equal("<p>The best labs:</p><p>one</p>", Sent(page, "The best labs:\none"));
        Assert.Null(Sent(page, ""));
        Assert.Null(Sent(page, null));

        Assert.False(Page("<p>Line one</p><p>Line two</p>").Questions.Single(q => q.Question.Id == id).Question.AnswerHasFormatting);
        // Escaped, a text of the longest allowed can be longer than what is sent: refused, not an error of ours.
        Assert.Equal(CampusVirtualInputProblemKind.TooLong, Assert.Single(QuestionnaireAnswers.Fields(page,
            [new(id, Value: new string('&', QuestionnaireAnswers.MaxEssayChars))], requireAll: false).Problems).Kind);
    }

    [Fact]
    public void Answers_that_dont_fit_their_question_are_refused_each_with_its_question()
    {
        var page1 = LabQuestionnaires.Page("full: page 1, blank");
        var (label, yesNo, slot, helped, group) = (Q(page1, 0), Q(page1, 1), Q(page1, 2), Q(page1, 3), Q(page1, 4));
        var other = slot.Options.Single(o => o.Other).Value;
        IReadOnlyList<CampusVirtualInputProblem> Problems(bool requireAll, params CampusVirtualQuestionnaireAnswer[] answers) =>
            QuestionnaireAnswers.Fields(page1, answers, requireAll).Problems;

        Assert.Equal([("question", 999L)], Problems(false, new CampusVirtualQuestionnaireAnswer(999, Value: "1")).Select(p => (p.Name!, p.QuestionId!.Value)));
        Assert.Equal("question", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(yesNo.Id!.Value, Value: "1"), new CampusVirtualQuestionnaireAnswer(yesNo.Id!.Value, Value: "0"))).Name);
        Assert.Equal("value", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(yesNo.Id!.Value, Value: "2"))).Name);
        Assert.Equal("other", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(slot.Id!.Value, Value: other))).Name); // "other" without its text
        Assert.Equal("other", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(slot.Id!.Value, Value: slot.Options[0].Value, Other: "x"))).Name);
        Assert.Equal("values", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(helped.Id!.Value, Values: [helped.Options[0].Value, helped.Options[0].Value]))).Name);
        Assert.Equal("values", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(helped.Id!.Value, Values: ["9999"]))).Name);
        Assert.Equal("question", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(group.Id!.Value, Values: [group.Options[0].Value]))).Name);
        Assert.Equal("value", Assert.Single(Problems(false, new CampusVirtualQuestionnaireAnswer(group.Id!.Value, Value: "9999"))).Name);
        Assert.Null(label.Id); // a label can't be answered: it has no id to answer

        // Moving on needs every required question; going back doesn't.
        Assert.Equal([yesNo.Id, slot.Id, group.Id], Problems(true).Select(p => p.QuestionId));
        Assert.All(Problems(true), p => Assert.Equal(CampusVirtualInputProblemKind.Required, p.Kind));
        Assert.Empty(Problems(false));

        var page2 = LabQuestionnaires.Page("full: page 2, blank");
        var quality = Q(page2, 0);
        Assert.Equal("rows", Assert.Single(QuestionnaireAnswers.Fields(page2,
            [new(quality.Id!.Value, Rows: new Dictionary<string, string> { [quality.Rows[0].Id] = "9" })], false).Problems).Name);
        Assert.Equal("rows", Assert.Single(QuestionnaireAnswers.Fields(page2,
            [new(quality.Id!.Value, Rows: new Dictionary<string, string> { ["123456"] = "1" })], false).Problems).Name);

        var page3 = LabQuestionnaires.Page("full: page 3, blank");
        var ids = page3.Questions.Select(q => q.Question.Id!.Value).ToList();
        foreach (var (id, value) in new[] { (ids[0], "11"), (ids[0], "2.5"), (ids[1], "six"), (ids[1], "1e3"), (ids[2], "2026-02-30"), (ids[2], "20/11/2026") })
        {
            Assert.Equal("value", Assert.Single(QuestionnaireAnswers.Fields(page3, [new(id, Value: value)], false).Problems).Name);
        }

        Assert.Equal(CampusVirtualInputProblemKind.TooLong, Assert.Single(QuestionnaireAnswers.Fields(page3,
            [new(ids[3], Value: new string('a', QuestionnaireAnswers.MaxTextChars + 1))], false).Problems).Kind);
    }

    [Fact]
    public void Arguments_are_read_by_whole_key_and_a_submission_time_in_either_language()
    {
        var args = Questionnaires.Args("{ questionnaireid: 9, surveyid: 9, userid: 10, cmid: 204, rid: 3, submit: 1, action: 'submit' }");
        Assert.Equal(("3", "10", "submit"), (args["rid"], args["userid"], args["action"]));
        var expected = new DateTimeOffset(2026, 12, 8, 14, 24, 0, TimeSpan.Zero);
        Assert.Equal(expected, CampusVirtualQuestionnaires.SubmittedAt("Tuesday, 8 December 2026, 16:24"));
        Assert.Equal(expected, CampusVirtualQuestionnaires.SubmittedAt("marți, 8 decembrie 2026, 16:24"));
        Assert.Equal(expected, CampusVirtualQuestionnaires.SubmittedAt("Tuesday, 8 December 2026, 4:24 PM"));
        Assert.Null(CampusVirtualQuestionnaires.SubmittedAt("yesterday"));
        Assert.Null(CampusVirtualQuestionnaires.SubmittedAt("31 February 2026, 10:00"));
    }

    [Fact]
    public void An_unknown_question_type_or_mixed_fields_are_not_guessed()
    {
        var (html, data) = LabQuestionnaires.Content("full: page 3, blank");
        Assert.Throws<QuestionnaireFormatException>(() => Questionnaires.ParsePage(html.Replace("response_9_", "response_12_", StringComparison.Ordinal), data));
        var page1 = LabQuestionnaires.Content("full: page 1, blank").Html;
        // A field of another question inside a question's body.
        var mixed = page1.Replace("CONTENT_OTHERDATA.response_6_", "CONTENT_OTHERDATA.response_6_9", StringComparison.Ordinal)
            .Replace("value=\"76\"", "value=\"76\" [(ngModel)]=\"CONTENT_OTHERDATA.response_6_1\"", StringComparison.Ordinal);
        Assert.Throws<QuestionnaireFormatException>(() => Questionnaires.ParsePage(mixed, data));
    }
}

/// <summary>The allow-list's pinning of <c>tool_mobile_get_content</c>: its uses go out only as themselves, a read never as a
/// write nor the reverse, and nothing else at all.</summary>
public sealed class MobileContentTests
{
    private static readonly KeyValuePair<string, string>[] Answer = [new("response_4_61", "71")];

    [Fact]
    public void Each_use_goes_out_only_in_its_own_direction()
    {
        MoodleParams[] reads = [MobileContent.QuestionnaireIndex(204, 3), MobileContent.QuestionnairePage(204, 3, 2), MobileContent.QuestionnaireReview(204, 3, 7)];
        MoodleParams[] writes =
        [
            MobileContent.QuestionnaireSave(204, 3, 0, 1, true, Answer), MobileContent.QuestionnaireSave(204, 3, 7, 2, false, []),
            MobileContent.QuestionnaireSubmit(204, 3, 9, 9, 7, 3, Answer),
        ];
        foreach (var read in reads)
        {
            MobileContent.Check(read, write: false);
            Assert.Throws<InvalidOperationException>(() => MobileContent.Check(read, write: true));
        }

        foreach (var write in writes)
        {
            MobileContent.Check(write, write: true);
            Assert.Throws<InvalidOperationException>(() => MobileContent.Check(write, write: false));
        }
    }

    public static TheoryData<string, string> Refused => new()
    {
        { "a user id", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=submit&rid=0&pagenum=1&questionnaireid=9&surveyid=9&completed=0&submit=1&userid=10" },
        { "another component", "component=mod_attendance&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000" },
        { "another method", "component=mod_questionnaire&method=mobile_course_view&cmid=204&courseid=3&appversioncode=44000" },
        { "an action never sent", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=delete" },
        { "a read with an answer", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=resume&pagenum=1&response_4_61=71" },
        { "a read with a response id", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=resume&pagenum=1&rid=3" },
        { "a save without its response id", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=nextpage&completeq=1&pagenum=1" },
        { "a field that isn't an answer", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=nextpage&rid=0&completeq=1&pagenum=1&sesskey=x" },
        { "an answer of another shape", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=nextpage&rid=0&completeq=1&pagenum=1&response_4_61_x9=1" },
        { "another app version", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=3950" },
        { "a negative response id", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=nextpage&rid=-1&completeq=1&pagenum=1" },
        { "submitting an unfinished response", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&courseid=3&appversioncode=44000&action=submit&rid=0&pagenum=1&questionnaireid=9&surveyid=9&completed=1&submit=1" },
        { "an argument twice", "component=mod_questionnaire&method=mobile_view_activity&cmid=204&cmid=205&courseid=3&appversioncode=44000" },
    };

    /// <summary>The query-string shorthand as Moodle's form encoding (args[n][name], args[n][value]).</summary>
    private static MoodleParams Of(string query)
    {
        var parameters = new MoodleParams();
        var n = 0;
        foreach (var pair in query.Split('&'))
        {
            var (name, value) = (pair[..pair.IndexOf('=', StringComparison.Ordinal)], pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..]);
            if (name is "component" or "method")
            {
                parameters.Add(name, value);
                continue;
            }

            parameters.Add($"args[{n}][name]", name).Add($"args[{n}][value]", value);
            n++;
        }

        return parameters;
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Anything_else_is_refused_both_ways(string what, string query)
    {
        Assert.NotNull(what);
        var parameters = Of(query);
        Assert.Throws<InvalidOperationException>(() => MobileContent.Check(parameters, write: false));
        Assert.Throws<InvalidOperationException>(() => MobileContent.Check(parameters, write: true));
    }

    [Fact]
    public async Task The_client_refuses_before_anything_goes_out()
    {
        var moodle = new FakeMoodle();
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") },
            Options.Create(new CampusVirtualOptions { BaseUrl = "https://cv.test" }), NullLogger<MoodleClient>.Instance);
        var session = new MoodleSession(Guid.NewGuid(), "token", 3);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireSubmit(204, 3, 9, 9, 7, 3, Answer), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnairePage(204, 3, 1), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(session, MoodleFunctions.MobileContent,
            new MoodleParams().Add("component", "mod_questionnaire").Add("method", "mobile_view_activity"), CancellationToken.None));
        Assert.Empty(moodle.Calls);
    }
}

/// <summary>Questionnaires through the API, against the lab's recorded answers.</summary>
public sealed class CampusVirtualQuestionnairesTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Base = "/me/campus-virtual/questionnaires";

    private static (CampusVirtualApp App, QuestionnaireLab Lab) Lab(PostgresAppFactory factory)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        return (app, new QuestionnaireLab(app.Moodle));
    }

    private static Task<HttpResponseMessage> Post(CampusVirtualApp app, CampusVirtualApp.Student student, string path, object body) =>
        app.Accounts.Send(HttpMethod.Post, path, body, student.AccessToken);

    private static async Task<(HttpStatusCode, string?, JsonElement)> Problem(HttpResponseMessage response) => await CampusVirtualApp.ProblemOf(response);

    /// <summary>Page 1's answers as a client sends them, from its read.</summary>
    private static object[] Page1(CampusVirtualQuestionnairePage page) =>
    [
        new { questionId = page.Questions[1].Id, value = "1" },
        new { questionId = page.Questions[2].Id, value = page.Questions[2].Options.Single(o => o.Other).Value, other = "Friday evening" },
        new { questionId = page.Questions[3].Id, values = new[] { page.Questions[3].Options[0].Value } },
        new { questionId = page.Questions[4].Id, value = page.Questions[4].Options[1].Value },
    ];

    [PostgresFact]
    public async Task A_questionnaire_is_answered_page_by_page_and_submitted()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();

        var questionnaire = await app.Read<CampusVirtualQuestionnaire>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}"));
        Assert.Equal((true, false, (string?)null), (questionnaire.CanAnswer, questionnaire.InProgress, questionnaire.Notice));
        Assert.Equal("Lab feedback (every question type)", questionnaire.Name);
        Assert.EndsWith("/mod/questionnaire/view.php?id=204", questionnaire.CvUrl, StringComparison.Ordinal);

        var page1 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/1"));
        Assert.Equal((1, false, true, 5), (page1.Page, page1.HasPrevious, page1.HasNext, page1.Questions.Count));

        // Required questions unanswered: refused before anything is sent.
        var writes = () => lab.Sent.Count(a => a.GetValueOrDefault("action") is "nextpage" or "previouspage" or "submit");
        var (status, type, body) = await Problem(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/1", new { answers = Array.Empty<object>(), move = "next" }));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal(3, body.GetProperty("inputProblems").GetArrayLength());
        Assert.Equal(0, writes());

        var page2 = await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/1",
            new { answers = Page1(page1), move = "next" }));
        Assert.Equal((2, true, true), (page2.Page, page2.HasPrevious, page2.HasNext));
        var save = lab.Sent.Single(a => a.GetValueOrDefault("action") == "nextpage");
        Assert.Equal(("0", "1", "1"), (save["rid"], save["pagenum"], save["completeq"])); // the fresh read's response id: none yet
        Assert.False(save.ContainsKey("userid"));
        Assert.Equal("Friday evening", save[$"response_4_{page1.Questions[2].Id}_o{page1.Questions[2].Options.Single(o => o.Other).Value}"]);

        // In progress now: the start page says so, and doesn't list the response in progress as submitted.
        questionnaire = await app.Read<CampusVirtualQuestionnaire>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}"));
        Assert.Equal((true, 0), (questionnaire.InProgress, questionnaire.Submissions.Count));

        // Back from page 2 saves it as it is (no required check) and answers page 1 with its saved answers.
        var back = await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/2",
            new { answers = Array.Empty<object>(), move = "previous" }));
        Assert.Equal(1, back.Page);
        Assert.Equal("Friday evening", back.Questions[2].Answer!.Other);
        Assert.Equal(LabQuestionnaires.ResponseId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            lab.Sent.Single(a => a.GetValueOrDefault("action") == "previouspage")["rid"]);

        // No moving past the ends, and no submitting before the last page.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), Pick(await Problem(await Post(app, student,
            $"{Base}/{LabQuestionnaires.Full}/pages/1", new { answers = Array.Empty<object>(), move = "previous" }))));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), Pick(await Problem(await Post(app, student,
            $"{Base}/{LabQuestionnaires.Full}/pages/3", new { answers = Array.Empty<object>(), move = "next" }))));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), Pick(await Problem(await Post(app, student,
            $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 2, answers = Array.Empty<object>(), confirm = true }))));

        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        var ids = page3.Questions.Select(q => q.Id!.Value).ToList();
        object[] last =
        [
            new { questionId = ids[0], value = "7" }, new { questionId = ids[1], value = "6,5" }, new { questionId = ids[2], value = "2026-11-20" },
            new { questionId = ids[3], value = "Useful" }, new { questionId = ids[4], value = "Line one\nLine two" },
        ];
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), Pick(await Problem(await Post(app, student,
            $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 3, answers = last }))));
        Assert.Equal(0, lab.Sent.Count(a => a.GetValueOrDefault("action") == "submit"));

        var submitted = await app.Read<CampusVirtualQuestionnaire>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit",
            new { page = 3, answers = last, confirm = true }));
        var submit = lab.Sent.Single(a => a.GetValueOrDefault("action") == "submit");
        Assert.Equal(("6.5", "<p>Line one</p><p>Line two</p>", "1", "0"), (submit[$"response_10_{ids[1]}"], submit[$"response_3_{ids[4]}"], submit["submit"],
            submit["completed"]));
        Assert.False(submit.ContainsKey("userid"));
        Assert.Equal(LabQuestionnaires.Page("full: page 3, blank").Submit!.QuestionnaireId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            submit["questionnaireid"]);
        var submission = Assert.Single(submitted.Submissions);
        Assert.Equal(LabQuestionnaires.ResponseId, submission.Id);
        Assert.NotNull(submission.SubmittedAt);

        var review = await app.Read<CampusVirtualQuestionnaireReview>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/submissions/{submission.Id}"));
        Assert.Equal(15, review.Questions.Count);
        Assert.Equal("Line one\nLine two", review.Questions.Single(q => q.Kind == CampusVirtualQuestionnaireKind.Essay).Answer!.Value);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/submissions/999999")).StatusCode);
    }

    /// <summary>The last page saved going back, then changed (one answer taken out) and submitted: only what was sent is there, as on
    /// Moodle's website. The plugin's own submit would add it to the old answers (#198).</summary>
    [PostgresFact]
    public async Task A_last_page_saved_before_is_sent_with_its_new_answers_only()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        var ids = page3.Questions.Select(q => q.Id!.Value).ToList();
        object[] Answers(string slider, string number, string date, string? text, string essay) =>
        [
            new { questionId = ids[0], value = slider }, new { questionId = ids[1], value = number }, new { questionId = ids[2], value = date },
            new { questionId = ids[3], value = text }, new { questionId = ids[4], value = essay },
        ];
        await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/3",
            new { answers = Answers("2", "1.5", "2026-11-01", "old", "Old essay"), move = "previous" }));
        page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        Assert.Equal(["2", "1.5", "2026-11-01", "old", "Old essay"], page3.Questions.Select(q => q.Answer!.Value));

        var last = Answers("8", "6,50", "2026-12-20", null, "New essay\nwith 1 < 2 & \"more\"");
        lab.RefuseNextSave = true; // refused by a rule the page doesn't show: the new answers are on the page, nothing is sent
        var (status, type, body) = await Problem(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 3, answers = last, confirm = true }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused", false), (status, type, body.TryGetProperty("mayBeWritten", out var _)));
        page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        Assert.Equal(["8", "6.50", "2026-12-20", null, "New essay\nwith 1 < 2 & \"more\""], page3.Questions.Select(q => q.Answer?.Value));

        await app.Read<CampusVirtualQuestionnaire>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 3, answers = last, confirm = true }));
        Assert.Equal(4, lab.LastPage.Count);
        Assert.Equal(4, lab.LastPage.Select(f => f.Key).Distinct().Count());
        Assert.DoesNotContain(lab.LastPage, f => f.Value.Contains("old", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A line of text and an "other" text are cleaned as HTML by Moodle: what the student typed goes escaped, and comes back as typed.</summary>
    [Theory]
    [InlineData("R&D", "R&amp;D")]
    [InlineData("I like <this> one", "I like &lt;this&gt; one")]
    [InlineData("1 &lt; 2, typed so", "1 &amp;lt; 2, typed so")]
    [InlineData("ăîșțâ \"q\" 'x' 5€", "ăîșțâ \"q\" 'x' 5€")]
    public void A_typed_text_survives_moodles_cleaning(string typed, string sent)
    {
        var (html, data) = LabQuestionnaires.Content("full: page 3, blank");
        var page = Questionnaires.ParsePage(html, data);
        var text = page.Questions.Single(q => q.Question.Kind == CampusVirtualQuestionnaireKind.Text);
        var (fields, problems) = QuestionnaireAnswers.Fields(page, [new CampusVirtualQuestionnaireAnswer(text.Question.Id!.Value, Value: typed)], requireAll: false);
        Assert.Empty(problems);
        var field = Assert.Single(fields);
        Assert.Equal(sent, field.Value);
        var stored = new Dictionary<string, JsonElement>(data) { [field.Key] = JsonSerializer.SerializeToElement(field.Value) };
        Assert.Equal(typed, Questionnaires.ParsePage(html, stored).Questions.Single(q => q.Question.Id == text.Question.Id).Question.Answer!.Value);

        (html, data) = LabQuestionnaires.Content("full: page 1, blank");
        page = Questionnaires.ParsePage(html, data);
        var slot = page.Questions.First(q => q.Question.Options.Any(o => o.Other));
        var other = slot.Question.Options.Single(o => o.Other).Value;
        (fields, problems) = QuestionnaireAnswers.Fields(page, [new CampusVirtualQuestionnaireAnswer(slot.Question.Id!.Value, Value: other, Other: typed)], requireAll: false);
        Assert.Empty(problems);
        Assert.Equal(sent, fields.Single(f => f.Key.EndsWith($"_o{other}", StringComparison.Ordinal)).Value);
        stored = new Dictionary<string, JsonElement>(data);
        foreach (var (key, value) in fields)
        {
            stored[key] = JsonSerializer.SerializeToElement(value);
        }

        Assert.Equal(typed, Questionnaires.ParsePage(html, stored).Questions.Single(q => q.Question.Id == slot.Question.Id).Question.Answer!.Other);
    }

    /// <summary>An answer that skips the last page ends the questionnaire, as on the website: no question that doesn't apply, and the response is
    /// sent from there. Changed so that the page applies again, it is shown, with what was saved on it (#200).</summary>
    [PostgresFact]
    public async Task A_skipped_last_page_is_the_end_and_is_sent_from_there()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var pages = $"{Base}/{LabQuestionnaires.Full}/pages";
        async Task<CampusVirtualQuestionnairePage> Page(int page) => await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{pages}/{page}"));
        var page2 = await Page(2);
        var answers = page2.Questions.Where(q => q.Required).Select(q => new { questionId = q.Id, rows = q.Rows.ToDictionary(r => r.Id, _ => q.Columns[0].Value) }).ToArray();
        async Task<CampusVirtualQuestionnairePage> Move(int page, string move) =>
            await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{pages}/{page}", new { answers = move == "next" ? answers : [], move }));
        async Task<HttpResponseMessage> Submit(int page) => await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit", new { page, answers = Array.Empty<object>(), confirm = true });

        // It applies: shown, and what was saved on it before is still there after asking.
        var last = await Move(2, "next");
        Assert.Equal((3, false, 5), (last.Page, last.End, last.Questions.Count));
        await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{pages}/3", new { answers = new[] { new { questionId = last.Questions[3].Id, value = "R&D" } }, move = "previous" }));
        last = await Move(2, "next");
        Assert.Equal("R&D", last.Questions[3].Answer!.Value);
        Assert.Equal("R&D", (await Page(3)).Questions[3].Answer!.Value);

        // It doesn't: the end, whose page can be read again, gone back from, and sent from, with nothing left of the skipped page.
        lab.SkipsLast = true;
        var end = await Move(2, "next");
        Assert.Equal((4, true, true, false, 0), (end.Page, end.End, end.HasPrevious, end.HasNext, end.Questions.Count));
        Assert.True((await Page(4)).End);
        Assert.Equal(2, (await Move(4, "previous")).Page);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), Pick(await Problem(await Post(app, student, $"{pages}/4", new { answers = Array.Empty<object>(), move = "next" }))));

        // Changed on another device meanwhile: asked again, and not sent.
        lab.SkipsLast = false;
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), Pick(await Problem(await Submit(4))));
        Assert.Equal(QuestionnaireLab.State.InProgress, lab.Full);
        lab.SkipsLast = true;
        var sent = await app.Read<CampusVirtualQuestionnaire>(await Submit(4));
        Assert.Equal((CampusVirtualQuestionnaireStatus.Sent, 0), (sent.Latest!.Status, lab.LastPage.Count));
        Assert.Equal("4", lab.Sent.Single(a => a.GetValueOrDefault("action") == "submit")["pagenum"]);
    }

    /// <summary>Asking whether the last page applies failed: it is shown as Campus Virtual gave it, its saved answers with it.</summary>
    [PostgresFact]
    public async Task A_last_page_is_shown_when_it_cant_be_asked_about()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page2 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/2"));
        app.Moodle.Override = call => call.Fields.Values.Contains("previouspage") ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var last = await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/2",
            new { answers = page2.Questions.Where(q => q.Required).Select(q => new { questionId = q.Id, rows = q.Rows.ToDictionary(r => r.Id, _ => q.Columns[0].Value) }), move = "next" }));
        Assert.Equal((3, false, 5), (last.Page, last.End, last.Questions.Count));
    }

    private static async Task<CampusVirtualQuestionnaire> Read(CampusVirtualApp app, CampusVirtualApp.Student student, long cmid = LabQuestionnaires.Full) =>
        await app.Read<CampusVirtualQuestionnaire>(await app.Get(student, $"{Base}/{cmid}"));

    /// <summary>A response begun and never sent, in a questionnaire that then closes: Campus Virtual lists it as a sent one. It is told as begun as long
    /// as nothing saved it since, as unknown otherwise, and never as sent (#201).</summary>
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_begun_and_never_sent_isnt_told_as_sent_once_it_closes(bool unreadable)
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Unreadable = unreadable;
        Assert.Null((await Read(app, student)).Latest);
        var page1 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/1"));
        await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/1", new { answers = Page1(page1), move = "next" }));
        lab.SavedAt = app.Accounts.Clock.GetUtcNow();

        var open = await Read(app, student);
        Assert.Equal((true, true, LabQuestionnaires.ResponseId, CampusVirtualQuestionnaireStatus.Begun, 0),
            (open.CanAnswer, open.InProgress, open.Latest!.Id!.Value, open.Latest.Status, open.Submissions.Count));

        app.Accounts.Clock.Advance(TimeSpan.FromHours(5));
        lab.Closed = true;
        var closed = await Read(app, student);
        Assert.StartsWith("Chestionarul a fost închis pe", closed.Notice, StringComparison.Ordinal);
        Assert.Equal((false, true, LabQuestionnaires.ResponseId, CampusVirtualQuestionnaireStatus.Begun, 0),
            (closed.CanAnswer, closed.InProgress, closed.Latest!.Id!.Value, closed.Latest.Status, closed.Submissions.Count));
        if (unreadable)
        {
            return;
        }

        // Its answers can still be read: they are nowhere else. Saved again later (on the website, before it closed): sent then, or not.
        await app.Read<CampusVirtualQuestionnaireReview>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/submissions/{LabQuestionnaires.ResponseId}"));
        lab.SavedAt = app.Accounts.Clock.GetUtcNow().AddMinutes(-30);
        closed = await Read(app, student);
        Assert.Equal((false, CampusVirtualQuestionnaireStatus.Unknown, 0), (closed.InProgress, closed.Latest!.Status, closed.Submissions.Count));
    }

    [PostgresFact]
    public async Task What_was_sent_is_known_after_it_closes_and_what_nobody_saw_is_unknown()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();

        // Answered on the website, closed, never opened here before: nobody can say. Already answered, by Moodle's own notice: sent.
        (lab.Full, lab.Closed) = (QuestionnaireLab.State.Submitted, true);
        var never = await Read(app, student);
        Assert.Equal((false, CampusVirtualQuestionnaireStatus.Unknown, 0), (never.InProgress, never.Latest!.Status, never.Submissions.Count));
        lab.OnceAnswered = true;
        Assert.Equal(CampusVirtualQuestionnaireStatus.Sent, (await Read(app, student, LabQuestionnaires.Once)).Latest!.Status);

        // Seen open once, after it was sent: known from then on.
        lab.Closed = false;
        Assert.Equal((CampusVirtualQuestionnaireStatus.Sent, 1), ((await Read(app, student)).Latest!.Status, (await Read(app, student)).Submissions.Count));
        lab.Closed = true;
        var known = await Read(app, student);
        Assert.Equal((false, false, CampusVirtualQuestionnaireStatus.Sent, 1), (known.CanAnswer, known.InProgress, known.Latest!.Status, known.Submissions.Count));
    }

    /// <summary>A submission that goes wrong: refused because it has just closed, or lost on the way.</summary>
    [PostgresFact]
    public async Task A_submission_that_didnt_arrive_is_never_told_as_sent()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        object[] last = [new { questionId = page3.Questions[1].Id, value = "6.5" }];
        var submit = () => Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 3, answers = last, confirm = true });
        lab.SavedAt = app.Accounts.Clock.GetUtcNow();

        // Lost on the way: open, it is begun still; closed before anyone looked, nobody knows.
        app.Moodle.Override = call => call.Fields.Values.Contains("submit") && call.Fields.Values.Contains("questionnaireid") ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var (status, type, body) = await Problem(await submit());
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable", true), (status, type, body.GetProperty("mayBeWritten").GetBoolean()));
        lab.Closed = true;
        Assert.Equal((false, CampusVirtualQuestionnaireStatus.Unknown, 0), await Say());
        lab.Closed = false;
        Assert.Equal((true, CampusVirtualQuestionnaireStatus.Begun, 0), await Say());
        app.Moodle.Override = null;

        // It closes between the fresh read and the submission: Campus Virtual answers its start page, as after a sent one, with the notice.
        lab.ClosesOnSubmit = true;
        (status, type, body) = await Problem(await submit());
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), (status, type));
        Assert.StartsWith("Nothing was sent. Chestionarul a fost închis pe", body.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal((true, CampusVirtualQuestionnaireStatus.Begun, 0), await Say());

        async Task<(bool, CampusVirtualQuestionnaireStatus, int)> Say()
        {
            var questionnaire = await Read(app, student);
            return (questionnaire.InProgress, questionnaire.Latest!.Status, questionnaire.Submissions.Count);
        }
    }

    /// <summary>One whose responses students can't read back: only our own submission says that it was sent. A read that began before it doesn't
    /// undo that.</summary>
    [PostgresFact]
    public async Task A_submission_from_here_is_known_as_sent_where_campus_virtual_lists_nothing()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        (lab.Full, lab.Unreadable) = (QuestionnaireLab.State.InProgress, true);
        Assert.True((await Read(app, student)).InProgress); // though its start page has no "resume"
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        var sentAt = app.Accounts.Clock.GetUtcNow();
        var sent = await app.Read<CampusVirtualQuestionnaire>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit",
            new { page = 3, answers = new[] { new { questionId = page3.Questions[1].Id, value = "6.5" } }, confirm = true }));
        Assert.Equal((false, LabQuestionnaires.ResponseId, CampusVirtualQuestionnaireStatus.Sent), (sent.InProgress, sent.Latest!.Id!.Value, sent.Latest.Status));

        app.Accounts.Clock.Advance(TimeSpan.FromDays(3));
        foreach (var closed in new[] { false, true })
        {
            lab.Closed = closed;
            var later = await Read(app, student);
            Assert.Equal((CampusVirtualQuestionnaireStatus.Sent, 0), (later.Latest!.Status, later.Submissions.Count));
            Assert.Equal(sentAt, later.Latest.At!.Value, TimeSpan.FromSeconds(1));
        }

        (lab.Closed, lab.Full) = (false, QuestionnaireLab.State.InProgress);
        app.Accounts.Clock.Advance(-TimeSpan.FromDays(4));
        await Read(app, student);
        await using var scope = app.Accounts.App.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>().CampusVirtualQuestionnaireResponses.SingleAsync(r => r.UserId == student.Id);
        Assert.Equal(QuestionnaireResponseState.Sent, row.State);
    }

    /// <summary>What Campus Virtual shows after a submission is compared with what was sent, and said when it differs; answers that can't be
    /// taken out first are never sent.</summary>
    [PostgresFact]
    public async Task A_response_that_reads_back_differently_is_said_and_one_that_cant_be_cleared_isnt_sent()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        var ids = page3.Questions.Select(q => q.Id!.Value).ToList();
        object[] last = [new { questionId = ids[1], value = "6.5" }, new { questionId = ids[3], value = "Useful" }];
        var submit = () => Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit", new { page = 3, answers = last, confirm = true });

        await app.Read<CampusVirtualQuestionnairePage>(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/3", new { answers = last, move = "previous" }));
        lab.KeepsAnswers = true;
        var (status, type, body) = await Problem(await submit());
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed", true), (status, type, body.GetProperty("mayBeWritten").GetBoolean()));
        Assert.Equal((0, QuestionnaireLab.State.InProgress), (lab.Sent.Count(a => a.GetValueOrDefault("action") == "submit"), lab.Full));

        lab.KeepsAnswers = false;
        lab.Review = stored =>
        {
            if (lab.Full == QuestionnaireLab.State.Submitted)
            {
                stored[$"response_2_{ids[3]}"] = "Something else";
            }
        };
        (status, type, body) = await Problem(await submit());
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-written"), (status, type));
        Assert.Equal([ids[3]], body.GetProperty("differs").EnumerateArray().Select(d => d.GetInt64()));
        Assert.Equal(QuestionnaireLab.State.Submitted, lab.Full);
    }

    /// <summary>The client going away between the clearing and the submission doesn't stop it there, with the page empty.</summary>
    [PostgresFact]
    public async Task A_submission_goes_on_when_the_client_goes_away_after_the_clearing()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        using var gone = new CancellationTokenSource();
        var done = new TaskCompletionSource();
        app.Moodle.Override = call =>
        {
            if (call.Function == "tool_mobile_get_content" && call.Fields.Values.Contains("previouspage"))
            {
                gone.Cancel();
            }
            else if (lab.Full == QuestionnaireLab.State.Submitted)
            {
                done.TrySetResult(); // the first read after the submission
            }

            return null;
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Base}/{LabQuestionnaires.Full}/submit")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { page = 3, answers = new[] { new { questionId = page3.Questions[1].Id, value = "6.5" } }, confirm = true }),
        };
        request.Headers.Authorization = new("Bearer", student.AccessToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.Accounts.Client.SendAsync(request, gone.Token));

        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((QuestionnaireLab.State.Submitted, 1), (lab.Full, lab.LastPage.Count));
    }

    /// <summary>Campus Virtual going away between the clearing and the submission: not answered as sent.</summary>
    [PostgresFact]
    public async Task A_failure_before_the_submission_isnt_answered_as_sent()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Full = QuestionnaireLab.State.InProgress;
        var page3 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        app.Moodle.Override = call => call.Function == "tool_mobile_get_content" && lab.Sent.Any(a => a.GetValueOrDefault("action") == "previouspage")
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null;

        var (status, type, body) = await Problem(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit",
            new { page = 3, answers = new[] { new { questionId = page3.Questions[1].Id, value = "6.5" } }, confirm = true }));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable", true), (status, type, body.GetProperty("mayBeWritten").GetBoolean()));
        Assert.Equal(QuestionnaireLab.State.InProgress, lab.Full);
    }

    private static (HttpStatusCode, string?) Pick((HttpStatusCode Status, string? Type, JsonElement Body) problem) => (problem.Status, problem.Type);

    [PostgresFact]
    public async Task Moodles_own_refusal_of_a_page_is_a_refusal_with_its_notice_and_nothing_counts_as_saved()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        var page1 = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/1"));
        lab.RefuseNextSave = true; // a rule the page doesn't show (a text's length, a checkbox maximum): Moodle's own check
        var (status, type, body) = await Problem(await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/pages/1",
            new { answers = Page1(page1), move = "next" }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused"), (status, type));
        Assert.StartsWith("Vă rugăm să răspundeți", body.GetProperty("reasons")[0].GetString(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task One_that_cant_be_answered_says_why_and_its_pages_are_refused()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        foreach (var (cmid, notice) in new[] { (LabQuestionnaires.Closed, "Chestionarul a fost închis"), (LabQuestionnaires.Later, "Acest chestionar nu se va deschide") })
        {
            var q = await app.Read<CampusVirtualQuestionnaire>(await app.Get(student, $"{Base}/{cmid}"));
            Assert.False(q.CanAnswer);
            Assert.StartsWith(notice, q.Notice, StringComparison.Ordinal);
        }

        // Answered once only: after the submit, the start page says so and its pages are 409 with Moodle's notice.
        var once = await app.Read<CampusVirtualQuestionnairePage>(await app.Get(student, $"{Base}/{LabQuestionnaires.Once}/pages/1"));
        var question = Assert.Single(once.Questions);
        var after = await app.Read<CampusVirtualQuestionnaire>(await Post(app, student, $"{Base}/{LabQuestionnaires.Once}/submit",
            new { page = 1, answers = new[] { new { questionId = question.Id, value = question.Options[0].Value } }, confirm = true }));
        Assert.True(lab.OnceAnswered);
        Assert.False(after.CanAnswer);
        Assert.StartsWith("Ați completat deja", after.Notice, StringComparison.Ordinal);
        var (status, type, body) = await Problem(await app.Get(student, $"{Base}/{LabQuestionnaires.Once}/pages/1"));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), (status, type));
        Assert.StartsWith("Ați completat deja", body.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task A_page_that_isnt_there_another_activity_and_an_unknown_template_are_refused()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/4")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/777")).StatusCode); // a quiz
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Base}/123")).StatusCode);
        // A submit from past the last page never goes out: there is no such page.
        Assert.Equal(HttpStatusCode.NotFound, (await Post(app, student, $"{Base}/{LabQuestionnaires.Full}/submit",
            new { page = 4, answers = Array.Empty<object>(), confirm = true })).StatusCode);
        Assert.DoesNotContain(lab.Sent, a => a.GetValueOrDefault("action") == "submit");

        lab.Rewrite = html => html.Replace("response_9_", "response_12_", StringComparison.Ordinal); // a file upload question
        var (status, type, _) = await Problem(await app.Get(student, $"{Base}/{LabQuestionnaires.Full}/pages/3"));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-questionnaire-unsupported"), (status, type));
    }
}
