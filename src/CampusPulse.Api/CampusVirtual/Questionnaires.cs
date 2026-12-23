using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>How a questionnaire question is answered: <see cref="Label"/> (text only, no answer), yes or no, one option
/// (radio buttons), several (checkboxes), one from a list, a rating per row (<see cref="CampusVirtualQuestionnaireQuestion.Rows"/>
/// against <see cref="CampusVirtualQuestionnaireQuestion.Columns"/>), a line of text, an essay, a number, a date, a slider.</summary>
public enum CampusVirtualQuestionnaireKind
{
    Label,
    YesNo,
    OneChoice,
    SeveralChoices,
    Dropdown,
    Rate,
    Text,
    Essay,
    Number,
    Date,
    Slider,
}

/// <summary>An option. <see cref="Value"/>: what an answer sends. <see cref="Other"/>: the "other" option, which takes a text
/// (<see cref="CampusVirtualQuestionnaireAnswer.Other"/>).</summary>
public sealed record CampusVirtualQuestionnaireOption(string Value, string Html, bool Other);

/// <summary>A row of a rating question: what is rated (<see cref="Html"/>; empty on an Osgood scale, whose ends are
/// <see cref="LeftLabel"/> and <see cref="RightLabel"/>). <see cref="Id"/> is the key of the answer's
/// <see cref="CampusVirtualQuestionnaireAnswer.Rows"/>.</summary>
public sealed record CampusVirtualQuestionnaireRow(string Id, string Html, string? LeftLabel, string? RightLabel);

/// <summary>A column of a rating question: <see cref="Value"/> is what a row's answer sends, <see cref="Label"/> what it
/// says (a number, or the teacher's named degree such as "Mult"). <see cref="NotApplicable"/>: the "N/A" column.</summary>
public sealed record CampusVirtualQuestionnaireColumn(string Value, string Label, bool NotApplicable);

/// <summary>A slider's range, step, where it starts and its labels.</summary>
public sealed record CampusVirtualQuestionnaireSlider(double Min, double Max, double Step, string? LeftLabel, string? RightLabel, string? CenterLabel);

/// <summary>
/// An answer to one question (<see cref="QuestionId"/>), by the question's kind: <see cref="Value"/> for yes/no ("1"/"0"),
/// one option, a list, a text, an essay (plain text, one paragraph per line), a number ("6.5"; a decimal comma is taken), a
/// date ("2026-11-20") and a slider; <see cref="Values"/> for several options; <see cref="Rows"/> (row id to column value)
/// for a rating; <see cref="Other"/> the text of the "other" option when it is chosen.
/// </summary>
public sealed record CampusVirtualQuestionnaireAnswer(
    long QuestionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Values = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Rows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Other = null);

/// <summary>
/// A question as the student sees it: <see cref="Id"/> (null for a label), its number when the teacher numbers them,
/// <see cref="Html"/> (sanitised, its images through the file proxy), whether an answer is <see cref="Required"/>, what it
/// offers by its <see cref="Kind"/>, and the <see cref="Answer"/> saved so far (null: none). <see cref="AnswerHasFormatting"/>:
/// an essay begun on Campus Virtual with more than paragraphs and line breaks (bold, a list): sent back as it was read it keeps
/// them, changed it is saved without them.
/// </summary>
public sealed record CampusVirtualQuestionnaireQuestion(long? Id, string? Number, CampusVirtualQuestionnaireKind Kind, string Html, bool Required,
    IReadOnlyList<CampusVirtualQuestionnaireOption> Options, IReadOnlyList<CampusVirtualQuestionnaireRow> Rows,
    IReadOnlyList<CampusVirtualQuestionnaireColumn> Columns, CampusVirtualQuestionnaireSlider? Slider, CampusVirtualQuestionnaireAnswer? Answer,
    bool AnswerHasFormatting = false);

/// <summary>A question of a parsed page with what the API needs to answer it: the Moodle question type id, its fields, and an
/// essay's saved answer as Moodle stores it (<see cref="StoredHtml"/>).</summary>
public sealed record QuestionnaireQuestionForm(CampusVirtualQuestionnaireQuestion Question, int TypeId, IReadOnlySet<string> Fields,
    string? StoredHtml = null);

/// <summary>What a submit button carries (from the page's own template): the questionnaire and survey ids.</summary>
public sealed record QuestionnaireSubmitIds(long QuestionnaireId, long SurveyId);

/// <summary>
/// A page of a questionnaire as <c>mobile_view_activity</c> renders it: its number, whether there are pages before and
/// after, the response in progress (<see cref="ResponseId"/>, 0: none yet), Moodle's notice on it (a refused save's reason,
/// or why it can't be answered), its questions, and the submit button's ids on the last page.
/// </summary>
public sealed record QuestionnairePageForm(int Page, bool HasPrevious, bool HasNext, long ResponseId, string? Notice, string IntroHtml,
    IReadOnlyList<QuestionnaireQuestionForm> Questions, QuestionnaireSubmitIds? Submit, bool Completed);

/// <summary>A response the student submitted, as the start page lists it: its id, and when (Moodle's own text and, when it
/// can be read, the instant).</summary>
public sealed record QuestionnaireSubmissionForm(long Id, string SubmittedText);

/// <summary>A questionnaire's start page: Moodle's notice (closed, not open yet, answered already, not for this student),
/// whether a response is in progress (<see cref="Resume"/>) or a new one may start (<see cref="Respond"/>), the submitted
/// responses (the one in progress is listed too: Moodle's own list doesn't tell them apart).</summary>
public sealed record QuestionnaireIndexForm(string? Notice, bool Respond, bool Resume, string IntroHtml, IReadOnlyList<QuestionnaireSubmissionForm> Submissions);

/// <summary>A template the parser doesn't understand (another plugin version, a question type it doesn't know): the
/// questionnaire is answered on Campus Virtual.</summary>
public sealed class QuestionnaireFormatException(string what) : Exception($"Unexpected questionnaire page: {what}.");

/// <summary>
/// Questionnaires (mod_questionnaire) as the official app gets them (CampusPulse-ro/api#103): <c>tool_mobile_get_content</c>
/// returns the plugin's app template (Ionic markup, filled in by the server) and the answers as <c>otherdata</c>. This
/// reads those templates, as the plugin writes them in its <c>templates/local/mobile/latest/</c> (the same in UPT's 5.0.3
/// and in 5.3), into typed pages. The anchors are the plugin's own: every answer field is bound as
/// <c>CONTENT_OTHERDATA.response_&lt;type&gt;_&lt;question&gt;[_&lt;choice&gt;]</c>, so a field says its question and type; a
/// question starts at an <c>ion-item.ion-text-wrap</c> holding its text. Anything else (an unknown type, fields of two
/// questions together) throws <see cref="QuestionnaireFormatException"/> rather than guessing.
/// <para>Measured on the lab: every option is rendered <c>checked="true"</c> and every list item <c>selected="true"</c> (a
/// template slip): the answers are read from <c>otherdata</c> only. A submitted response's review shows text answers as
/// <c>{{ CONTENT_OTHERDATA.… }}</c>, not as fields. The start page lists the response in progress among the submitted ones.</para>
/// </summary>
public static partial class Questionnaires
{
    // Moodle's question type ids (mod_questionnaire's QUES* constants).
    public const int YesNo = 1, Text = 2, Essay = 3, Radio = 4, Check = 5, Drop = 6, Rate = 8, Date = 9, Numeric = 10, Slider = 11, SectionText = 100;

    /// <summary>The template and <c>otherdata</c> of a <c>tool_mobile_get_content</c> answer.</summary>
    public static (string Html, IReadOnlyDictionary<string, JsonElement> Data) Content(JsonElement body)
    {
        var html = MoodleJson.Array(body, "templates").Select(t => MoodleJson.String(t, "html")).FirstOrDefault(h => h is not null)
            ?? throw new QuestionnaireFormatException("no template");
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in MoodleJson.Array(body, "otherdata"))
        {
            if (MoodleJson.String(item, "name") is { } name && item.TryGetProperty("value", out var value))
            {
                data[name] = value.Clone();
            }
        }

        return (html, data);
    }

    /// <summary>Whether the template is a questionnaire's start page (Moodle answers a closed one's page with it too).</summary>
    public static bool IsIndex(string html) => Parse(html).QuerySelector("core-course-module-info") is not null;

    public static QuestionnaireIndexForm ParseIndex(string html)
    {
        var doc = Parse(html);
        var actions = doc.QuerySelectorAll("[\\[args\\]]").Select(e => Args(e.GetAttribute("[args]") ?? "")).ToList();
        var submissions = new List<QuestionnaireSubmissionForm>();
        foreach (var item in doc.QuerySelectorAll("ion-item[button]"))
        {
            var args = Args(item.GetAttribute("[args]") ?? "");
            if (args.GetValueOrDefault("action") == "review" && long.TryParse(args.GetValueOrDefault("submissionid"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var id))
            {
                submissions.Add(new QuestionnaireSubmissionForm(id, Translated().Replace(item.TextContent, "").Trim()));
            }
        }

        var intro = doc.QuerySelector("core-course-module-info")?.GetAttribute("description") ?? "";
        return new QuestionnaireIndexForm(Notice(doc), actions.Any(a => a.GetValueOrDefault("action") == "respond"),
            actions.Any(a => a.GetValueOrDefault("action") == "resume"), intro, submissions);
    }

    /// <summary>The response a page goes on with, from its buttons (0: none begun).</summary>
    public static long ResponseId(string html) => Parse(html).QuerySelectorAll("[\\[args\\]]").Select(e => Args(e.GetAttribute("[args]") ?? ""))
        .Where(a => a.GetValueOrDefault("action") is "nextpage" or "previouspage" or "submit")
        .Select(a => long.TryParse(a.GetValueOrDefault("rid"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).FirstOrDefault();

    /// <summary>Whether a start page's notice says that the student has answered already (Moodle gives the reason as text only: the
    /// plugin's own words, in English and Romanian). It is a proof: Moodle says so only when a sent response keeps them from another.</summary>
    public static bool SaysAnswered(string? notice) => notice is not null && Answered().IsMatch(notice);

    [GeneratedRegex(@"\balready filled\b|\bcompletat deja\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Answered();

    /// <summary>A page of questions (<c>view_activity_page</c>): a page to answer, the answer to a save, or a submitted
    /// response's review (<see cref="QuestionnairePageForm.Completed"/>).</summary>
    public static QuestionnairePageForm ParsePage(string html, IReadOnlyDictionary<string, JsonElement> data)
    {
        var doc = Parse(html);
        var list = doc.QuerySelectorAll("ion-card > ion-list").FirstOrDefault(l => l.Children.Any(IsHeader))
            ?? doc.QuerySelectorAll("ion-card > ion-list").FirstOrDefault()
            ?? throw new QuestionnaireFormatException("no question list");

        var nav = list.QuerySelectorAll("[\\[args\\]]").Select(e => Args(e.GetAttribute("[args]") ?? "")).ToList();
        var next = nav.FirstOrDefault(a => a.GetValueOrDefault("action") == "nextpage");
        var previous = nav.FirstOrDefault(a => a.GetValueOrDefault("action") == "previouspage");
        var submit = nav.FirstOrDefault(a => a.GetValueOrDefault("action") == "submit");
        var any = next ?? previous ?? submit;
        long Number(IReadOnlyDictionary<string, string>? args, string name) =>
            args is not null && long.TryParse(args.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

        var questions = new List<QuestionnaireQuestionForm>();
        var children = list.Children.ToList();
        for (var i = 0; i < children.Count; i++)
        {
            if (!IsHeader(children[i]))
            {
                continue;
            }

            var body = new List<IElement>();
            for (var j = i + 1; j < children.Count && !IsHeader(children[j]) && !IsNavigation(children[j]); j++)
            {
                body.Add(children[j]);
            }

            questions.Add(Question(children[i], body, data));
        }

        var completed = any is null && doc.QuerySelector("[disabled]") is not null;
        var intro = doc.QuerySelector("ion-card > ion-item core-format-text[collapsible-item]")?.GetAttribute("text") ?? "";
        return new QuestionnairePageForm((int)Math.Clamp(Number(any, "pagenum"), 0, 9999), previous is not null, next is not null,
            Number(any, "rid"), Notice(doc), intro, questions,
            submit is null ? null : new QuestionnaireSubmitIds(Number(submit, "questionnaireid"), Number(submit, "surveyid")), completed);
    }

    private static IDocument Parse(string html) => new HtmlParser().ParseDocument(html);

    /// <summary>Moodle's notice card: an <c>ion-card-content</c> that holds text and no button (the start page's buttons and
    /// list of responses are in cards of their own).</summary>
    private static string? Notice(IDocument doc) =>
        doc.QuerySelectorAll("ion-card-content")
            .Where(c => c.QuerySelector("ion-button, ion-item, [\\[args\\]]") is null)
            .Select(c => Spaces().Replace(MoodleText.Formatted(c.InnerHtml), " ").Trim()).FirstOrDefault(t => t.Length > 0);

    /// <summary>A question's header: <c>ion-item</c> of exactly class <c>ion-text-wrap</c> with its text in
    /// <c>ion-label &gt; core-format-text</c> (a slider's centre label is <c>ion-text-wrap text-center</c>; a choice's item is
    /// inside its group, not in the list itself).</summary>
    private static bool IsHeader(IElement element) =>
        element.LocalName == "ion-item" && element.ClassList.Length == 1 && element.ClassList.Contains("ion-text-wrap")
        && element.Children.Any(c => c.LocalName == "ion-label" && c.Children.Any(t => t.LocalName == "core-format-text" && t.HasAttribute("text")));

    private static bool IsNavigation(IElement element) =>
        element.LocalName == "ion-button" || (element.LocalName == "ion-grid" && element.QuerySelector("[\\[args\\]]") is not null);

    private static QuestionnaireQuestionForm Question(IElement header, IReadOnlyList<IElement> body, IReadOnlyDictionary<string, JsonElement> data)
    {
        var number = header.Children.FirstOrDefault(c => c.LocalName == "ion-badge" && c.GetAttribute("slot") == "start")?.TextContent.Trim();
        number = string.IsNullOrEmpty(number) ? null : number;
        var required = header.Children.Any(c => c.LocalName == "ion-badge" && c.GetAttribute("slot") == "end");
        var text = header.Children.First(c => c.LocalName == "ion-label").Children.First(c => c.LocalName == "core-format-text").GetAttribute("text")!;
        // Moodle puts the number before the text ("3. <div …>") when it numbers questions.
        if (number is not null && text.StartsWith(number + ". ", StringComparison.Ordinal))
        {
            text = text[(number.Length + 2)..];
        }

        // Every field of the body, bound or (in a review) shown: response_<type>_<question>[_<choice>].
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in body.SelectMany(b => b.DescendantsAndSelf<IElement>()))
        {
            foreach (var attribute in element.Attributes)
            {
                foreach (Match m in Field().Matches(attribute.Value))
                {
                    fields.Add(m.Groups[1].Value);
                }
            }

            foreach (Match m in Field().Matches(element.ChildNodes.OfType<IText>().Aggregate("", (s, t) => s + t.Text)))
            {
                fields.Add(m.Groups[1].Value);
            }
        }

        if (fields.Count == 0)
        {
            return new QuestionnaireQuestionForm(new CampusVirtualQuestionnaireQuestion(null, number, CampusVirtualQuestionnaireKind.Label, text, false,
                [], [], [], null, null), SectionText, fields);
        }

        var keys = fields.Select(f => FieldKey().Match(f)).ToList();
        if (keys.Any(k => !k.Success) || keys.Select(k => (k.Groups[1].Value, k.Groups[2].Value)).Distinct().Count() != 1)
        {
            throw new QuestionnaireFormatException("a question's fields belong to more than one question");
        }

        var typeId = int.Parse(keys[0].Groups[1].Value, CultureInfo.InvariantCulture);
        var id = long.Parse(keys[0].Groups[2].Value, CultureInfo.InvariantCulture);
        var stem = $"response_{typeId}_{id}";
        var all = body.SelectMany(b => b.DescendantsAndSelf<IElement>()).ToList();

        List<CampusVirtualQuestionnaireOption> options = [];
        List<CampusVirtualQuestionnaireRow> rows = [];
        List<CampusVirtualQuestionnaireColumn> columns = [];
        CampusVirtualQuestionnaireSlider? slider = null;
        CampusVirtualQuestionnaireKind kind;
        switch (typeId)
        {
            case YesNo:
            case Radio:
                kind = typeId == YesNo ? CampusVirtualQuestionnaireKind.YesNo : CampusVirtualQuestionnaireKind.OneChoice;
                options = [.. all.Where(e => e.LocalName == "ion-radio").Select(r => new CampusVirtualQuestionnaireOption(
                    RadioValue(r), LabelOf(r), fields.Contains($"{stem}_o{RadioValue(r)}")))];
                break;
            case Drop:
                kind = CampusVirtualQuestionnaireKind.Dropdown;
                options = [.. all.Where(e => e.LocalName == "ion-select-option")
                    .Select(o => new CampusVirtualQuestionnaireOption(o.GetAttribute("value") ?? "", o.InnerHtml.Trim(), false))];
                break;
            case Check:
                kind = CampusVirtualQuestionnaireKind.SeveralChoices;
                options = [.. all.Where(e => e.LocalName == "ion-checkbox").Select(c => new CampusVirtualQuestionnaireOption(
                    c.GetAttribute("value") ?? "", LabelOf(c), fields.Contains($"{stem}_o{c.GetAttribute("value")}")))];
                break;
            case Rate:
                kind = CampusVirtualQuestionnaireKind.Rate;
                (rows, columns) = RateGrid(all, stem);
                break;
            case Text:
                kind = CampusVirtualQuestionnaireKind.Text;
                break;
            case Essay:
                kind = CampusVirtualQuestionnaireKind.Essay;
                break;
            case Numeric:
                kind = CampusVirtualQuestionnaireKind.Number;
                break;
            case Date:
                kind = CampusVirtualQuestionnaireKind.Date;
                break;
            case Slider:
                kind = CampusVirtualQuestionnaireKind.Slider;
                slider = SliderOf(all, body);
                break;
            case SectionText:
                return new QuestionnaireQuestionForm(new CampusVirtualQuestionnaireQuestion(null, number, CampusVirtualQuestionnaireKind.Label, text,
                    false, [], [], [], null, null), SectionText, new HashSet<string>(StringComparer.Ordinal));
            default:
                throw new QuestionnaireFormatException($"question type {typeId}");
        }

        if (options.Any(o => o.Value.Length == 0) || (kind is CampusVirtualQuestionnaireKind.YesNo or CampusVirtualQuestionnaireKind.OneChoice
                or CampusVirtualQuestionnaireKind.SeveralChoices or CampusVirtualQuestionnaireKind.Dropdown && options.Count == 0))
        {
            throw new QuestionnaireFormatException("a choice question without its options");
        }

        if (kind == CampusVirtualQuestionnaireKind.Rate && (rows.Count == 0 || columns.Count == 0))
        {
            throw new QuestionnaireFormatException("a rating question without its rows or columns");
        }

        var question = new CampusVirtualQuestionnaireQuestion(id, number, kind, text, required, options, rows, columns, slider, null);
        var stored = kind == CampusVirtualQuestionnaireKind.Essay && data.TryGetValue(stem, out var essay) && essay.ValueKind == JsonValueKind.String
            ? essay.GetString()
            : null;
        return new QuestionnaireQuestionForm(question with
        {
            Answer = AnswerOf(question, typeId, data),
            AnswerHasFormatting = stored is not null && MoodleText.HasFormatting(stored),
        }, typeId, fields, stored);
    }

    /// <summary>A radio button's value: <c>value="13"</c>, or <c>[value]="0"</c> (yes/no binds a number).</summary>
    private static string RadioValue(IElement radio) => (radio.GetAttribute("value") ?? radio.GetAttribute("[value]") ?? "").Trim();

    /// <summary>An option's text: its <c>core-format-text</c> (inside the control in the plugin's current templates, beside it
    /// in an <c>ion-label</c> in older ones).</summary>
    private static string LabelOf(IElement control) =>
        (control.QuerySelector("core-format-text") ?? control.ParentElement?.QuerySelector("ion-label core-format-text"))?.GetAttribute("text")
        ?? control.TextContent.Trim();

    /// <summary>A rating question's grid: the header row's labels are the columns, each <c>ion-radio-group</c> a row (its
    /// label in the row before it; an Osgood scale's ends in its first and last cells), its radio values the columns'.</summary>
    private static (List<CampusVirtualQuestionnaireRow>, List<CampusVirtualQuestionnaireColumn>) RateGrid(IReadOnlyList<IElement> all, string stem)
    {
        var grid = all.FirstOrDefault(e => e.LocalName == "ion-grid") ?? throw new QuestionnaireFormatException("a rating without its grid");
        var header = grid.Children.FirstOrDefault(c => c.LocalName == "ion-row");
        var labels = header?.Children.Where(c => c.LocalName == "ion-col").Select(c => c.QuerySelector("ion-label")?.TextContent.Trim())
            .OfType<string>().ToList() ?? [];

        var rows = new List<CampusVirtualQuestionnaireRow>();
        List<string>? values = null;
        string? previousLabel = null;
        foreach (var child in grid.Children)
        {
            if (child.LocalName == "ion-row" && child != header)
            {
                previousLabel = child.QuerySelector("core-format-text")?.GetAttribute("text");
                continue;
            }

            if (child.LocalName != "ion-radio-group")
            {
                continue;
            }

            var key = Field().Match(child.GetAttribute("[(ngModel)]") ?? "") is { Success: true } m ? m.Groups[1].Value : null;
            if (key is null || !key.StartsWith(stem + "_", StringComparison.Ordinal))
            {
                throw new QuestionnaireFormatException("a rating row without its field");
            }

            var cells = child.QuerySelectorAll("ion-col").ToList();
            var rowValues = cells.Select(c => c.QuerySelector("ion-radio")).OfType<IElement>().Select(RadioValue).ToList();
            if (values is not null && !values.SequenceEqual(rowValues))
            {
                throw new QuestionnaireFormatException("rating rows with different columns");
            }

            values = rowValues;
            string? left = null, right = null;
            if (cells.Count > 0 && cells[0].QuerySelector("ion-radio") is null)
            {
                left = cells[0].TextContent.Trim();
            }

            if (cells.Count > 1 && cells[^1].QuerySelector("ion-radio") is null)
            {
                right = cells[^1].TextContent.Trim();
            }

            rows.Add(new CampusVirtualQuestionnaireRow(key[(stem.Length + 1)..], previousLabel ?? "", left, right));
            previousLabel = null;
        }

        values ??= [];
        if (labels.Count != values.Count)
        {
            throw new QuestionnaireFormatException("a rating whose columns don't match its header");
        }

        return (rows, [.. values.Select((v, i) => new CampusVirtualQuestionnaireColumn(v, labels[i], v == "-1"))]);
    }

    private static CampusVirtualQuestionnaireSlider SliderOf(IReadOnlyList<IElement> all, IReadOnlyList<IElement> body)
    {
        var range = all.FirstOrDefault(e => e.LocalName == "ion-range");
        double Attribute(string name) => double.TryParse(range?.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        if (range is null)
        {
            // A review shows a slider's answer as text only.
            return new CampusVirtualQuestionnaireSlider(0, 0, 0, null, null, null);
        }

        string? Label(string slot) => range.Children.FirstOrDefault(c => c.LocalName == "ion-label" && c.GetAttribute("slot") == slot)?.TextContent.Trim();
        var center = body.FirstOrDefault(b => b.ClassList.Contains("text-center"))?.QuerySelector("core-format-text")?.GetAttribute("text");
        return new CampusVirtualQuestionnaireSlider(Attribute("min"), Attribute("max"), Attribute("step") is > 0 and var s ? s : 1,
            Label("start"), Label("end"), string.IsNullOrWhiteSpace(center) ? null : center);
    }

    /// <summary>The answer saved so far, from <c>otherdata</c>: what Moodle loaded for the response in progress (or the review's
    /// response). <c>false</c> or absent means none.</summary>
    private static CampusVirtualQuestionnaireAnswer? AnswerOf(CampusVirtualQuestionnaireQuestion q, int typeId, IReadOnlyDictionary<string, JsonElement> data)
    {
        var stem = $"response_{typeId}_{q.Id}";
        string? Get(string key) => data.TryGetValue(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "1",
            _ => null,
        } : null;

        string? Text(string key) => Get(key) is { } html ? MoodleText.HtmlToText(html) : null; // Moodle stores a typed text as HTML ("R&amp;D")
        var id = q.Id!.Value;
        switch (q.Kind)
        {
            case CampusVirtualQuestionnaireKind.SeveralChoices:
                var values = q.Options.Where(o => Get($"{stem}_{o.Value}") is { } v && v != "0" && v.Length > 0).Select(o => o.Value).ToList();
                var otherOf = q.Options.FirstOrDefault(o => o.Other && values.Contains(o.Value));
                return values.Count == 0 ? null : new CampusVirtualQuestionnaireAnswer(id, Values: values,
                    Other: otherOf is null ? null : Text($"{stem}_o{otherOf.Value}"));
            case CampusVirtualQuestionnaireKind.Rate:
                var rows = q.Rows.Select(r => (r.Id, Value: Get($"{stem}_{r.Id}"))).Where(r => !string.IsNullOrEmpty(r.Value))
                    .ToDictionary(r => r.Id, r => r.Value!, StringComparer.Ordinal);
                return rows.Count == 0 ? null : new CampusVirtualQuestionnaireAnswer(id, Rows: rows);
            default:
                var value = Get(stem);
                if (string.IsNullOrEmpty(value))
                {
                    return null;
                }

                if (q.Kind is CampusVirtualQuestionnaireKind.Essay or CampusVirtualQuestionnaireKind.Text)
                {
                    value = MoodleText.HtmlToText(value);
                }

                var chosen = q.Options.FirstOrDefault(o => o.Other && o.Value == value);
                return new CampusVirtualQuestionnaireAnswer(id, Value: value, Other: chosen is null ? null : Text($"{stem}_o{chosen.Value}"));
        }
    }

    /// <summary>The arguments of an <c>[args]</c> binding (<c>{cmid: 204, rid: 1, action: 'nextpage'}</c>), by whole key:
    /// <c>userid: 10</c> is never read as <c>rid</c>.</summary>
    public static IReadOnlyDictionary<string, string> Args(string text)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in ArgPair().Matches(text))
        {
            args.TryAdd(m.Groups[1].Value, m.Groups[3].Success ? m.Groups[3].Value : m.Groups[2].Value);
        }

        return args;
    }

    [GeneratedRegex(@"CONTENT_OTHERDATA\.(response_[0-9]+_[0-9]+(?:_o?[0-9]+)?)\b")]
    private static partial Regex Field();

    [GeneratedRegex(@"^response_([0-9]+)_([0-9]+)(?:_(o?)([0-9]+))?$")]
    private static partial Regex FieldKey();

    [GeneratedRegex(@"(?<![\w.])([A-Za-z_][\w]*)\s*:\s*(?:'([^']*)'|(-?[0-9]+)|([A-Za-z_][\w.]*))")]
    private static partial Regex ArgPair();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>An Angular translation (<c>{{ 'plugin.mod_questionnaire.submitted' | translate }}</c>).</summary>
    [GeneratedRegex(@"\{\{[^}]*\}\}")]
    private static partial Regex Translated();
}
