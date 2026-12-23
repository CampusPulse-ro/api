using System.Globalization;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// A page's answers checked against its questions and turned into the fields the questionnaire's mobile handler reads
/// (CampusPulse-ro/api#103), as measured on the lab with UPT's version (5.0.3):
/// <list type="bullet">
/// <item>yes/no sends 1 or 0; one option or a list the choice id; several options one field per ticked choice (1); an
/// "other" option its text in <c>…_o&lt;choice&gt;</c> (an "other" chosen with no text is dropped by Moodle, so the text is
/// required);</item>
/// <item>a rating one field per row with the column's value: a number, -1 for N/A, or the named degree's own label, which
/// Moodle maps back to its value;</item>
/// <item>a number must be numeric to PHP: "6,5" is dropped (and then refused as a missing answer), so the decimal comma
/// becomes a point;</item>
/// <item>a date is <c>YYYY-MM-DD</c>; an essay goes as HTML paragraphs (the website's editor writes HTML, and plain text
/// would lose its lines there), or, sent back as it was read, as Moodle stores it, formatting included; a text (an "other" option's too)
/// escaped, since Moodle cleans it as HTML: "I like &lt;this&gt;" would lose its last word;</item>
/// <item>saving a page replaces that page's answers with exactly the ones sent: a question left out is saved as unanswered.</item>
/// </list>
/// What the page doesn't show can't be checked here (a text's maximum length, a number's digits, a checkbox minimum and
/// maximum, a rating's "each column once"): Moodle checks those itself and answers the page again with its notice, which
/// the API returns as a refusal.
/// </summary>
public static partial class QuestionnaireAnswers
{
    public const int MaxTextChars = 10_000;
    public const int MaxEssayChars = 50_000;
    public const int MaxOtherChars = 1_000;

    /// <summary>The fields to send for <paramref name="answers"/> on <paramref name="page"/>, or the problems with them.
    /// <paramref name="requireAll"/>: moving on or submitting, every required question must have an answer (Moodle's own
    /// check refuses the page otherwise); going back saves the page as it is.</summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Fields, IReadOnlyList<CampusVirtualInputProblem> Problems) Fields(
        QuestionnairePageForm page, IReadOnlyList<CampusVirtualQuestionnaireAnswer> answers, bool requireAll)
    {
        var fields = new List<KeyValuePair<string, string>>();
        var problems = new List<CampusVirtualInputProblem>();
        var byId = page.Questions.Where(q => q.Question.Id is not null).ToDictionary(q => q.Question.Id!.Value);
        var seen = new HashSet<long>();
        var answered = new HashSet<long>();
        CampusVirtualInputProblem Problem(long id, string name) => new(CampusVirtualInputProblemKind.Answer, Name: name, QuestionId: id);

        foreach (var answer in answers)
        {
            if (!byId.TryGetValue(answer.QuestionId, out var form) || !seen.Add(answer.QuestionId))
            {
                problems.Add(Problem(answer.QuestionId, "question"));
                continue;
            }

            var before = problems.Count;
            var own = Of(form, answer, problems);
            if (problems.Count == before && own.Count > 0)
            {
                fields.AddRange(own);
                answered.Add(answer.QuestionId); // an answer with nothing in it (an empty text) leaves the question unanswered
            }
        }

        if (requireAll)
        {
            foreach (var form in page.Questions.Where(q => q.Question.Required && q.Question.Id is { } id && !answered.Contains(id)))
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Required, QuestionId: form.Question.Id));
            }
        }

        return (fields, problems);
    }

    /// <summary>The questions of <paramref name="page"/> whose answer in <paramref name="stored"/> (the submitted response read back) isn't the one
    /// <paramref name="sent"/>, compared as the fields each would send. Moodle's own cleaning isn't a difference: 6.50 for 6.5, a
    /// text's spaces.</summary>
    public static IReadOnlyList<CampusVirtualQuestionnaireQuestion> Differences(QuestionnairePageForm page, IReadOnlyList<KeyValuePair<string, string>> sent,
        QuestionnairePageForm stored)
    {
        var readBack = stored.Questions.Where(q => q.Question.Id is not null).ToDictionary(q => q.Question.Id!.Value, q => q.Question.Answer);
        var differs = new List<CampusVirtualQuestionnaireQuestion>();
        foreach (var form in page.Questions.Where(q => q.Question.Id is not null))
        {
            var stem = $"response_{form.TypeId}_{form.Question.Id}";
            var asked = sent.Where(f => f.Key == stem || f.Key.StartsWith(stem + "_", StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);
            var problems = new List<CampusVirtualInputProblem>();
            var got = readBack.GetValueOrDefault(form.Question.Id!.Value) is { } answer ? Of(form, answer, problems).ToDictionary(StringComparer.Ordinal) : [];
            if (problems.Count > 0 || asked.Count != got.Count || asked.Any(f => !got.TryGetValue(f.Key, out var value) || !Same(f.Value, value)))
            {
                differs.Add(form.Question);
            }
        }

        return differs;
    }

    private static bool Same(string sent, string stored) => sent == stored
        || (decimal.TryParse(sent, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && decimal.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            ? a == b
            : Words(sent) == Words(stored));

    private static string Words(string value) => string.Join(' ', MoodleText.HtmlToText(value).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static List<KeyValuePair<string, string>> Of(QuestionnaireQuestionForm form, CampusVirtualQuestionnaireAnswer answer,
        List<CampusVirtualInputProblem> problems)
    {
        var q = form.Question;
        var id = q.Id!.Value;
        var stem = $"response_{form.TypeId}_{id}";
        var fields = new List<KeyValuePair<string, string>>();
        void Add(string name, string value) => fields.Add(new(name, value));
        void Bad(string name) => problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Answer, Name: name, QuestionId: id));
        bool Unexpected(bool value, bool values, bool rows, bool other)
        {
            var wrong = (!value && answer.Value is not null) || (!values && answer.Values is not null) || (!rows && answer.Rows is not null)
                || (!other && answer.Other is not null);
            if (wrong)
            {
                Bad("question");
            }

            return wrong;
        }

        // The "other" option chosen: its text is required (Moodle drops an "other" with no text).
        void Other(CampusVirtualQuestionnaireOption option)
        {
            var text = (answer.Other ?? "").Trim();
            if (text.Length == 0 || text.Length > MaxOtherChars)
            {
                Bad("other");
                return;
            }

            Add($"{stem}_o{option.Value}", MoodleText.Escape(text));
        }

        switch (q.Kind)
        {
            case CampusVirtualQuestionnaireKind.YesNo:
            case CampusVirtualQuestionnaireKind.OneChoice:
            case CampusVirtualQuestionnaireKind.Dropdown:
                {
                    if (Unexpected(true, false, false, q.Options.Any(o => o.Other)) || answer.Value is null)
                    {
                        break;
                    }

                    var option = q.Options.FirstOrDefault(o => o.Value == answer.Value);
                    if (option is null)
                    {
                        Bad("value");
                        break;
                    }

                    Add(stem, option.Value);
                    if (option.Other)
                    {
                        Other(option);
                    }
                    else if (answer.Other is not null)
                    {
                        Bad("other");
                    }

                    break;
                }

            case CampusVirtualQuestionnaireKind.SeveralChoices:
                {
                    if (Unexpected(false, true, false, q.Options.Any(o => o.Other)) || answer.Values is null)
                    {
                        break;
                    }

                    if (answer.Values.Distinct(StringComparer.Ordinal).Count() != answer.Values.Count
                        || answer.Values.Any(v => q.Options.All(o => o.Value != v)))
                    {
                        Bad("values");
                        break;
                    }

                    foreach (var option in q.Options.Where(o => answer.Values.Contains(o.Value)))
                    {
                        Add($"{stem}_{option.Value}", "1");
                        if (option.Other)
                        {
                            Other(option);
                        }
                    }

                    if (answer.Other is not null && !q.Options.Any(o => o.Other && answer.Values.Contains(o.Value)))
                    {
                        Bad("other");
                    }

                    break;
                }

            case CampusVirtualQuestionnaireKind.Rate:
                {
                    if (Unexpected(false, false, true, false) || answer.Rows is null)
                    {
                        break;
                    }

                    foreach (var (row, value) in answer.Rows)
                    {
                        if (q.Rows.All(r => r.Id != row) || q.Columns.All(c => c.Value != value))
                        {
                            Bad("rows");
                            return [];
                        }
                    }

                    foreach (var row in q.Rows.Where(r => answer.Rows.ContainsKey(r.Id)))
                    {
                        Add($"{stem}_{row.Id}", answer.Rows[row.Id]);
                    }

                    break;
                }

            case CampusVirtualQuestionnaireKind.Text:
            case CampusVirtualQuestionnaireKind.Essay:
                {
                    if (Unexpected(true, false, false, false) || answer.Value is null)
                    {
                        break;
                    }

                    var text = answer.Value.Trim();
                    if (text.Length > (q.Kind == CampusVirtualQuestionnaireKind.Text ? MaxTextChars : MaxEssayChars))
                    {
                        problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "value",
                            Max: q.Kind == CampusVirtualQuestionnaireKind.Text ? MaxTextChars : MaxEssayChars, QuestionId: id));
                        break;
                    }

                    if (text.Length > 0)
                    {
                        var sent = q.Kind != CampusVirtualQuestionnaireKind.Essay ? MoodleText.Escape(text)
                            : form.StoredHtml is { } stored && IsUntouched(text, q.Answer?.Value) ? stored
                            : MoodleText.TextToHtml(text);
                        if (sent.Length > MobileContent.MaxValueChars)
                        {
                            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "value", Max: MaxEssayChars, QuestionId: id));
                            break;
                        }

                        Add(stem, sent);
                    }

                    break;
                }

            case CampusVirtualQuestionnaireKind.Number:
                {
                    if (Unexpected(true, false, false, false) || answer.Value is null)
                    {
                        break;
                    }

                    var text = answer.Value.Trim();
                    if (text.Length == 0)
                    {
                        break;
                    }

                    if (!Decimal().IsMatch(text))
                    {
                        Bad("value");
                        break;
                    }

                    Add(stem, text.Replace(',', '.'));
                    break;
                }

            case CampusVirtualQuestionnaireKind.Date:
                {
                    if (Unexpected(true, false, false, false) || answer.Value is null)
                    {
                        break;
                    }

                    if (!DateOnly.TryParseExact(answer.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        Bad("value");
                        break;
                    }

                    Add(stem, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    break;
                }

            case CampusVirtualQuestionnaireKind.Slider:
                {
                    if (Unexpected(true, false, false, false) || answer.Value is null)
                    {
                        break;
                    }

                    var slider = q.Slider!;
                    if (!double.TryParse(answer.Value.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                        || !double.IsFinite(value) || (slider.Max > slider.Min && (value < slider.Min || value > slider.Max))
                        || (slider.Step > 0 && Math.Abs(Math.IEEERemainder(value - slider.Min, slider.Step)) > 1e-9))
                    {
                        Bad("value");
                        break;
                    }

                    Add(stem, value.ToString(CultureInfo.InvariantCulture));
                    break;
                }

            default:
                Bad("question"); // a label takes no answer
                break;
        }

        return fields;
    }

    /// <summary>Whether an essay is sent back as it was read. The phone app read it as HTML until CampusPulse-ro/api#169, which made
    /// its lines one: that is the same text too.</summary>
    private static bool IsUntouched(string text, string? read) => read is not null
        && (text.ReplaceLineEndings("\n") == read || text == LineBreaks().Replace(read, " "));

    [GeneratedRegex(@"\s*\n\s*")]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"^-?[0-9]{1,15}([.,][0-9]{1,15})?$")]
    private static partial Regex Decimal();
}
