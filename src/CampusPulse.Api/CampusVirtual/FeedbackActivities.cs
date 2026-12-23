using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A feedback activity's item kinds: text only (<see cref="Label"/>), a value Moodle fills in itself
/// (<see cref="Info"/>: the course, the time; not answered), one option (radio buttons), several (checkboxes), one from a
/// list, one of a rated scale, a number, a line of text, a text area.</summary>
public enum CampusVirtualFeedbackKind
{
    Label,
    Info,
    OneChoice,
    SeveralChoices,
    Dropdown,
    Rated,
    Number,
    Text,
    TextArea,
}

/// <summary>An option: <see cref="Value"/> is its number, what an answer sends; <see cref="Label"/> its text.</summary>
public sealed record CampusVirtualFeedbackOption(string Value, string Label);

/// <summary>An answer to one item: <see cref="Value"/> (an option's number, a number, a text) or <see cref="Values"/> (the
/// numbers of several options).</summary>
public sealed record CampusVirtualFeedbackAnswer(
    long ItemId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Values = null);

/// <summary>
/// An item as the student sees it: its number (when the activity numbers them), kind, question (<see cref="Text"/>; a
/// label's content is <see cref="Html"/>, sanitised), whether an answer is <see cref="Required"/>, its options (laid out
/// <see cref="Horizontal"/>ly or not), a number's <see cref="Min"/>/<see cref="Max"/>, a text's <see cref="MaxLength"/> (in
/// characters), and the <see cref="Answer"/> saved so far (an info item: the value Moodle shows and records).
/// </summary>
public sealed record CampusVirtualFeedbackItem(long Id, int? Number, CampusVirtualFeedbackKind Kind, string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Html, bool Required, bool Horizontal,
    IReadOnlyList<CampusVirtualFeedbackOption> Options, double? Min, double? Max, int? MaxLength, CampusVirtualFeedbackAnswer? Answer);

/// <summary>An item as Moodle lists it, parsed, with its type's name (the answer field is <c>&lt;type&gt;_&lt;id&gt;</c>).</summary>
public sealed record FeedbackItemForm(CampusVirtualFeedbackItem Item, string Type);

/// <summary>
/// Feedback activities (mod_feedback; CampusPulse-ro/api#103), read and answered through their web service functions. Each
/// item's <c>presentation</c> packs its settings (measured on the lab, Moodle 5.2): a choice <c>r&gt;&gt;&gt;&gt;&gt;Yes|No|Partly</c>
/// (<c>r</c> radio buttons, <c>c</c> checkboxes, <c>d</c> a list; <c>&lt;&lt;&lt;&lt;&lt;1</c> laid out horizontally), a rated one
/// <c>r&gt;&gt;&gt;&gt;&gt;0####Bad|5####Good</c>, a number <c>0|40</c> (<c>-</c> or empty: no limit), a text field
/// <c>size|maxlength</c>, a text area <c>cols|rows</c>. Answers go to <c>mod_feedback_process_page</c> as
/// <c>&lt;type&gt;_&lt;id&gt;</c> with the option's number, and a checkbox as <c>multichoice_&lt;id&gt;[n] = n</c> for each one
/// ticked (the web service fills the form's own <c>name[n]</c> elements: "1|3" in one field stores nothing). Moodle stores
/// several options as "1|3". A page Moodle refuses (a required item missing, a number out of its range, a text over its
/// length) comes back without a page to go to and without a word, so each is checked here first.
/// </summary>
public static partial class FeedbackActivities
{
    private const string ChoiceSeparator = ">>>>>";
    private const string HorizontalMark = "<<<<<1";
    private const string RatedSeparator = "####";

    /// <summary>The longest text area answer sent (Moodle stores it in a text column; this is the API's own bound).</summary>
    public const int TextAreaMaxChars = 65_535;

    /// <summary>A text field's longest answer when its settings give none (Moodle's default).</summary>
    public const int TextFieldDefaultMaxChars = 255;

    /// <summary>
    /// A page of items (<c>mod_feedback_get_page_items</c>: Moodle has already left out the items whose dependency the saved
    /// answers don't meet), with the answers saved so far (<paramref name="saved"/>, by item). <paramref name="numbered"/>:
    /// the activity numbers its items. An item type the API doesn't know (a captcha, another plugin's) is a
    /// <see cref="FeedbackFormatException"/>.
    /// </summary>
    public static IReadOnlyList<FeedbackItemForm> ParseItems(JsonElement body, IReadOnlyDictionary<long, string> saved, bool numbered)
    {
        var items = new List<FeedbackItemForm>();
        foreach (var raw in MoodleJson.Array(body, "items"))
        {
            if (MoodleJson.Number(raw, "id") is not { } id || MoodleJson.String(raw, "typ") is not { } type)
            {
                continue;
            }

            var presentation = MoodleJson.String(raw, "presentation") ?? "";
            var text = MoodleText.Formatted(MoodleJson.String(raw, "name") ?? "");
            var number = numbered && MoodleJson.Number(raw, "itemnumber") is { } n and > 0 and < 10_000 ? (int?)n : null;
            var item = new CampusVirtualFeedbackItem(id, number, CampusVirtualFeedbackKind.Text, text, null, MoodleJson.Bool(raw, "required") == true,
                false, [], null, null, null, null);
            item = type switch
            {
                "label" => item with { Kind = CampusVirtualFeedbackKind.Label, Text = "", Html = presentation, Number = null, Required = false },
                "info" => item with
                {
                    Kind = CampusVirtualFeedbackKind.Info,
                    Required = false,
                    Answer = MoodleJson.String(raw, "otherdata") is { } shown ? new CampusVirtualFeedbackAnswer(id, Value: shown) : null,
                },
                "multichoice" or "multichoicerated" => Choice(item, type, presentation),
                "numeric" => item with
                {
                    Kind = CampusVirtualFeedbackKind.Number,
                    Min = Part(presentation, 0),
                    Max = Part(presentation, 1),
                },
                "textfield" => item with
                {
                    MaxLength = Part(presentation, 1) is { } max and >= 1 and <= TextFieldDefaultMaxChars ? (int)max : TextFieldDefaultMaxChars,
                },
                "textarea" => item with { Kind = CampusVirtualFeedbackKind.TextArea, MaxLength = TextAreaMaxChars },
                _ => throw new FeedbackFormatException(type),
            };
            if (item.Kind is not (CampusVirtualFeedbackKind.Label or CampusVirtualFeedbackKind.Info) && saved.TryGetValue(id, out var value)
                && value.Length > 0)
            {
                item = item with { Answer = AnswerOf(item, value) };
            }

            items.Add(new FeedbackItemForm(item, type));
        }

        return items;
    }

    private static CampusVirtualFeedbackItem Choice(CampusVirtualFeedbackItem item, string type, string presentation)
    {
        var at = presentation.IndexOf(ChoiceSeparator, StringComparison.Ordinal);
        if (at < 1)
        {
            throw new FeedbackFormatException(type);
        }

        var subtype = presentation[..at];
        var rest = presentation[(at + ChoiceSeparator.Length)..];
        var horizontal = rest.EndsWith(HorizontalMark, StringComparison.Ordinal);
        rest = horizontal ? rest[..^HorizontalMark.Length] : rest;
        var rated = type == "multichoicerated";
        var options = rest.Split('|').Select((label, i) => new CampusVirtualFeedbackOption((i + 1).ToString(CultureInfo.InvariantCulture),
            MoodleText.Formatted(rated && label.IndexOf(RatedSeparator, StringComparison.Ordinal) is var r and >= 0 ? label[(r + RatedSeparator.Length)..] : label)
                .Trim())).ToList();
        var kind = (rated, subtype) switch
        {
            (true, "d") => CampusVirtualFeedbackKind.Dropdown,
            (true, "r") => CampusVirtualFeedbackKind.Rated,
            (false, "r") => CampusVirtualFeedbackKind.OneChoice,
            (false, "c") => CampusVirtualFeedbackKind.SeveralChoices,
            (false, "d") => CampusVirtualFeedbackKind.Dropdown,
            _ => throw new FeedbackFormatException($"{type} {subtype}"),
        };
        return item with { Kind = kind, Options = options, Horizontal = horizontal };
    }

    /// <summary>The number at <paramref name="index"/> of <c>a|b</c> (<c>-</c> or empty: none).</summary>
    private static double? Part(string presentation, int index) =>
        presentation.Split('|') is var parts && index < parts.Length ? MoodleJson.RealText(parts[index]) : null;

    /// <summary>A saved value (as Moodle stores it: an option number, "1|3" for checkboxes, a number, a text) as an answer.</summary>
    private static CampusVirtualFeedbackAnswer AnswerOf(CampusVirtualFeedbackItem item, string value) =>
        item.Kind == CampusVirtualFeedbackKind.SeveralChoices
            ? new CampusVirtualFeedbackAnswer(item.Id, Values: value.Split('|', StringSplitOptions.RemoveEmptyEntries))
            : new CampusVirtualFeedbackAnswer(item.Id, Value: value);

    /// <summary>The answers saved on the activity's pages and not submitted yet, by item
    /// (<c>mod_feedback_get_unfinished_responses</c>).</summary>
    public static IReadOnlyDictionary<long, string> Saved(JsonElement body)
    {
        var saved = new Dictionary<long, string>();
        foreach (var response in MoodleJson.Array(body, "responses"))
        {
            if (MoodleJson.Number(response, "item") is { } item && response.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                saved[item] = value.GetString()!;
            }
        }

        return saved;
    }

    /// <summary>
    /// The page's answers as <c>mod_feedback_process_page</c> fields, or what's wrong with them (each with its
    /// <c>questionId</c>: the item's id). <paramref name="requireAll"/>: moving on or submitting needs every required item
    /// answered, as Moodle's own check does; going back doesn't. The page's answers replace what was saved on it: a text or a
    /// number left out goes as empty, as the website's form sends it. Without it Moodle keeps the page as unfinished and never
    /// submits the feedback (choices left out it fills in itself).
    /// </summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Fields, IReadOnlyList<CampusVirtualInputProblem> Problems) Fields(
        IReadOnlyList<FeedbackItemForm> page, IReadOnlyList<CampusVirtualFeedbackAnswer> answers, bool requireAll)
    {
        var fields = new List<KeyValuePair<string, string>>();
        var problems = new List<CampusVirtualInputProblem>();
        var byId = page.ToDictionary(f => f.Item.Id);
        var seen = new HashSet<long>();
        var answered = new HashSet<long>();
        void Bad(long id, string name) => problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Answer, Name: name, QuestionId: id));

        foreach (var answer in answers)
        {
            if (!byId.TryGetValue(answer.ItemId, out var form) || !seen.Add(answer.ItemId)
                || form.Item.Kind is CampusVirtualFeedbackKind.Label or CampusVirtualFeedbackKind.Info)
            {
                Bad(answer.ItemId, "question");
                continue;
            }

            var item = form.Item;
            var name = $"{form.Type}_{item.Id}";
            var before = fields.Count;
            switch (item.Kind)
            {
                case CampusVirtualFeedbackKind.SeveralChoices:
                    var values = answer.Values ?? [];
                    if (answer.Value is not null || values.Distinct(StringComparer.Ordinal).Count() != values.Count
                        || values.Any(v => item.Options.All(o => o.Value != v)))
                    {
                        Bad(item.Id, "values");
                        continue;
                    }

                    fields.AddRange(item.Options.Where(o => values.Contains(o.Value)).Select(o => new KeyValuePair<string, string>($"{name}[{o.Value}]", o.Value)));
                    break;
                case CampusVirtualFeedbackKind.OneChoice or CampusVirtualFeedbackKind.Dropdown or CampusVirtualFeedbackKind.Rated:
                    if (answer.Values is not null || (answer.Value is { } chosen && item.Options.All(o => o.Value != chosen)))
                    {
                        Bad(item.Id, "value");
                        continue;
                    }

                    if (answer.Value is { } option)
                    {
                        fields.Add(new(name, option));
                    }

                    break;
                case CampusVirtualFeedbackKind.Number:
                    var text = answer.Value?.Trim() ?? "";
                    if (answer.Values is not null || (text.Length > 0 && (!Decimal().IsMatch(text) || MoodleJson.RealText(text) is not { } number
                        || (item.Min is { } min && number < min) || (item.Max is { } max && number > max))))
                    {
                        Bad(item.Id, "value");
                        continue;
                    }

                    if (text.Length > 0)
                    {
                        fields.Add(new(name, text.Replace(',', '.')));
                    }

                    break;
                default: // a text field or area
                    if (answer.Values is not null)
                    {
                        Bad(item.Id, "value");
                        continue;
                    }

                    var said = answer.Value?.Trim() ?? "";
                    var limit = item.MaxLength ?? TextFieldDefaultMaxChars;
                    if (said.EnumerateRunes().Count() > limit)
                    {
                        problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "value", Max: limit, QuestionId: item.Id));
                        continue;
                    }

                    if (said.Length > 0)
                    {
                        fields.Add(new(name, said));
                    }

                    break;
            }

            if (fields.Count > before)
            {
                answered.Add(item.Id);
            }
        }

        fields.AddRange(page
            .Where(f => f.Item.Kind is CampusVirtualFeedbackKind.Number or CampusVirtualFeedbackKind.Text or CampusVirtualFeedbackKind.TextArea
                && !answered.Contains(f.Item.Id))
            .Select(f => new KeyValuePair<string, string>($"{f.Type}_{f.Item.Id}", "")));

        if (requireAll)
        {
            problems.AddRange(page.Where(f => f.Item.Required && !answered.Contains(f.Item.Id) && problems.All(p => p.QuestionId != f.Item.Id))
                .Select(f => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Required, QuestionId: f.Item.Id)));
        }

        return (fields, problems);
    }

    [GeneratedRegex(@"^-?[0-9]{1,15}([.,][0-9]{1,15})?$")]
    private static partial Regex Decimal();
}

/// <summary>An item type or setting the API doesn't read (a captcha, another plugin's item): answered on Campus Virtual.</summary>
public sealed class FeedbackFormatException(string what) : Exception($"Unexpected feedback item: {what}.");
