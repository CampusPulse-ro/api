using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's feedback activity with every item type (C1, cmid 207, feedback 2: two pages, a dependency, ranges) and
/// its project gallery database (C3, cmid 133, database 1: every field type), as recorded for student-api2
/// (CampusPulse-ro/api#103).</summary>
public static class LabFeedbackDatabase
{
    public const long FeedbackCmid = 207;
    public const long FeedbackId = 2;
    public const long DatabaseCmid = 133;
    public const long DatabaseId = 1;

    private static JsonNode Call(string function, string label)
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Moodle", function + ".json")))!;
        return document["calls"]!.AsArray().First(c => (string?)c!["label"] == label)!;
    }

    public static JsonNode Response(string function, string label) => Call(function, label)["response"]!.DeepClone();

    public static JsonNode Request(string function, string label) => Call(function, label)["request"]!.DeepClone();

    public static JsonElement Element(string function, string label) => JsonSerializer.SerializeToElement(Response(function, label));

    public static IReadOnlyList<FeedbackItemForm> Page(string label, IReadOnlyDictionary<long, string>? saved = null, bool numbered = false) =>
        FeedbackActivities.ParseItems(Element("mod_feedback_get_page_items", label), saved ?? new Dictionary<long, string>(), numbered);

    public static IReadOnlyList<CampusVirtualDatabaseField> Fields() => DatabaseActivities.ParseFields(Element("mod_data_get_fields", "gallery"));
}

public sealed class CampusVirtualFeedbackActivityUnitTests
{
    private static CampusVirtualFeedbackItem Item(IReadOnlyList<FeedbackItemForm> page, long id) => page.Single(f => f.Item.Id == id).Item;

    [Fact]
    public void A_pages_items_come_with_their_kinds_options_limits_and_saved_answers()
    {
        var saved = FeedbackActivities.Saved(LabFeedbackDatabase.Element("mod_feedback_get_unfinished_responses", "full, page 0 saved"));
        var first = LabFeedbackDatabase.Page("full, page 0", saved);
        Assert.Equal([CampusVirtualFeedbackKind.Label, CampusVirtualFeedbackKind.Info, CampusVirtualFeedbackKind.OneChoice,
            CampusVirtualFeedbackKind.SeveralChoices, CampusVirtualFeedbackKind.Dropdown], first.Select(f => f.Item.Kind));
        Assert.Equal(("", "The label 1 text goes here"), (Item(first, 11).Text, Item(first, 11).Html));
        Assert.Equal("S1-L-AC-CTIEN4-DSA", Item(first, 12).Answer!.Value); // Moodle fills it in
        var clear = Item(first, 13);
        Assert.Equal(("Were the labs clear?", true, true), (clear.Text, clear.Required, clear.Horizontal));
        Assert.Equal([("1", "Yes"), ("2", "No"), ("3", "Partly")], clear.Options.Select(o => (o.Value, o.Label)));
        Assert.Equal("3", clear.Answer!.Value);
        Assert.Equal(["1", "3"], Item(first, 14).Answer!.Values!); // stored "1|3"
        Assert.Equal(["1", "2", "3", "4"], Item(first, 15).Options.Select(o => o.Label));
        Assert.All(first, f => Assert.Null(f.Item.Number)); // autonumbering off
        Assert.Equal([1, 2, 3, 4], LabFeedbackDatabase.Page("full, page 0", numbered: true).Skip(1).Select(f => f.Item.Number!.Value));

        var second = LabFeedbackDatabase.Page("full, page 1");
        Assert.Equal([CampusVirtualFeedbackKind.SeveralChoices, CampusVirtualFeedbackKind.Rated, CampusVirtualFeedbackKind.Number,
            CampusVirtualFeedbackKind.Text, CampusVirtualFeedbackKind.TextArea], second.Select(f => f.Item.Kind));
        Assert.Equal(["Bad", "Good", "Great"], Item(second, 18).Options.Select(o => o.Label)); // not the "0####" weights
        Assert.Equal((0.0, 40.0), (Item(second, 19).Min!.Value, Item(second, 19).Max!.Value));
        Assert.Equal(10, Item(second, 20).MaxLength); // "20|10": size 20, at most 10
        Assert.Equal(FeedbackActivities.TextAreaMaxChars, Item(second, 21).MaxLength);
        Assert.All(second, f => Assert.Null(f.Item.Answer));

        Assert.Empty(LabFeedbackDatabase.Page("full, page 0 after submitting")); // Moodle gives no items once submitted
    }

    [Fact]
    public void Answers_go_out_as_the_recorded_pages_did()
    {
        static IReadOnlyList<KeyValuePair<string, string>> Recorded(string label) =>
        [
            .. LabFeedbackDatabase.Request("mod_feedback_process_page", label)["responses"]!.AsArray()
                .Select(r => new KeyValuePair<string, string>((string)r!["name"]!, (string)r["value"]!)),
        ];

        var (first, problems) = FeedbackActivities.Fields(LabFeedbackDatabase.Page("full, page 0"),
            [new(13, Value: "3"), new(14, Values: ["3", "1"]), new(15, Value: "2")], requireAll: true);
        Assert.Empty(problems);
        Assert.Equal(Recorded("full, page 0"), first); // a checkbox: name[n] = n, in the options' order

        var (second, none) = FeedbackActivities.Fields(LabFeedbackDatabase.Page("full, page 1"),
        [
            new(17, Values: ["2", "3"]), new(18, Value: "2"), new(19, Value: "12,5"), new(20, Value: " Clear ăîșț "),
            new(21, Value: "Line one\nLine two 😀"),
        ], requireAll: true);
        Assert.Empty(none);
        Assert.Equal(Recorded("full, page 1 (submits)"), second); // a decimal comma goes as a point
    }

    [Fact]
    public void A_text_left_out_goes_as_empty()
    {
        var second = LabFeedbackDatabase.Page("full, page 1");
        var (fields, problems) = FeedbackActivities.Fields(second, [new(18, Value: "2"), new(19, Value: "12,5")], requireAll: true);
        Assert.Empty(problems);
        // Moodle answers "still on this page" without them; the checkboxes (17) it fills in itself.
        Assert.Equal([new("multichoicerated_18", "2"), new("numeric_19", "12.5"), new("textfield_20", ""), new("textarea_21", "")], fields);

        // Going back clears what the student emptied, and a required number left out is still named when moving on.
        Assert.Contains(new KeyValuePair<string, string>("numeric_19", ""), FeedbackActivities.Fields(second, [], requireAll: false).Fields);
        Assert.Contains(FeedbackActivities.Fields(second, [new(18, Value: "2")], requireAll: true).Problems,
            p => p is { Kind: CampusVirtualInputProblemKind.Required, QuestionId: 19 });
    }

    [Fact]
    public void Answers_moodle_would_refuse_without_a_word_are_named_first()
    {
        var first = LabFeedbackDatabase.Page("full, page 0");
        var second = LabFeedbackDatabase.Page("full, page 1");
        static IEnumerable<(CampusVirtualInputProblemKind, string?, long?)> Of(IReadOnlyList<CampusVirtualInputProblem> problems) =>
            problems.Select(p => (p.Kind, p.Name, p.QuestionId));

        // Moving on needs the required item; going back doesn't.
        Assert.Equal([(CampusVirtualInputProblemKind.Required, null, 13L)],
            Of(FeedbackActivities.Fields(first, [new(14, Values: ["1"])], requireAll: true).Problems));
        Assert.Empty(FeedbackActivities.Fields(first, [new(14, Values: ["1"])], requireAll: false).Problems);

        Assert.Equal(
            [
                (CampusVirtualInputProblemKind.Answer, "value", 13L), // no fourth option
                (CampusVirtualInputProblemKind.Answer, "values", 14L), // a value for checkboxes
                (CampusVirtualInputProblemKind.Answer, "question", 11L), // a label takes no answer
                (CampusVirtualInputProblemKind.Answer, "question", 12L), // nor an info item
                (CampusVirtualInputProblemKind.Answer, "question", 19L), // not on this page
            ],
            Of(FeedbackActivities.Fields(first, [new(13, Value: "4"), new(14, Value: "1"), new(11, Value: "x"), new(12, Value: "x"), new(19, Value: "1")],
                requireAll: false).Problems));
        Assert.Equal([(CampusVirtualInputProblemKind.Answer, "question", 13L)],
            Of(FeedbackActivities.Fields(first, [new(13, Value: "1"), new(13, Value: "2")], requireAll: false).Problems)); // twice
        Assert.Equal([(CampusVirtualInputProblemKind.Answer, "values", 14L)],
            Of(FeedbackActivities.Fields(first, [new(13, Value: "1"), new(14, Values: ["1", "1"])], requireAll: true).Problems));

        var outOfRange = FeedbackActivities.Fields(second, [new(18, Value: "2"), new(19, Value: "99")], requireAll: true).Problems;
        Assert.Equal([(CampusVirtualInputProblemKind.Answer, "value", 19L)], Of(outOfRange)); // the recorded refusal, named
        Assert.Equal([(CampusVirtualInputProblemKind.Answer, "value", 19L)],
            Of(FeedbackActivities.Fields(second, [new(18, Value: "2"), new(19, Value: "twelve")], requireAll: true).Problems));
        var tooLong = Assert.Single(FeedbackActivities.Fields(second, [new(18, Value: "2"), new(19, Value: "12"), new(20, Value: "Supercalifragilistic")],
            requireAll: true).Problems);
        Assert.Equal((CampusVirtualInputProblemKind.TooLong, 10, 20L), (tooLong.Kind, tooLong.Max!.Value, tooLong.QuestionId!.Value));
        Assert.Empty(FeedbackActivities.Fields(second, [new(18, Value: "2"), new(19, Value: "0"), new(20, Value: "😀😀😀😀😀😀😀😀😀😀")], requireAll: true)
            .Problems); // ten characters, as Moodle counts them
        Assert.Equal([(CampusVirtualInputProblemKind.Required, null, 18L), (CampusVirtualInputProblemKind.Required, null, 19L)],
            Of(FeedbackActivities.Fields(second, [new(19, Value: " ")], requireAll: true).Problems));
    }

    [Fact]
    public void An_item_it_doesnt_know_is_not_guessed()
    {
        var page = LabFeedbackDatabase.Response("mod_feedback_get_page_items", "full, page 0");
        page["items"]![2]!["typ"] = "captcha";
        Assert.Throws<FeedbackFormatException>(() => FeedbackActivities.ParseItems(JsonSerializer.SerializeToElement(page), new Dictionary<long, string>(), false));
        page = LabFeedbackDatabase.Response("mod_feedback_get_page_items", "full, page 0");
        page["items"]![2]!["presentation"] = "x>>>>>Yes|No";
        Assert.Throws<FeedbackFormatException>(() => FeedbackActivities.ParseItems(JsonSerializer.SerializeToElement(page), new Dictionary<long, string>(), false));
    }
}

public sealed class CampusVirtualDatabaseUnitTests
{
    private static CampusVirtualFileRef? FileRef(JsonElement f) =>
        new(Guid.NewGuid(), f.GetProperty("filename").GetString()!, f.GetProperty("mimetype").GetString(), f.GetProperty("filesize").GetInt64(), null);

    [Fact]
    public void Fields_come_with_their_kinds_options_and_whether_the_app_can_fill_them()
    {
        var fields = LabFeedbackDatabase.Fields();
        Assert.Equal(
            [
                CampusVirtualDatabaseFieldKind.Text, CampusVirtualDatabaseFieldKind.TextArea, CampusVirtualDatabaseFieldKind.Number, CampusVirtualDatabaseFieldKind.Date,
                CampusVirtualDatabaseFieldKind.Menu, CampusVirtualDatabaseFieldKind.RadioButtons, CampusVirtualDatabaseFieldKind.Checkboxes,
                CampusVirtualDatabaseFieldKind.MultiMenu, CampusVirtualDatabaseFieldKind.Url, CampusVirtualDatabaseFieldKind.File, CampusVirtualDatabaseFieldKind.Picture,
            ],
            fields.Select(f => f.Kind));
        Assert.Equal(("Title", "This is testField - 1", true), (fields[0].Name, fields[0].Description, fields[0].Required));
        Assert.Equal(["opt1", "opt2", "opt3", "opt4"], fields[6].Options);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9], fields.Where(f => f.CanFill).Select(f => f.Id)); // not the file and the picture
    }

    [Fact]
    public void An_entrys_values_come_by_field_in_the_fields_order_with_dates_options_and_files()
    {
        var fields = LabFeedbackDatabase.Fields();
        var entries = LabFeedbackDatabase.Element("mod_data_get_entries", "gallery, first page").GetProperty("entries").EnumerateArray().ToList();
        var full = DatabaseActivities.ParseEntry(entries[1], fields, moodleUserId: 3, approval: false, FileRef, html => html);
        Assert.Equal((3L, "Test Student", true, false), (full.Id, full.Author, full.Mine, full.AwaitingApproval));
        var values = full.Values.ToDictionary(v => v.FieldId);
        Assert.Equal("Lab gallery entry ăîșț", values[1].Text);
        Assert.Equal("<p>Long description 😀</p>", values[2].Html);
        Assert.Equal("4", values[3].Text);
        Assert.Equal(new DateOnly(2027, 1, 15), values[4].Date); // midnight UTC, the same day in Romania
        Assert.Equal(("menu2", "radioopt1"), (values[5].Text, values[6].Text));
        Assert.Equal(["opt1", "opt2"], values[7].Values!);
        Assert.Equal(["multimenu1", "multimenu3"], values[8].Values!);
        Assert.Equal("https://example.org/project", values[9].Text);
        Assert.Equal("Lab 1 - Statement.pdf", Assert.Single(values[10].Files!).Name);
        Assert.Equal(("diagram.png", "Screenshot"), (Assert.Single(values[11].Files!).Name, values[11].Text)); // not its thumbnail

        var sparse = DatabaseActivities.ParseEntry(entries[0], fields, 3, approval: true, FileRef, html => html);
        Assert.Equal((false, true), (sparse.Mine, sparse.AwaitingApproval)); // someone else's, not approved yet
        Assert.Equal([1L, 2, 3, 5, 6, 7, 8, 9], sparse.Values.Select(v => v.FieldId)); // no date, file or picture given
        var shuffled = DatabaseActivities.ParseEntry(entries[5], fields, 3, false, FileRef, html => html);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], shuffled.Values.Select(v => v.FieldId)); // Moodle listed them out of order
    }

    [Fact]
    public void An_entry_goes_out_as_the_recorded_one_did()
    {
        var (data, problems) = DatabaseActivities.Data(LabFeedbackDatabase.Fields(),
        [
            new(1, Value: "Agent entry ăîșț"), new(2, Value: "Line one\nLine two 😀"), new(3, Value: "4,5"), new(4, Value: "2026-11-20"),
            new(5, Value: "menu3"), new(6, Value: "radioopt2"), new(7, Values: ["opt4", "opt2"]), new(8, Values: ["multimenu2"]),
            new(9, Value: "https://example.org/agent"),
        ]);
        Assert.Empty(problems);
        var recorded = LabFeedbackDatabase.Request("mod_data_add_entry", "gallery")["data"]!.AsArray();
        Assert.Equal(recorded.Count, data.Count);
        foreach (var (sent, item) in data.Zip(recorded))
        {
            Assert.Equal(((long)item!["fieldid"]!, (string?)item["subfield"]), (sent.FieldId, sent.Subfield));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse((string)item["value"]!), JsonNode.Parse(sent.Json)), $"{sent.FieldId} {sent.Json}");
        }
    }

    [Fact]
    public void Values_the_fields_dont_take_are_named_before_anything_is_sent()
    {
        var fields = LabFeedbackDatabase.Fields();
        static IEnumerable<(CampusVirtualInputProblemKind, string?, long?)> Of(IReadOnlyList<CampusVirtualInputProblem> problems) =>
            problems.Select(p => (p.Kind, p.Name, p.FieldId));

        Assert.Equal([(CampusVirtualInputProblemKind.Required, null, 1L)], Of(DatabaseActivities.Data(fields, [new(3, Value: "4")]).Problems));
        Assert.Equal([(CampusVirtualInputProblemKind.Empty, null, null)], Of(DatabaseActivities.Data(fields.Select(f => f with { Required = false }).ToList(),
            [new(1, Value: "  "), new(7, Values: [])]).Problems));
        Assert.Equal(
            [
                (CampusVirtualInputProblemKind.Answer, "value", 3L), // not a number
                (CampusVirtualInputProblemKind.Answer, "value", 4L), // no such day
                (CampusVirtualInputProblemKind.Answer, "value", 5L), // not an option
                (CampusVirtualInputProblemKind.Answer, "values", 7L), // an option twice
                (CampusVirtualInputProblemKind.Answer, "values", 8L), // not an option
                (CampusVirtualInputProblemKind.Answer, "value", 9L), // not a web address
                (CampusVirtualInputProblemKind.Answer, "field", 10L), // a file: Campus Virtual only
                (CampusVirtualInputProblemKind.Answer, "field", 99L),
                (CampusVirtualInputProblemKind.Answer, "field", 1L), // given twice
                (CampusVirtualInputProblemKind.Answer, "value", 6L), // several values for one
            ],
            Of(DatabaseActivities.Data(fields,
            [
                new(1, Value: "A title"), new(3, Value: "four"), new(4, Value: "2026-02-30"), new(5, Value: "menu9"), new(7, Values: ["opt1", "opt1"]),
                new(8, Values: ["english"]), new(9, Value: "example.org/agent"), new(10, Value: "report.pdf"), new(99, Value: "x"), new(1, Value: "Again"),
                new(6, Values: ["radioopt1"]),
            ]).Problems));
        Assert.Equal(["value", "value"], DatabaseActivities.Data(fields, [new(1, Value: "A"), new(4, Value: "1899-12-31"), new(9, Value: "ftp://example.org/x")])
            .Problems.Select(p => p.Name));
        var tooLong = Assert.Single(DatabaseActivities.Data(fields, [new(1, Value: new string('a', DatabaseActivities.TextMaxChars + 1))]).Problems);
        Assert.Equal((CampusVirtualInputProblemKind.TooLong, DatabaseActivities.TextMaxChars), (tooLong.Kind, tooLong.Max!.Value));
    }
}

public sealed class CampusVirtualFeedbackDatabasePinTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly MoodleSession Session = new(Guid.Parse("01938a4b-0000-7000-8000-000000000003"), Token);

    private static (MoodleClient Client, FakeMoodle Moodle) Make()
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        moodle.Answers[MoodleFunctions.FeedbackProcessPage] = _ => new JsonObject { ["jumpto"] = 1, ["completed"] = false, ["warnings"] = new JsonArray() };
        moodle.Answers[MoodleFunctions.DatabaseAddEntry] = _ => new JsonObject
        {
            ["newentryid"] = 1,
            ["generalnotifications"] = new JsonArray(),
            ["fieldnotifications"] = new JsonArray()
        };
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        return (client, moodle);
    }

    private static MoodleParams Page(params (string Name, string Value)[] responses)
    {
        var parameters = new MoodleParams().Add("feedbackid", 2).Add("page", 0).Add("goprevious", false);
        for (var i = 0; i < responses.Length; i++)
        {
            parameters.Add($"responses[{i}][name]", responses[i].Name).Add($"responses[{i}][value]", responses[i].Value);
        }

        return parameters;
    }

    [Fact]
    public async Task A_feedback_page_and_a_database_entry_go_out_only_with_their_own_ids_and_the_items_values()
    {
        var (client, moodle) = Make();
        var none = CancellationToken.None;
        await client.WriteAsync(Session, MoodleFunctions.FeedbackProcessPage, Page(("multichoice_13", "3"), ("multichoice_14[1]", "1"), ("textarea_21", "x")),
            none);
        await client.WriteAsync(Session, MoodleFunctions.DatabaseAddEntry, new MoodleParams().Add("databaseid", 1).Add("data[0][fieldid]", 2)
            .Add("data[0][subfield]", "").Add("data[0][value]", "\"<p>a</p>\"").Add("data[1][fieldid]", 2).Add("data[1][subfield]", "content1")
            .Add("data[1][value]", "\"1\"").Add("data[2][fieldid]", 4).Add("data[2][subfield]", "day").Add("data[2][value]", "\"20\""), none);
        Assert.Equal(2, moodle.Calls.Count);

        MoodleParams[] feedbackRefused =
        [
            Page(("multichoice_13", "3")).Add("courseid", 3), // a site feedback's course
            Page(("courseid", "3")),
            Page(("userid", "4")),
            new MoodleParams().Add("feedbackid", 2).Add("page", 0), // the direction always said
            Page().Add("feedbackid", 3),
            new MoodleParams().Add("feedbackid", 2).Add("page", 0).Add("goprevious", false).Add("responses[1][name]", "numeric_19")
                .Add("responses[1][value]", "1"), // not numbered from 0
            Page().Add("responses[0][label]", "x"),
            new MoodleParams().Add("feedbackid", "2 OR 1").Add("page", 0).Add("goprevious", false),
        ];
        foreach (var call in feedbackRefused)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(Session, MoodleFunctions.FeedbackProcessPage, call, none));
        }

        MoodleParams[] databaseRefused =
        [
            new MoodleParams().Add("databaseid", 1).Add("groupid", 5).Add("data[0][fieldid]", 1).Add("data[0][value]", "\"a\""),
            new MoodleParams().Add("databaseid", 1).Add("data[0][fieldid]", 1).Add("data[0][subfield]", "content2").Add("data[0][value]", "\"a\""),
            new MoodleParams().Add("databaseid", 1).Add("data[0][fieldid]", "title").Add("data[0][value]", "\"a\""),
            new MoodleParams().Add("databaseid", 1).Add("data[0][name]", "field_1").Add("data[0][value]", "\"a\""),
            new MoodleParams().Add("data[0][fieldid]", 1).Add("data[0][value]", "\"a\""),
            new MoodleParams().Add("databaseid", 1).Add("responses[0][fieldid]", 1),
        ];
        foreach (var call in databaseRefused)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(Session, MoodleFunctions.DatabaseAddEntry, call, none));
        }

        Assert.Equal(2, moodle.Calls.Count); // none of those went out
    }
}

/// <summary>A stand-in for the lab's feedback activity and database: the recorded answers, by what the calls so far did
/// (answers saved on the pages, submitted, an entry added).</summary>
public sealed class FeedbackDatabaseLab
{
    private const string Pages = "mod_feedback_get_page_items";

    public Dictionary<long, string> Saved { get; } = [];

    public bool Submitted { get; set; }

    /// <summary>Moodle refuses the next page save without a word.</summary>
    public bool RefuseNextSave { get; set; }

    public Action<JsonNode>? EditItems { get; set; }

    public Action<JsonNode>? EditAccess { get; set; }

    public Action<JsonNode>? EditFields { get; set; }

    public bool EntryAdded { get; set; }

    public long MoodleUserId { get; set; } = 10;

    public FeedbackDatabaseLab(FakeMoodle moodle)
    {
        moodle.Answers["core_course_get_course_module"] = fields => long.Parse(fields["cmid"], CultureInfo.InvariantCulture) switch
        {
            LabFeedbackDatabase.FeedbackCmid => Module(LabFeedbackDatabase.FeedbackCmid, 3, LabFeedbackDatabase.FeedbackId, "feedback"),
            LabFeedbackDatabase.DatabaseCmid => Module(LabFeedbackDatabase.DatabaseCmid, 5, LabFeedbackDatabase.DatabaseId, "data"),
            777 => Module(777, 3, 1, "quiz"),
            _ => new JsonObject { ["exception"] = "dml_missing_record_exception", ["errorcode"] = "invalidrecord", ["message"] = "Not found" },
        };
        moodle.Answers[MoodleFunctions.FeedbacksByCourses] = _ => LabFeedbackDatabase.Response(MoodleFunctions.FeedbacksByCourses, "c1 (student-api2)");
        moodle.Answers[MoodleFunctions.FeedbackAccess] = _ => LabFeedbackDatabase.Response(MoodleFunctions.FeedbackAccess,
            Submitted ? "full, submitted" : "full, never answered");
        moodle.Answers[MoodleFunctions.FeedbackLastCompleted] = _ => LabFeedbackDatabase.Response(MoodleFunctions.FeedbackLastCompleted, "full");
        moodle.Answers[MoodleFunctions.FeedbackUnfinished] = _ => new JsonObject
        {
            ["responses"] = new JsonArray([.. Saved.Select(s => (JsonNode)new JsonObject { ["id"] = s.Key + 100, ["item"] = s.Key, ["value"] = s.Value })]),
            ["warnings"] = new JsonArray(),
        };
        moodle.Answers[Pages] = fields => ItemsOf(int.Parse(fields["page"], CultureInfo.InvariantCulture));
        moodle.Answers[MoodleFunctions.FeedbackProcessPage] = Process;

        moodle.Answers[MoodleFunctions.DatabasesByCourses] = _ => LabFeedbackDatabase.Response(MoodleFunctions.DatabasesByCourses, "c3 (student-api2)");
        moodle.Answers[MoodleFunctions.DatabaseAccess] = _ =>
        {
            var access = LabFeedbackDatabase.Response(MoodleFunctions.DatabaseAccess, EntryAdded ? "gallery, after adding" : "gallery");
            EditAccess?.Invoke(access);
            return access;
        };
        moodle.Answers[MoodleFunctions.DatabaseFields] = _ =>
        {
            var fields = LabFeedbackDatabase.Response(MoodleFunctions.DatabaseFields, "gallery");
            EditFields?.Invoke(fields);
            return fields;
        };
        moodle.Answers[MoodleFunctions.DatabaseEntries] = _ => LabFeedbackDatabase.Response(MoodleFunctions.DatabaseEntries, "gallery, first page");
        moodle.Answers[MoodleFunctions.DatabaseAddEntry] = fields =>
        {
            if (!fields.Any(f => f.Key.EndsWith("[fieldid]", StringComparison.Ordinal) && f.Value == "1"))
            {
                return LabFeedbackDatabase.Response(MoodleFunctions.DatabaseAddEntry, "gallery, the required title missing");
            }

            EntryAdded = true;
            return LabFeedbackDatabase.Response(MoodleFunctions.DatabaseAddEntry, "gallery");
        };
        moodle.Answers[MoodleFunctions.DatabaseEntry] = _ =>
        {
            var entry = LabFeedbackDatabase.Response(MoodleFunctions.DatabaseEntry, "gallery, the new entry");
            entry["entry"]!["userid"] = MoodleUserId;
            return entry;
        };
    }

    private static JsonObject Module(long cmid, long course, long instance, string modName) => new()
    {
        ["cm"] = new JsonObject { ["id"] = cmid, ["course"] = course, ["instance"] = instance, ["modname"] = modName, ["name"] = "An activity" },
        ["warnings"] = new JsonArray(),
    };

    /// <summary>A page as Moodle gives it: nothing once submitted, the dependent item only while "Partly" is saved for item 13,
    /// and an empty page past the end.</summary>
    private JsonNode ItemsOf(int page)
    {
        if (Submitted)
        {
            return LabFeedbackDatabase.Response(Pages, "full, page 0 after submitting");
        }

        var body = page switch
        {
            0 => LabFeedbackDatabase.Response(Pages, "full, page 0"),
            1 => LabFeedbackDatabase.Response(Pages, "full, page 1"),
            _ => new JsonObject { ["items"] = new JsonArray(), ["hasprevpage"] = true, ["hasnextpage"] = false, ["warnings"] = new JsonArray() },
        };
        var items = body["items"]!.AsArray();
        if (Saved.GetValueOrDefault(13) != "3")
        {
            items.Remove(items.FirstOrDefault(i => (long)i!["id"]! == 17));
        }

        EditItems?.Invoke(body);
        return body;
    }

    /// <summary>Saves a page as the lab did: required items and limits checked (a refusal is no page to go to), checkboxes
    /// joined "1|3", the course filled in for the info item; from the last page it submits.</summary>
    private JsonNode Process(IReadOnlyDictionary<string, string> fields)
    {
        var page = int.Parse(fields["page"], CultureInfo.InvariantCulture);
        var back = fields["goprevious"] == "1";
        var sent = new Dictionary<long, List<string>>();
        for (var i = 0; fields.TryGetValue($"responses[{i}][name]", out var name); i++)
        {
            var item = long.Parse(name.Split('_')[1].Split('[')[0], CultureInfo.InvariantCulture);
            sent.TryAdd(item, []);
            sent[item].Add(fields[$"responses[{i}][value]"]);
        }

        long[] required = page == 0 ? [13] : [18, 19];
        if (RefuseNextSave || (!back && (required.Any(r => !sent.ContainsKey(r))
            || (sent.TryGetValue(19, out var hours) && double.Parse(hours[0], CultureInfo.InvariantCulture) is < 0 or > 40))))
        {
            RefuseNextSave = false;
            return new JsonObject { ["jumpto"] = null, ["completed"] = false, ["completionpagecontents"] = "", ["siteaftersubmit"] = "", ["warnings"] = new JsonArray() };
        }

        foreach (var (item, values) in sent)
        {
            Saved[item] = string.Join('|', values);
        }

        if (page == 0)
        {
            Saved[12] = "S1-L-AC-CTIEN4-DSA";
        }

        if (!back && page == 1)
        {
            Submitted = true;
            Saved.Clear();
            return LabFeedbackDatabase.Response(MoodleFunctions.FeedbackProcessPage, "full, page 1 (submits)");
        }

        return new JsonObject
        {
            ["jumpto"] = back ? page - 1 : page + 1,
            ["completed"] = false,
            ["completionpagecontents"] = "",
            ["siteaftersubmit"] = "",
            ["warnings"] = new JsonArray()
        };
    }
}

/// <summary>Feedback activities and databases through the API, against the lab's recorded answers.</summary>
public sealed class CampusVirtualFeedbackDatabaseTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Feedback = "/me/campus-virtual/feedbacks/207";
    private const string Database = "/me/campus-virtual/databases/133";

    private static (CampusVirtualApp App, FeedbackDatabaseLab Lab) Lab(PostgresAppFactory factory)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        return (app, new FeedbackDatabaseLab(app.Moodle));
    }

    private static Task<HttpResponseMessage> Post(CampusVirtualApp app, CampusVirtualApp.Student student, string path, object body) =>
        app.Accounts.Send(HttpMethod.Post, path, body, student.AccessToken);

    private static async Task<(HttpStatusCode, string?)> Problem(HttpResponseMessage response)
    {
        var (status, type, _) = await CampusVirtualApp.ProblemOf(response);
        return (status, type);
    }

    private static int Saves(CampusVirtualApp app) => app.Moodle.CallsOf(MoodleFunctions.FeedbackProcessPage).Count();

    [PostgresFact]
    public async Task A_feedback_is_answered_page_by_page_and_submitted_with_its_confirmation()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        var feedback = await app.Read<CampusVirtualFeedback>(await app.Get(student, Feedback));
        Assert.Equal(("Lab survey (every item, ranges, a dependency)", true, false, false, false),
            (feedback.Name, feedback.CanAnswer, feedback.Submitted, feedback.InProgress, feedback.Anonymous));
        Assert.EndsWith("/mod/feedback/view.php?id=207", feedback.CvUrl, StringComparison.Ordinal);

        var first = await app.Read<CampusVirtualFeedbackPage>(await app.Get(student, $"{Feedback}/pages/1"));
        Assert.Equal((false, true, 5), (first.HasPrevious, first.HasNext, first.Items.Count));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Feedback}/pages/3")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Feedback}/pages/0")).StatusCode);

        // Moving on needs the required item, checked here: nothing goes out.
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Post(app, student, $"{Feedback}/pages/1",
            new { answers = new[] { new { itemId = 14, values = new[] { "1" } } }, move = "next" }));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal(13, body.GetProperty("inputProblems")[0].GetProperty("questionId").GetInt64());
        Assert.Equal(0, Saves(app));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Feedback}/pages/1",
            new { answers = Array.Empty<object>(), move = "previous" }))); // the first page

        var second = await app.Read<CampusVirtualFeedbackPage>(await Post(app, student, $"{Feedback}/pages/1", new
        {
            answers = new object[] { new { itemId = 13, value = "3" }, new { itemId = 14, values = new[] { "3", "1" } }, new { itemId = 15, value = "2" } },
            move = "next",
        }));
        var sent = app.Moodle.CallsOf(MoodleFunctions.FeedbackProcessPage).Single().Fields;
        Assert.Equal(("2", "0", "0", "multichoice_14[1]", "multichoice_14[3]"),
            (sent["feedbackid"], sent["page"], sent["goprevious"], sent["responses[1][name]"], sent["responses[2][name]"]));
        Assert.Equal((2, true, false), (second.Page, second.HasPrevious, second.HasNext));
        Assert.Equal(17, second.Items[0].Id); // "Partly" saved: the item that depends on it shows
        Assert.True((await app.Read<CampusVirtualFeedback>(await app.Get(student, Feedback))).InProgress);
        Assert.Equal(["3"], (await app.Read<CampusVirtualFeedbackPage>(await app.Get(student, $"{Feedback}/pages/1"))).Items
            .Where(i => i.Id == 13).Select(i => i.Answer!.Value)); // saved, shown again

        // The last page is submitted, not moved on from, and only with the second confirmation.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Feedback}/pages/2",
            new { answers = Array.Empty<object>(), move = "next" })));
        var answers = new object[] { new { itemId = 17, values = new[] { "2" } }, new { itemId = 18, value = "2" }, new { itemId = 19, value = "12,5" } };
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await Problem(await Post(app, student, $"{Feedback}/submit",
            new { page = 2, answers })));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Feedback}/submit",
            new { page = 1, answers = Array.Empty<object>(), confirm = true }))); // not the last page
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await Problem(await Post(app, student, $"{Feedback}/submit",
            new { page = 2, answers = new object[] { new { itemId = 18, value = "2" }, new { itemId = 19, value = "99" } }, confirm = true }))); // 0-40
        Assert.Equal(1, Saves(app));

        var submitted = await app.Read<CampusVirtualFeedbackSubmitted>(await Post(app, student, $"{Feedback}/submit", new { page = 2, answers, confirm = true }));
        Assert.Contains("Thanks for the survey!", submitted.MessageHtml, StringComparison.Ordinal);
        Assert.Equal((true, false, CampusVirtualNotEditable.Submitted), (submitted.Feedback.Submitted, submitted.Feedback.CanAnswer, submitted.Feedback.Reason));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796744127), submitted.Feedback.SubmittedAt);
        Assert.Equal("12.5", app.Moodle.CallsOf(MoodleFunctions.FeedbackProcessPage).Last().Fields["responses[2][value]"]);

        // Submitted: no page to read, nothing to send.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await app.Get(student, $"{Feedback}/pages/1")));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Feedback}/submit",
            new { page = 2, answers, confirm = true })));
        Assert.Equal(2, Saves(app));
        Assert.All(app.Moodle.Calls.Where(c => c.Function.StartsWith("mod_feedback", StringComparison.Ordinal)), c => Assert.False(c.Fields.ContainsKey("courseid")));
    }

    [PostgresFact]
    public async Task A_page_moodle_refuses_is_422_going_back_needs_nothing_required_and_an_unknown_item_is_answered_on_campus_virtual()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.Saved[13] = "3";
        var back = await app.Read<CampusVirtualFeedbackPage>(await Post(app, student, $"{Feedback}/pages/2",
            new { answers = new[] { new { itemId = 17, values = new[] { "2" } } }, move = "previous" }));
        Assert.Equal(1, back.Page);
        Assert.Equal(("1", "2"), (app.Moodle.CallsOf(MoodleFunctions.FeedbackProcessPage).Single().Fields["goprevious"], lab.Saved[17]));

        lab.RefuseNextSave = true;
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused"), await Problem(await Post(app, student, $"{Feedback}/pages/1",
            new { answers = new[] { new { itemId = 13, value = "1" } }, move = "next" })));

        // Without "Partly" saved, page 2's items still show (the rated, number and text ones): Moodle moves on.
        lab.Saved.Clear();
        Assert.True((await app.Read<CampusVirtualFeedbackPage>(await app.Get(student, $"{Feedback}/pages/1"))).HasNext);

        lab.EditItems = page =>
        {
            foreach (var item in page["items"]!.AsArray().Where(i => (long)i!["id"]! == 13))
            {
                item!["typ"] = "captcha";
            }
        };
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-feedback-unsupported"), await Problem(await app.Get(student, $"{Feedback}/pages/1")));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/feedbacks/777")).StatusCode); // a quiz
    }

    [PostgresFact]
    public async Task A_page_whose_later_pages_are_all_hidden_is_the_last_one_and_submits()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        // Page 2 keeps only the item that depends on "Partly": without it saved, page 1 is the last page with items.
        lab.EditItems = page =>
        {
            var items = page["items"]!.AsArray();
            foreach (var item in items.Where(i => (long)i!["id"]! is 18 or 19 or 20 or 21).ToList())
            {
                items.Remove(item);
            }
        };
        var first = await app.Read<CampusVirtualFeedbackPage>(await app.Get(student, $"{Feedback}/pages/1"));
        Assert.False(first.HasNext);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Feedback}/pages/1",
            new { answers = new[] { new { itemId = 13, value = "1" } }, move = "next" }))); // it would submit: only with confirm
        Assert.Equal(0, Saves(app));
    }

    [PostgresFact]
    public async Task A_database_gives_its_fields_and_entries_and_takes_the_students_entry_after_checking_it()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        lab.MoodleUserId = student.MoodleUserId;
        var database = await app.Read<CampusVirtualDatabase>(await app.Get(student, Database));
        Assert.Equal(("Project gallery (database)", true, (CampusVirtualNotEditable?)null, 11, false, 0), (database.Name, database.CanAdd, database.Reason,
            database.Fields.Count, database.NeedsApproval, database.MyEntries));
        Assert.Null(database.MaxEntries);

        var entries = await app.Read<CampusVirtualDatabaseEntries>(await app.Get(student, $"{Database}/entries"));
        Assert.Equal((1, 6, 6), (entries.Page, entries.Total, entries.Entries.Count));
        var report = entries.Entries[1].Values.Single(v => v.FieldId == 10).Files!.Single();
        Assert.Equal("Lab 1 - Statement.pdf", report.Name);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"{Database}/entries?page=0")).StatusCode);
        var asked = app.Moodle.CallsOf(MoodleFunctions.DatabaseEntries).First().Fields;
        Assert.Equal(("1", "1", "0", "20"), (asked["databaseid"], asked["returncontents"], asked["page"], asked["perpage"]));

        object[] values =
        [
            new { fieldId = 1, value = "Agent entry ăîșț" }, new { fieldId = 2, value = "Line one\nLine two 😀" }, new { fieldId = 4, value = "2026-11-20" },
            new { fieldId = 7, values = new[] { "opt2", "opt4" } },
        ];
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await Problem(await Post(app, student, $"{Database}/entries", new { values })));
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Post(app, student, $"{Database}/entries",
            new { values = new object[] { new { fieldId = 3, value = "4" }, new { fieldId = 10, value = "report.pdf" } }, confirm = true }));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal([10L, 1L], body.GetProperty("inputProblems").EnumerateArray().Select(p => p.GetProperty("fieldId").GetInt64()));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.DatabaseAddEntry));

        var entry = await app.Read<CampusVirtualDatabaseEntry>(await Post(app, student, $"{Database}/entries", new { values, confirm = true }));
        Assert.Equal((12L, true), (entry.Id, entry.Mine));
        Assert.Equal(new DateOnly(2026, 11, 20), entry.Values.Single(v => v.FieldId == 4).Date);
        var sent = app.Moodle.CallsOf(MoodleFunctions.DatabaseAddEntry).Single().Fields;
        Assert.False(sent.ContainsKey("groupid"));
        Assert.Equal(("1", "2", "", "content1", "itemid"), (sent["data[0][fieldid]"], sent["data[1][fieldid]"], sent["data[1][subfield]"],
            sent["data[2][subfield]"], sent["data[3][subfield]"]));
        Assert.Equal("[\"opt2\",\"opt4\"]", sent["data[7][value]"]);
        Assert.Equal(1, (await app.Read<CampusVirtualDatabase>(await app.Get(student, Database))).MyEntries);
    }

    [PostgresFact]
    public async Task An_entry_is_refused_when_moodle_says_so_or_a_fresh_read_doesnt_allow_it()
    {
        var (app, lab) = Lab(factory);
        using var _ = app;
        var student = await app.ConnectedStudent();
        app.Moodle.Answers[MoodleFunctions.DatabaseAddEntry] = _ => LabFeedbackDatabase.Response(MoodleFunctions.DatabaseAddEntry,
            "gallery, the required title missing");
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Post(app, student, $"{Database}/entries",
            new { values = new[] { new { fieldId = 1, value = "A title" } }, confirm = true }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused"), (status, type));
        Assert.StartsWith("Title: ", body.GetProperty("reasons")[0].GetString(), StringComparison.Ordinal);

        lab.EditFields = fields => fields["fields"]![9]!["required"] = true; // a required file
        var database = await app.Read<CampusVirtualDatabase>(await app.Get(student, Database));
        Assert.Equal((false, CampusVirtualNotEditable.NeedsCampusVirtual), (database.CanAdd, database.Reason));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await Problem(await Post(app, student, $"{Database}/entries",
            new { values = new[] { new { fieldId = 1, value = "A title" } }, confirm = true })));

        lab.EditFields = null;
        lab.EditAccess = access => access["canaddentry"] = false;
        Assert.Equal(CampusVirtualNotEditable.NotAllowed, (await app.Read<CampusVirtualDatabase>(await app.Get(student, Database))).Reason);
        lab.EditAccess = access => access["inreadonlyperiod"] = true;
        Assert.Equal(CampusVirtualNotEditable.Closed, (await app.Read<CampusVirtualDatabase>(await app.Get(student, Database))).Reason);
        Assert.Single(app.Moodle.CallsOf(MoodleFunctions.DatabaseAddEntry)); // only the one Moodle refused
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/databases/777")).StatusCode);
    }
}
