using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>How a question of an attempt is answered (UX spec 06 §6.6): nothing (a description), one or several of
/// <see cref="CampusVirtualQuizInput.Options"/>, a text (a word, a number and its unit), an essay, a choice per stem
/// (matching), an order, or gaps in the text (cloze, select and drag-into-text questions).</summary>
public enum CampusVirtualQuizInputKind
{
    None,
    OneChoice,
    SeveralChoices,
    Text,
    Essay,
    Matching,
    Ordering,
    Gaps,
}

/// <summary>A gap in a question's text: a text field, a select, a group of radio buttons or of checkboxes (cloze), or a
/// place to drop one of the question's <see cref="CampusVirtualQuizInput.DragChoices"/> (drag into text).</summary>
public enum CampusVirtualQuizGapKind
{
    Text,
    Select,
    Radio,
    Checkbox,
    Drop,
}

/// <summary>An essay's answer box: a rich text editor (HTML), plain text, plain text in a monospaced font, or none
/// (attachments only).</summary>
public enum CampusVirtualQuizEssayFormat
{
    Editor,
    Plain,
    Monospaced,
    None,
}

/// <summary>A choice or a select option. <see cref="Value"/>: what an answer sends back. <see cref="Label"/>: its numbering as
/// the teacher set it ("a.", "1.", or empty). <see cref="Correct"/>: Moodle's mark on it after a Check (null: not shown).
/// <see cref="FeedbackHtml"/>: the teacher's feedback for this choice, when shown.</summary>
public sealed record CampusVirtualQuizOption(string Value, string Label, string Html, bool Selected, bool? Correct, string? FeedbackHtml = null);

/// <summary>A matching question's row: the stem, the option chosen for it (null: none), and Moodle's mark on it.</summary>
public sealed record CampusVirtualQuizStem(string Id, string Html, string? Value, bool? Correct);

/// <summary>An ordering question's item: <see cref="Key"/> is what an answer's order lists.</summary>
public sealed record CampusVirtualQuizItem(string Key, string Html);

/// <summary>
/// A gap of a <see cref="CampusVirtualQuizInputKind.Gaps"/> question. It sits in the question's HTML at
/// <c>&lt;span data-cp-gap="<see cref="Id"/>"&gt;&lt;/span&gt;</c> (a radio or checkbox group as a block there).
/// <see cref="Size"/>: a text field's width in characters, as Moodle sizes it to the expected answer.
/// <see cref="Group"/>: a drop place takes the <see cref="CampusVirtualQuizInput.DragChoices"/> of its group; a select's
/// options are its group's. <see cref="Values"/>: the current answer (one value, several for checkboxes, none when empty).
/// </summary>
public sealed record CampusVirtualQuizGap(string Id, CampusVirtualQuizGapKind Kind, int? Size, int? Group, IReadOnlyList<CampusVirtualQuizOption> Options,
    IReadOnlyList<string> Values, bool? Correct);

/// <summary>A word (or a short formatted text) to drag into a drop place of its <see cref="Group"/>; <see cref="Value"/> is what
/// a place's answer sends. <see cref="Infinite"/>: it can be used in more than one place.</summary>
public sealed record CampusVirtualQuizDragChoice(string Value, int Group, string Html, bool Infinite);

/// <summary>What an essay's attachments may be: at most <see cref="Max"/> files (-1: no limit), at least
/// <see cref="Required"/>, each at most <see cref="MaxBytes"/> (0: the site's limit), of <see cref="Types"/> (extensions; empty:
/// any). <see cref="TypesUnknown"/>: the teacher's list has a type that can't be turned into extensions, so the API can't
/// check files and takes none.</summary>
public sealed record CampusVirtualQuizAttachmentRules(int Max, int Required, long MaxBytes, IReadOnlyList<string> Types, bool TypesUnknown);

/// <summary>
/// An essay: its answer box (<see cref="Format"/>), the answer so far (<see cref="Text"/>: HTML for the editor, sanitised;
/// plain text otherwise), the teacher's word limits and lines, and its attachments (<see cref="Attachments"/>: null when it
/// takes none; <see cref="Files"/>: the ones attached so far, through the file proxy). <see cref="TextHasEmbeddedFiles"/>: the
/// answer has images pasted on Campus Virtual, which a save from here would lose, so its text is changed there only (its
/// attachments still can be).
/// </summary>
public sealed record CampusVirtualQuizEssay(CampusVirtualQuizEssayFormat Format, string Text, bool TextRequired, int? MinWords, int? MaxWords, int Lines,
    bool TextHasEmbeddedFiles, CampusVirtualQuizAttachmentRules? Attachments, IReadOnlyList<CampusVirtualFileRef> Files);

/// <summary>
/// A question's answer controls as data, by <see cref="Kind"/> (only that kind's fields are set), and what an answer sends
/// back (<see cref="CampusVirtualQuizAnswer"/>). <see cref="ReadOnly"/>: the question takes no answer now (checked, or its
/// time is over).
/// <list type="bullet">
/// <item><c>oneChoice</c> (multichoice with one answer, true/false, calculated multichoice): <see cref="Options"/>;
/// <see cref="CanClear"/> when Moodle offers "Clear my choice". Answer: <c>choice</c>, null to clear.</item>
/// <item><c>severalChoices</c>: <see cref="Options"/>. Answer: <c>choices</c>, the values ticked.</item>
/// <item><c>text</c> (short answer, numerical, calculated): <see cref="Text"/>, <see cref="Size"/>; <see cref="Inline"/> when
/// the blank sits in the question's HTML (at <c>data-cp-gap="answer"</c>), else it goes under it; <see cref="Units"/> to pick
/// from (<see cref="Unit"/> picked), before the number when <see cref="UnitsBefore"/>; <see cref="Correct"/>, Moodle's mark on
/// it after a Check. Answer: <c>text</c> (a decimal comma or point both work), <c>unit</c>.</item>
/// <item><c>essay</c>: <see cref="Essay"/>. Answer: <c>text</c> (null keeps it); attachments through their own endpoint.</item>
/// <item><c>matching</c>: <see cref="Stems"/>, each choosing one of <see cref="Options"/>. Answer: <c>parts</c>, stem id → [value].</item>
/// <item><c>ordering</c>: <see cref="Items"/> in their current order, laid out side by side when <see cref="Horizontal"/>.
/// Answer: <c>order</c>, every item's key.</item>
/// <item><c>gaps</c> (cloze, select missing words, drag into text): <see cref="Gaps"/> placed in the question's HTML, and the
/// <see cref="DragChoices"/> for drop places. Answer: <c>parts</c>, gap id → its values.</item>
/// </list>
/// </summary>
public sealed record CampusVirtualQuizInput(CampusVirtualQuizInputKind Kind, bool ReadOnly, IReadOnlyList<CampusVirtualQuizOption>? Options = null,
    bool? CanClear = null, string? Text = null, int? Size = null, bool? Inline = null, IReadOnlyList<string>? Units = null, string? Unit = null,
    bool? UnitsBefore = null, CampusVirtualQuizEssay? Essay = null, IReadOnlyList<CampusVirtualQuizStem>? Stems = null,
    IReadOnlyList<CampusVirtualQuizItem>? Items = null, bool? Horizontal = null, IReadOnlyList<CampusVirtualQuizGap>? Gaps = null,
    IReadOnlyList<CampusVirtualQuizDragChoice>? DragChoices = null, bool? Correct = null);

/// <summary>Where Moodle keeps a question's flag and the checksum that lets its owner change it (from the question's own
/// HTML; never sent to a client).</summary>
public sealed record QuizFlagKey(long QubaId, long QuestionId, long QaId, int Slot, string Checksum);

/// <summary>
/// What the API needs to write a question's answer, read from its HTML and never sent to a client: the fields' prefix
/// (<c>q&lt;usage&gt;:&lt;slot&gt;_</c>), the sequence check Moodle expects back, the flag's key, the Check and Try again
/// buttons, each control's field (<see cref="Fields"/>: a control key → its field name without the prefix) and the hidden
/// values a save must carry (<see cref="Hidden"/>: an essay's format and draft areas).
/// </summary>
public sealed record QuizQuestionForm(string Prefix, int SequenceCheck, QuizFlagKey? Flag, bool CanCheck, bool CanTryAgain,
    IReadOnlyDictionary<string, string> Fields, IReadOnlyDictionary<string, string> Hidden)
{
    public const string Answer = "answer";
    public const string Unit = "unit";

    public static string ChoiceKey(string value) => "choice:" + value;

    public static string PartKey(string id) => "part:" + id;

    public static string PartChoiceKey(string id, string value) => $"part:{id}:{value}";

    public string Field(string local) => Prefix + local;
}

/// <summary>A question of an attempt read out of Moodle's HTML: the question's own text (sanitised, with the gaps' places),
/// its controls as data, what a write needs, and what Moodle shows after a Check (feedback, the right answer, a validation
/// message, the tries left). <see cref="StoredEssayText"/>: an essay's text exactly as Moodle put it in the answer box (a
/// save that keeps the text sends it back so).</summary>
public sealed record ParsedQuizQuestion(string Html, CampusVirtualQuizInput? Input, QuizQuestionForm? Form, string? ValidationError,
    string? FeedbackHtml, string? RightAnswerHtml, int? TriesLeft, string? StoredEssayText = null);

/// <summary>
/// Reads a question of an attempt in progress out of the HTML Moodle renders for it (<c>mod_quiz_get_attempt_data</c>; lab
/// fixtures <c>quiz-questions/</c>): the typed controls of every type the in-app attempt draws
/// (<see cref="QuizRules.InAppTypes"/>), the field each one posts, and the question's text with a
/// <c>&lt;span data-cp-gap="…"&gt;</c> where a gap sits. Moodle's scripts, flag controls, hidden fields (with the session
/// key), file pickers and icons never reach a client: they are read here and dropped.
/// </summary>
public static partial class QuizQuestionHtml
{
    /// <summary>The attribute that marks a gap's place in a question's HTML: the only one a client finds there that Moodle
    /// didn't write (any copy of it in the teacher's own HTML is removed first).</summary>
    public const string GapAttribute = "data-cp-gap";

    private static readonly HtmlParser Parser = new();

    private const string Noise = "script, noscript, .info, .questionflag, .accesshide, .visually-hidden, .sr-only, i.icon, img.icon, "
        + ".filemanager, .im-controls, .im-feedback, .outcome, .validationerror, input[type=hidden], button, input[type=submit]";

    /// <summary>A question of an attempt. <paramref name="settings"/>: the question's <c>settings</c> JSON
    /// (<c>get_question_definition_for_external_rendering</c>: an essay's format and limits). <paramref name="clean"/>
    /// sanitises an HTML fragment for the student (images through the file proxy) and keeps the gaps' places.</summary>
    public static ParsedQuizQuestion Parse(string type, string html, string? settings, Func<string, string> clean)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            // A page of a sequential attempt the student hasn't reached: Moodle sends no HTML for it.
            return new ParsedQuizQuestion("", null, null, null, null, null, null);
        }

        var document = Parser.ParseDocument(html);
        var question = document.QuerySelector(".que") ?? document.Body!;
        foreach (var marked in question.QuerySelectorAll($"[{GapAttribute}]"))
        {
            marked.RemoveAttribute(GapAttribute);
        }

        var form = FormOf(question);
        var triesLeft = TriesLeftOf(question, form);
        var outcome = question.QuerySelector(".outcome");
        var feedback = outcome is null ? null
            : string.Concat(outcome.QuerySelectorAll(".specificfeedback, .generalfeedback, .numpartscorrect, .hint").Select(f => f.OuterHtml));
        var rightAnswer = outcome?.QuerySelector(".rightanswer")?.InnerHtml;
        var validation = question.QuerySelector(".validationerror")?.TextContent is { } v && MoodleText.Plain(v) is { Length: > 0 } text ? text : null;
        var formulation = question.QuerySelector(".formulation") ?? question;
        var storedEssay = type == "essay" && form is not null
            ? formulation.QuerySelectorAll("textarea").FirstOrDefault(t => t.GetAttribute("name") == form.Field(QuizQuestionForm.Answer))?.TextContent
            : null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var input = form is null ? null : InputOf(type, formulation, form.Prefix, fields, ParseSettings(settings), clean);
        foreach (var noise in formulation.QuerySelectorAll(Noise))
        {
            noise.Remove();
        }

        var body = formulation.QuerySelector(".qtext") is { } qtext && type != "multianswer" ? qtext : formulation;
        foreach (var leftover in body.QuerySelectorAll("input, select, textarea, .ablock, .answercontainer, .attachments"))
        {
            leftover.Remove();
        }

        return new ParsedQuizQuestion(clean(body.InnerHtml), input, form is null ? null : form with { Fields = fields }, validation,
            string.IsNullOrEmpty(feedback) ? null : clean(feedback), rightAnswer is null ? null : clean(rightAnswer), triesLeft, storedEssay);
    }

    /// <summary>The field prefix, sequence check, flag key and buttons; null when the HTML has no question form (a page the
    /// student can't see).</summary>
    private static QuizQuestionForm? FormOf(IElement question)
    {
        var sequence = question.QuerySelectorAll("input[type=hidden]").FirstOrDefault(i =>
            (i.GetAttribute("name") ?? "").EndsWith(":sequencecheck", StringComparison.Ordinal));
        if (sequence is null || !int.TryParse(sequence.GetAttribute("value"), NumberStyles.None, CultureInfo.InvariantCulture, out var check))
        {
            return null;
        }

        var name = sequence.GetAttribute("name")!;
        var prefix = name[..^":sequencecheck".Length];
        if (!FieldPrefix().IsMatch(prefix))
        {
            return null;
        }

        var hidden = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in question.QuerySelectorAll("input[type=hidden]"))
        {
            if (input.GetAttribute("name") is { } field && field.StartsWith(prefix, StringComparison.Ordinal) && field.Length > prefix.Length)
            {
                hidden.TryAdd(field[prefix.Length..], input.GetAttribute("value") ?? "");
            }
        }

        return new QuizQuestionForm(prefix, check, FlagOf(question), Enabled(question, prefix + "-submit"), Enabled(question, prefix + "-tryagain"),
            new Dictionary<string, string>(), hidden);
    }

    private static bool Enabled(IElement question, string name) =>
        question.QuerySelectorAll("button, input[type=submit]").Any(b => b.GetAttribute("name") == name && !b.HasAttribute("disabled"));

    /// <summary>The flag's key from the question's <c>questionflagpostdata</c> (its session key is left out).</summary>
    private static QuizFlagKey? FlagOf(IElement question)
    {
        var data = question.QuerySelector("input.questionflagpostdata")?.GetAttribute("value");
        if (data is null)
        {
            return null;
        }

        var pairs = data.Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]), StringComparer.Ordinal);
        long Long(string key) => pairs.TryGetValue(key, out var value) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var checksum = pairs.GetValueOrDefault("checksum") ?? "";
        return Long("qubaid") > 0 && Long("qid") > 0 && Long("qaid") > 0 && Long("slot") > 0 && Checksum().IsMatch(checksum)
            ? new QuizFlagKey(Long("qubaid"), Long("qid"), Long("qaid"), (int)Long("slot"), checksum)
            : null;
    }

    /// <summary>The tries an interactive question has left, from its state line ("Tries remaining: 2", in the student's
    /// language), while it can still be checked or tried again.</summary>
    private static int? TriesLeftOf(IElement question, QuizQuestionForm? form) =>
        form is { CanCheck: true } or { CanTryAgain: true } && question.ClassList.Contains("interactive")
        && question.QuerySelector(".info .state")?.TextContent is { } state && Digits().Match(state) is { Success: true } match
        && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var tries)
            ? tries
            : null;

    private static JsonElement? ParseSettings(string? settings)
    {
        if (string.IsNullOrWhiteSpace(settings))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(settings).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CampusVirtualQuizInput? InputOf(string type, IElement formulation, string prefix, Dictionary<string, string> fields,
        JsonElement? settings, Func<string, string> clean) => type switch
        {
            "description" => new CampusVirtualQuizInput(CampusVirtualQuizInputKind.None, ReadOnly: true),
            "multichoice" or "truefalse" or "calculatedmulti" => Choices(formulation, prefix, fields, clean),
            "shortanswer" or "numerical" or "calculated" or "calculatedsimple" => TextAnswer(formulation, prefix, fields),
            "essay" => Essay(formulation, prefix, fields, settings, clean),
            "match" or "randomsamatch" => Matching(formulation, prefix, fields, clean),
            "ordering" => Ordering(formulation, prefix, fields, clean),
            "gapselect" or "ddwtos" or "multianswer" => Gaps(type, formulation, prefix, fields, clean),
            _ => null,
        };

    private static string? LocalName(IElement element, string prefix) =>
        element.GetAttribute("name") is { } name && name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length
            ? name[prefix.Length..]
            : null;

    private static bool Disabled(IElement element) => element.HasAttribute("disabled") || element.HasAttribute("readonly");

    /// <summary>Moodle's mark on a control or its row: right, wrong (a partly right one counts as not right), or none.</summary>
    private static bool? CorrectOf(IElement? element)
    {
        for (var e = element; e is not null && !e.ClassList.Contains("formulation"); e = e.ParentElement)
        {
            if (e.ClassList.Contains("correct"))
            {
                return true;
            }

            if (e.ClassList.Contains("incorrect") || e.ClassList.Contains("partiallycorrect"))
            {
                return false;
            }

            if (e.ClassList.Contains("r0") || e.ClassList.Contains("r1") || e.ClassList.Contains("subquestion") || e.TagName is "TD" or "TR")
            {
                break;
            }
        }

        return null;
    }

    /// <summary>
    /// A choice's numbering ("a. ", "1. ", or none), taken out of its label. Moodle writes <c>ERR</c> there when the question's
    /// numbering style isn't one it knows (seen on calculated multichoice questions): no numbering, not a label to show.
    /// </summary>
    internal static string AnswerNumber(IElement? label)
    {
        var number = label?.QuerySelector(".answernumber");
        var text = number?.TextContent.Trim() ?? "";
        number?.Remove();
        return text == "ERR" ? "" : text;
    }

    /// <summary>A choice's label and content: the teacher's numbering ("a. ") apart, the per-choice feedback apart.</summary>
    private static (string Label, string Html, string? Feedback) ChoiceContent(IElement row, IElement input, Func<string, string> clean)
    {
        var id = input.GetAttribute("id");
        var label = row.QuerySelector("[data-region=answer-label]")
            ?? row.QuerySelectorAll("label").FirstOrDefault(l => id is not null && l.GetAttribute("for") == id)
            ?? row.QuerySelector("label");
        var numbering = AnswerNumber(label);
        var feedback = row.QuerySelectorAll(".specificfeedback").Select(f => f.InnerHtml).ToList();
        foreach (var specific in row.QuerySelectorAll(".specificfeedback"))
        {
            specific.Remove();
        }

        var content = label?.QuerySelector(".flex-fill") ?? label;
        return (numbering, clean(content?.InnerHtml.Trim() ?? ""), feedback.Count > 0 ? clean(string.Concat(feedback)) : null);
    }

    private static CampusVirtualQuizInput? Choices(IElement formulation, string prefix, Dictionary<string, string> fields, Func<string, string> clean)
    {
        var inputs = formulation.QuerySelectorAll("input[type=radio], input[type=checkbox]").Where(i => LocalName(i, prefix) is not null).ToList();
        if (inputs.Count == 0)
        {
            return null;
        }

        var several = inputs.Any(i => i.GetAttribute("type") == "checkbox");
        var options = new List<CampusVirtualQuizOption>();
        var canClear = false;
        foreach (var input in inputs)
        {
            var local = LocalName(input, prefix)!;
            var value = input.GetAttribute("value") ?? "";
            if (!several && value == "-1")
            {
                canClear = true; // "Clear my choice": the -1 radio
                continue;
            }

            var row = input.ParentElement ?? input;
            var (label, content, feedback) = ChoiceContent(row, input, clean);
            if (several)
            {
                // choice0…n, each a checkbox posting 1 (and a hidden 0 before it).
                var index = local.StartsWith("choice", StringComparison.Ordinal) ? local["choice".Length..] : local;
                fields[QuizQuestionForm.ChoiceKey(index)] = local;
                options.Add(new CampusVirtualQuizOption(index, label, content, input.HasAttribute("checked"), CorrectOf(row), feedback));
            }
            else
            {
                fields[QuizQuestionForm.Answer] = local;
                options.Add(new CampusVirtualQuizOption(value, label, content, input.HasAttribute("checked"), CorrectOf(row), feedback));
            }
        }

        return new CampusVirtualQuizInput(several ? CampusVirtualQuizInputKind.SeveralChoices : CampusVirtualQuizInputKind.OneChoice,
            inputs.All(Disabled), Options: options, CanClear: several ? null : canClear);
    }

    private static CampusVirtualQuizInput? TextAnswer(IElement formulation, string prefix, Dictionary<string, string> fields)
    {
        var answer = formulation.QuerySelectorAll("input[type=text]").FirstOrDefault(i => LocalName(i, prefix) == QuizQuestionForm.Answer);
        if (answer is null)
        {
            return null;
        }

        fields[QuizQuestionForm.Answer] = QuizQuestionForm.Answer;
        var units = new List<string>();
        string? unit = null;
        bool? before = null;
        IElement? unitControl = formulation.QuerySelectorAll("select").FirstOrDefault(s => LocalName(s, prefix) == QuizQuestionForm.Unit);
        if (unitControl is not null)
        {
            foreach (var option in unitControl.QuerySelectorAll("option").Where(o => (o.GetAttribute("value") ?? "").Length > 0))
            {
                units.Add(option.GetAttribute("value")!);
                unit = option.HasAttribute("selected") ? option.GetAttribute("value") : unit;
            }
        }
        else if (formulation.QuerySelectorAll("input[type=radio]").Where(r => LocalName(r, prefix) == QuizQuestionForm.Unit).ToList() is { Count: > 0 } radios)
        {
            unitControl = radios[0];
            units.AddRange(radios.Select(r => r.GetAttribute("value") ?? ""));
            unit = radios.FirstOrDefault(r => r.HasAttribute("checked"))?.GetAttribute("value");
        }

        if (unitControl is not null)
        {
            fields[QuizQuestionForm.Unit] = QuizQuestionForm.Unit;
            before = unitControl.CompareDocumentPosition(answer).HasFlag(DocumentPositions.Following);
        }

        var inline = answer.Closest(".qtext") is not null;
        var size = int.TryParse(answer.GetAttribute("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : (int?)null;
        var input = new CampusVirtualQuizInput(CampusVirtualQuizInputKind.Text, Disabled(answer), Text: answer.GetAttribute("value") ?? "", Size: size,
            Inline: inline, Units: unitControl is null ? null : units, Unit: unit, UnitsBefore: before, Correct: CorrectOf(answer));
        if (inline)
        {
            // The unit control (when the number sits in the text, Moodle puts it right beside it) goes with the blank.
            if (unitControl is not null && unitControl.Closest(".qtext") is not null)
            {
                (unitControl.Closest(".unitchoices") ?? unitControl).Remove();
            }

            ReplaceWithGap(answer, QuizQuestionForm.Answer);
        }

        return input;
    }

    private static CampusVirtualQuizInput Essay(IElement formulation, string prefix, Dictionary<string, string> fields, JsonElement? settings,
        Func<string, string> clean)
    {
        var textarea = formulation.QuerySelectorAll("textarea").FirstOrDefault(t => LocalName(t, prefix) == QuizQuestionForm.Answer);
        var format = MoodleJson.String(settings ?? default, "responseformat") switch
        {
            "editor" or "editorfilepicker" => CampusVirtualQuizEssayFormat.Editor,
            "plain" => CampusVirtualQuizEssayFormat.Plain,
            "monospaced" => CampusVirtualQuizEssayFormat.Monospaced,
            "noinline" => CampusVirtualQuizEssayFormat.None,
            _ => formulation.QuerySelector(".qtype_essay_monospaced") is not null ? CampusVirtualQuizEssayFormat.Monospaced
                : formulation.QuerySelector(".qtype_essay_plain") is not null ? CampusVirtualQuizEssayFormat.Plain
                : textarea is null && formulation.QuerySelector(".qtype_essay_response") is null ? CampusVirtualQuizEssayFormat.None
                : CampusVirtualQuizEssayFormat.Editor,
        };

        string raw;
        if (textarea is not null)
        {
            fields[QuizQuestionForm.Answer] = QuizQuestionForm.Answer;
            raw = textarea.TextContent;
        }
        else
        {
            // Read-only (Moodle shows the answer instead of the box).
            raw = formulation.QuerySelector(".qtype_essay_response")?.InnerHtml ?? "";
        }

        var embedded = raw.Contains("/draftfile.php/", StringComparison.Ordinal) || raw.Contains("@@PLUGINFILE@@", StringComparison.Ordinal)
            || EmbeddedImage().IsMatch(raw);
        var text = format == CampusVirtualQuizEssayFormat.Editor ? clean(raw) : textarea is null ? MoodleText.HtmlToText(raw) : raw;
        int? Int(string name) => settings is { } s && MoodleJson.Number(s, name) is { } n and >= int.MinValue and <= int.MaxValue ? (int)n : null;
        var attachments = Int("attachments") ?? (formulation.QuerySelector(".attachments input, .attachments .filemanager") is not null ? -1 : 0);
        CampusVirtualQuizAttachmentRules? rules = null;
        if (attachments != 0)
        {
            var list = settings is { } s && s.TryGetProperty("filetypeslist", out var types) && types.ValueKind == JsonValueKind.Array
                ? string.Join(',', types.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null).OfType<string>())
                : "";
            var (extensions, unknown) = Assignments.FileTypes(list);
            rules = new CampusVirtualQuizAttachmentRules(attachments, Math.Max(0, Int("attachmentsrequired") ?? 0),
                Math.Max(0, settings is { } m && MoodleJson.Number(m, "maxbytes") is { } bytes ? bytes : 0), extensions, unknown);
        }

        var essay = new CampusVirtualQuizEssay(format, text, Int("responserequired") is not 0, Int("minwordlimit") is > 0 and var min ? min : null,
            Int("maxwordlimit") is > 0 and var max ? max : null, Int("responsefieldlines") is > 0 and var lines ? lines : 10, embedded, rules, []);
        // An attachments-only essay has no answer box: it takes an answer while its file area is there (Moodle leaves it out once
        // the question is closed).
        var readOnly = textarea is null
            ? !formulation.QuerySelectorAll("input[type=hidden]").Any(i => LocalName(i, prefix) == "attachments")
            : Disabled(textarea);
        return new CampusVirtualQuizInput(CampusVirtualQuizInputKind.Essay, readOnly, Essay: essay);
    }

    private static CampusVirtualQuizInput? Matching(IElement formulation, string prefix, Dictionary<string, string> fields, Func<string, string> clean)
    {
        var stems = new List<CampusVirtualQuizStem>();
        List<CampusVirtualQuizOption>? options = null;
        var readOnly = true;
        foreach (var row in formulation.QuerySelectorAll("table.answer tr"))
        {
            var select = row.QuerySelectorAll("select").FirstOrDefault(s => LocalName(s, prefix) is { } n && n.StartsWith("sub", StringComparison.Ordinal));
            if (select is null)
            {
                continue;
            }

            var id = LocalName(select, prefix)!;
            fields[QuizQuestionForm.PartKey(id)] = id;
            readOnly &= Disabled(select);
            options ??= [.. select.QuerySelectorAll("option").Where(o => o.GetAttribute("value") is { Length: > 0 } v && v != "0")
                .Select(o => new CampusVirtualQuizOption(o.GetAttribute("value")!, "", Escape(o.TextContent.Trim()), false, null))];
            var chosen = select.QuerySelectorAll("option").FirstOrDefault(o => o.HasAttribute("selected"))?.GetAttribute("value");
            stems.Add(new CampusVirtualQuizStem(id, clean(row.QuerySelector("td.text")?.InnerHtml ?? ""), chosen is { Length: > 0 } and not "0" ? chosen : null,
                CorrectOf(row.QuerySelector("td.control"))));
        }

        return stems.Count == 0 ? null : new CampusVirtualQuizInput(CampusVirtualQuizInputKind.Matching, readOnly, Options: options, Stems: stems);
    }

    private static CampusVirtualQuizInput? Ordering(IElement formulation, string prefix, Dictionary<string, string> fields, Func<string, string> clean)
    {
        var response = formulation.QuerySelectorAll("input[type=hidden]").FirstOrDefault(i =>
            LocalName(i, prefix) is { } n && n.StartsWith("response_", StringComparison.Ordinal));
        var list = formulation.QuerySelector("ul.sortablelist");
        if (response is null || list is null)
        {
            return null;
        }

        fields[QuizQuestionForm.Answer] = LocalName(response, prefix)!;
        var items = list.QuerySelectorAll("li").Where(li => li.Id is { Length: > 0 })
            .ToDictionary(li => li.Id!, li => clean((li.QuerySelector("[data-itemcontent]") ?? li).InnerHtml.Trim()), StringComparer.Ordinal);
        var order = (response.GetAttribute("value") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(items.ContainsKey).Distinct().ToList();
        // The hidden response is Moodle's record of the order; any item it misses keeps the list's own place after it.
        order.AddRange(items.Keys.Where(k => !order.Contains(k)));
        return new CampusVirtualQuizInput(CampusVirtualQuizInputKind.Ordering, !list.ClassList.Contains("active"),
            Items: [.. order.Select(k => new CampusVirtualQuizItem(k, items[k]))], Horizontal: list.ClassList.Contains("horizontal"));
    }

    private static CampusVirtualQuizInput? Gaps(string type, IElement formulation, string prefix, Dictionary<string, string> fields,
        Func<string, string> clean)
    {
        var gaps = new List<CampusVirtualQuizGap>();
        List<CampusVirtualQuizDragChoice>? dragChoices = null;
        var readOnly = true;
        switch (type)
        {
            case "gapselect":
                foreach (var select in formulation.QuerySelectorAll("select").Where(s => LocalName(s, prefix) is { } n && PlaceName().IsMatch(n)).ToList())
                {
                    var id = LocalName(select, prefix)!;
                    fields[QuizQuestionForm.PartKey(id)] = id;
                    readOnly &= Disabled(select);
                    var container = select.Closest("span.control") ?? select;
                    var options = select.QuerySelectorAll("option").Where(o => (o.GetAttribute("value") ?? "").Length > 0)
                        .Select(o => new CampusVirtualQuizOption(o.GetAttribute("value")!, "", Escape(o.TextContent.Trim()), o.HasAttribute("selected"), null)).ToList();
                    gaps.Add(new CampusVirtualQuizGap(id, CampusVirtualQuizGapKind.Select, null, GroupOf(container), options,
                        [.. options.Where(o => o.Selected).Select(o => o.Value)], CorrectOf(select)));
                    ReplaceWithGap(container, id);
                }

                break;

            case "ddwtos":
                var values = formulation.QuerySelectorAll("input[type=hidden]").Where(i => LocalName(i, prefix) is { } n && PlaceName().IsMatch(n))
                    .ToDictionary(i => LocalName(i, prefix)!, i => i.GetAttribute("value") ?? "0", StringComparer.Ordinal);
                foreach (var drop in formulation.QuerySelectorAll("span.drop").ToList())
                {
                    if (NumberedClass(drop, "place") is not { } place)
                    {
                        continue;
                    }

                    var id = "p" + place.ToString(CultureInfo.InvariantCulture);
                    if (!values.TryGetValue(id, out var value))
                    {
                        continue;
                    }

                    fields[QuizQuestionForm.PartKey(id)] = id;
                    readOnly &= drop.ClassList.Contains("readonly");
                    gaps.Add(new CampusVirtualQuizGap(id, CampusVirtualQuizGapKind.Drop, null, NumberedClass(drop, "group"), [],
                        value is "" or "0" ? [] : [value], null));
                    ReplaceWithGap(drop, id);
                }

                dragChoices = [.. formulation.QuerySelectorAll(".answercontainer span.draghome").Select(choice =>
                    NumberedClass(choice, "choice") is { } number && NumberedClass(choice, "group") is { } group
                        ? new CampusVirtualQuizDragChoice(number.ToString(CultureInfo.InvariantCulture), group, clean(choice.InnerHtml.Trim()),
                            choice.ClassList.Contains("infinite"))
                        : null).OfType<CampusVirtualQuizDragChoice>()];
                break;

            case "multianswer":
                foreach (var group in formulation.QuerySelectorAll("input, select").Select(c => (Control: c, Match: LocalName(c, prefix) is { } n
                        ? ClozeName().Match(n) : Match.Empty)).Where(c => c.Match.Success).GroupBy(c => c.Match.Groups[1].Value).ToList())
                {
                    var id = "sub" + group.Key;
                    var controls = group.Select(c => c.Control).ToList();
                    var first = controls[0];
                    readOnly &= controls.All(Disabled);
                    if (first.TagName == "SELECT")
                    {
                        fields[QuizQuestionForm.PartKey(id)] = LocalName(first, prefix)!;
                        var options = first.QuerySelectorAll("option").Where(o => (o.GetAttribute("value") ?? "").Length > 0)
                            .Select(o => new CampusVirtualQuizOption(o.GetAttribute("value")!, "", Escape(o.TextContent.Trim()), o.HasAttribute("selected"), null)).ToList();
                        gaps.Add(new CampusVirtualQuizGap(id, CampusVirtualQuizGapKind.Select, null, null, options,
                            [.. options.Where(o => o.Selected).Select(o => o.Value)], CorrectOf(first)));
                        ReplaceWithGap(first.Closest("span.subquestion") ?? first, id);
                    }
                    else if (first.GetAttribute("type") == "text")
                    {
                        fields[QuizQuestionForm.PartKey(id)] = LocalName(first, prefix)!;
                        var value = first.GetAttribute("value") ?? "";
                        gaps.Add(new CampusVirtualQuizGap(id, CampusVirtualQuizGapKind.Text,
                            int.TryParse(first.GetAttribute("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null, null, [],
                            value.Length > 0 ? [value] : [], CorrectOf(first)));
                        ReplaceWithGap(first.Closest("span.subquestion") ?? first, id);
                    }
                    else
                    {
                        // A multiple choice part laid out in the text: radios (one answer) or checkboxes (several), in a fieldset,
                        // a div or a table of its own.
                        var radio = first.GetAttribute("type") == "radio";
                        var options = new List<CampusVirtualQuizOption>();
                        foreach (var control in controls.Where(c => c.GetAttribute("type") is "radio" or "checkbox"))
                        {
                            var local = LocalName(control, prefix)!;
                            var value = radio ? control.GetAttribute("value") ?? "" : ClozeName().Match(local).Groups[3].Value;
                            fields[radio ? QuizQuestionForm.PartKey(id) : QuizQuestionForm.PartChoiceKey(id, value)] = local;
                            var row = control.ParentElement ?? control;
                            var (label, content, feedback) = ChoiceContent(row, control, clean);
                            options.Add(new CampusVirtualQuizOption(value, label, content, control.HasAttribute("checked"), CorrectOf(row), feedback));
                        }

                        gaps.Add(new CampusVirtualQuizGap(id, radio ? CampusVirtualQuizGapKind.Radio : CampusVirtualQuizGapKind.Checkbox, null, null, options,
                            [.. options.Where(o => o.Selected).Select(o => o.Value)], null));
                        var wrapper = first.Closest("fieldset.answer, div.answer, table.answer") ?? first.ParentElement ?? first;
                        foreach (var outcome in wrapper.ParentElement?.Children.Where(c => c.ClassList.Contains("outcome")).ToList() ?? [])
                        {
                            outcome.Remove();
                        }

                        ReplaceWithGap(wrapper, id);
                    }
                }

                break;
        }

        return gaps.Count == 0 ? null
            : new CampusVirtualQuizInput(CampusVirtualQuizInputKind.Gaps, readOnly, Gaps: gaps, DragChoices: dragChoices);
    }

    /// <summary>Puts a gap's place where its control was.</summary>
    private static void ReplaceWithGap(IElement control, string id)
    {
        var place = control.Owner!.CreateElement("span");
        place.SetAttribute(GapAttribute, id);
        control.Replace(place);
    }

    /// <summary>The number of a class such as <c>place2</c> or <c>group1</c>.</summary>
    internal static int? NumberedClass(IElement element, string name) =>
        element.ClassList.Select(c => c.StartsWith(name, StringComparison.Ordinal)
            && int.TryParse(c.AsSpan(name.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null)
            .FirstOrDefault(n => n is not null);

    private static int? GroupOf(IElement element) => NumberedClass(element, "group");

    private static string Escape(string text) => System.Net.WebUtility.HtmlEncode(text);

    [GeneratedRegex(@"^q\d+:\d+_$")]
    private static partial Regex FieldPrefix();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Checksum();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^p\d+$")]
    private static partial Regex PlaceName();

    /// <summary>A cloze part's field: <c>sub2_answer</c> (a text, a select, radios) or <c>sub3_choice1</c> (a checkbox).</summary>
    [GeneratedRegex(@"^sub(\d+)_(answer|choice(\d+))$")]
    private static partial Regex ClozeName();

    /// <summary>An image whose source isn't a web address (data: URIs, or a draft file Moodle rewrote): it can't survive a
    /// save from here.</summary>
    [GeneratedRegex(@"<img[^>]+src\s*=\s*[""']?(?![""']|https?:)", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedImage();
}
