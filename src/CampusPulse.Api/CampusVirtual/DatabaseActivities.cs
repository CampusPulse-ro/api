using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CampusPulse.Api.Timetable;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A database field's kind (Moodle's field types). <see cref="Other"/>: a type the API doesn't know.</summary>
public enum CampusVirtualDatabaseFieldKind
{
    Text,
    TextArea,
    Number,
    Date,
    Menu,
    RadioButtons,
    Checkboxes,
    MultiMenu,
    Url,
    File,
    Picture,
    LatLong,
    Other,
}

/// <summary>A field of a database: its kind, name, description, whether an entry needs it, its options (a menu, radio
/// buttons, checkboxes, a multi-select), and whether CampusPulse can fill it in (<see cref="CanFill"/>: not files, pictures
/// or locations, which are added on Campus Virtual).</summary>
public sealed record CampusVirtualDatabaseField(long Id, CampusVirtualDatabaseFieldKind Kind, string Name, string Description, bool Required,
    IReadOnlyList<string> Options, bool CanFill);

/// <summary>A field's value in an entry, by its kind: <see cref="Text"/> (text, number, menu, radio button, a URL field's address
/// when it is <c>http</c> or <c>https</c>, a location "lat, long", a picture's alternative text), <see cref="Html"/> (a text area,
/// sanitised; what a URL field has when it isn't such an address, as text), <see cref="Values"/> (checkboxes,
/// a multi-select), <see cref="Date"/>, <see cref="Files"/> (a file or picture, through the file proxy).</summary>
public sealed record CampusVirtualDatabaseValue(
    long FieldId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Html = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Values = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? Date = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CampusVirtualFileRef>? Files = null);

/// <summary>An entry: its author (<see cref="Mine"/>: the student's own), when it was added and changed, whether it waits for
/// a teacher's approval (only its author and teachers see it until then), and its values in the fields' order.</summary>
public sealed record CampusVirtualDatabaseEntry(long Id, string Author, bool Mine, DateTimeOffset? CreatedAt, DateTimeOffset? ModifiedAt,
    bool AwaitingApproval, IReadOnlyList<CampusVirtualDatabaseValue> Values);

/// <summary>A value the student gives a field: <see cref="Value"/> (a text, a number, an option, a URL, a date
/// <c>yyyy-MM-dd</c>) or <see cref="Values"/> (the options of checkboxes or a multi-select).</summary>
public sealed record CampusVirtualDatabaseValueInput(
    long FieldId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Values = null);

/// <summary>One item of <c>mod_data_add_entry</c>'s <c>data</c>: the field, the part of it (<see cref="Subfield"/>: a date's
/// day, a text area's format), and the value JSON-encoded, as the function takes it.</summary>
public sealed record DatabaseDataItem(long FieldId, string? Subfield, string Json);

/// <summary>
/// Databases (mod_data; CampusPulse-ro/api#103) through their web service functions, measured on the lab (Moodle 5.2):
/// <list type="bullet">
/// <item>an entry's contents come per field: a date as a timestamp (the day at midnight UTC), checkboxes and multi-selects
/// as <c>opt1##opt3</c>, a text area as its text and format (<c>content1</c>), a file or picture as its file name and files
/// (a picture also has its thumbnail, <c>thumb_</c>);</item>
/// <item><c>mod_data_add_entry</c> takes each value JSON-encoded (a string, or an array for checkboxes and multi-selects), a
/// date as its <c>day</c>, <c>month</c> and <c>year</c>, a text area as its HTML with <c>content1</c> (the format) and
/// <c>itemid</c> (no draft files). A refused entry comes back as <c>newentryid</c> 0 with Moodle's notifications.</item>
/// </list>
/// Files, pictures and locations aren't sent: an entry needing one is added on Campus Virtual.
/// </summary>
public static partial class DatabaseActivities
{
    /// <summary>The longest text a text or text area field takes from the API (Moodle stores it in a text column; this is the
    /// API's own bound).</summary>
    public const int TextMaxChars = 65_535;

    /// <summary>The years a date field offers (Moodle's date selector).</summary>
    public const int FirstYear = 1900;

    public const int LastYear = 2050;

    private const int UrlMaxChars = 2048;

    private const string HtmlFormat = "1";

    public static IReadOnlyList<CampusVirtualDatabaseField> ParseFields(JsonElement body) =>
    [
        .. MoodleJson.Array(body, "fields").Where(f => MoodleJson.Number(f, "id") is not null).Select(f =>
        {
            var kind = (MoodleJson.String(f, "type") ?? "") switch
            {
                "text" => CampusVirtualDatabaseFieldKind.Text,
                "textarea" => CampusVirtualDatabaseFieldKind.TextArea,
                "number" => CampusVirtualDatabaseFieldKind.Number,
                "date" => CampusVirtualDatabaseFieldKind.Date,
                "menu" => CampusVirtualDatabaseFieldKind.Menu,
                "radiobutton" => CampusVirtualDatabaseFieldKind.RadioButtons,
                "checkbox" => CampusVirtualDatabaseFieldKind.Checkboxes,
                "multimenu" => CampusVirtualDatabaseFieldKind.MultiMenu,
                "url" => CampusVirtualDatabaseFieldKind.Url,
                "file" => CampusVirtualDatabaseFieldKind.File,
                "picture" => CampusVirtualDatabaseFieldKind.Picture,
                "latlong" => CampusVirtualDatabaseFieldKind.LatLong,
                _ => CampusVirtualDatabaseFieldKind.Other,
            };
            IReadOnlyList<string> options = kind is CampusVirtualDatabaseFieldKind.Menu or CampusVirtualDatabaseFieldKind.RadioButtons
                or CampusVirtualDatabaseFieldKind.Checkboxes or CampusVirtualDatabaseFieldKind.MultiMenu
                ? [.. (MoodleJson.String(f, "param1") ?? "").Split('\n').Select(o => o.Trim()).Where(o => o.Length > 0).Distinct(StringComparer.Ordinal)]
                : [];
            return new CampusVirtualDatabaseField(MoodleJson.Number(f, "id")!.Value, kind, MoodleText.Formatted(MoodleJson.String(f, "name") ?? "").Trim(),
                MoodleText.Formatted(MoodleJson.String(f, "description") ?? "").Trim(), MoodleJson.Bool(f, "required") == true, options,
                kind is not (CampusVirtualDatabaseFieldKind.File or CampusVirtualDatabaseFieldKind.Picture or CampusVirtualDatabaseFieldKind.LatLong
                    or CampusVirtualDatabaseFieldKind.Other));
        }),
    ];

    /// <summary>
    /// An entry of <c>mod_data_get_entries</c> / <c>_get_entry</c> with its values in the fields' order.
    /// <paramref name="file"/> registers one of its files for the student (null: not one of Campus Virtual's);
    /// <paramref name="clean"/> sanitises a text area's HTML.
    /// </summary>
    public static CampusVirtualDatabaseEntry ParseEntry(JsonElement entry, IReadOnlyList<CampusVirtualDatabaseField> fields, long moodleUserId,
        bool approval, Func<JsonElement, CampusVirtualFileRef?> file, Func<string, string> clean)
    {
        var contents = MoodleJson.Array(entry, "contents").Where(c => MoodleJson.Number(c, "fieldid") is not null)
            .GroupBy(c => MoodleJson.Number(c, "fieldid")!.Value).ToDictionary(g => g.Key, g => g.First());
        var values = new List<CampusVirtualDatabaseValue>();
        foreach (var field in fields)
        {
            if (contents.TryGetValue(field.Id, out var content) && ValueOf(field, content, file, clean) is { } value)
            {
                values.Add(value);
            }
        }

        return new CampusVirtualDatabaseEntry(MoodleJson.Number(entry, "id") ?? 0, MoodleText.Formatted(MoodleJson.String(entry, "fullname") ?? ""),
            MoodleJson.Number(entry, "userid") == moodleUserId, MoodleJson.Time(entry, "timecreated"), MoodleJson.Time(entry, "timemodified"),
            approval && MoodleJson.Bool(entry, "approved") != true, values);
    }

    private static CampusVirtualDatabaseValue? ValueOf(CampusVirtualDatabaseField field, JsonElement content, Func<JsonElement, CampusVirtualFileRef?> file,
        Func<string, string> clean)
    {
        var text = MoodleJson.String(content, "content");
        var extra = MoodleJson.String(content, "content1");
        switch (field.Kind)
        {
            case CampusVirtualDatabaseFieldKind.TextArea:
                if (text is null)
                {
                    return null;
                }

                var html = extra == HtmlFormat ? WithFileUrls(text, content) : MoodleText.TextToHtml(text);
                return new CampusVirtualDatabaseValue(field.Id, Html: clean(html));
            case CampusVirtualDatabaseFieldKind.Date:
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds) && seconds is > -2_208_988_800 and < 253_402_300_800
                    ? new CampusVirtualDatabaseValue(field.Id, Date: RomanianTime.DateOf(DateTimeOffset.FromUnixTimeSeconds(seconds)))
                    : null;
            case CampusVirtualDatabaseFieldKind.Checkboxes or CampusVirtualDatabaseFieldKind.MultiMenu:
                var chosen = (text ?? "").Split("##").Where(v => v.Length > 0).ToList();
                return chosen.Count > 0 ? new CampusVirtualDatabaseValue(field.Id, Values: chosen) : null;
            case CampusVirtualDatabaseFieldKind.File or CampusVirtualDatabaseFieldKind.Picture:
                var all = MoodleJson.Array(content, "files").ToList();
                var named = all.Where(f => MoodleJson.String(f, "filename") == text).ToList();
                var refs = (named.Count > 0 ? named : all.Where(f => MoodleJson.String(f, "filename")?.StartsWith("thumb_", StringComparison.Ordinal) != true))
                    .Select(file).OfType<CampusVirtualFileRef>().ToList();
                return refs.Count > 0
                    ? new CampusVirtualDatabaseValue(field.Id, Text: field.Kind == CampusVirtualDatabaseFieldKind.Picture ? extra : null, Files: refs)
                    : null;
            case CampusVirtualDatabaseFieldKind.Url:
                return string.IsNullOrWhiteSpace(text) ? null
                    : WebAddress.Of(text) is { } address ? new CampusVirtualDatabaseValue(field.Id, Text: address)
                    : new CampusVirtualDatabaseValue(field.Id, Html: clean(MoodleText.TextToHtml(text)));
            case CampusVirtualDatabaseFieldKind.LatLong:
                return text is not null && extra is not null ? new CampusVirtualDatabaseValue(field.Id, Text: $"{text}, {extra}") : null;
            default:
                return text is not null ? new CampusVirtualDatabaseValue(field.Id, Text: text) : null;
        }
    }

    /// <summary>A text area's HTML with its embedded files' placeholders (<c>@@PLUGINFILE@@/name</c>) pointed at the files
    /// Moodle lists for it, so the sanitiser sends them through the file proxy.</summary>
    private static string WithFileUrls(string html, JsonElement content)
    {
        var urls = MoodleJson.Array(content, "files").Where(f => MoodleJson.String(f, "filename") is not null && MoodleJson.String(f, "fileurl") is not null)
            .GroupBy(f => MoodleJson.String(f, "filename")!).ToDictionary(g => g.Key, g => MoodleJson.String(g.First(), "fileurl")!, StringComparer.Ordinal);
        return urls.Count == 0 ? html : PluginFile().Replace(html, m => urls.TryGetValue(Uri.UnescapeDataString(m.Groups[1].Value), out var url) ? url : m.Value);
    }

    /// <summary>
    /// The entry's values as <c>mod_data_add_entry</c>'s data, or what's wrong with them (each with its <c>fieldId</c>):
    /// a field the entry can't take or given twice, a value of the wrong shape, an option the field doesn't have, a number,
    /// date or URL that isn't one, a text over <see cref="TextMaxChars"/>, a required field without a value, or nothing at
    /// all. Empty values are left out.
    /// </summary>
    public static (IReadOnlyList<DatabaseDataItem> Data, IReadOnlyList<CampusVirtualInputProblem> Problems) Data(
        IReadOnlyList<CampusVirtualDatabaseField> fields, IReadOnlyList<CampusVirtualDatabaseValueInput> values)
    {
        var data = new List<DatabaseDataItem>();
        var problems = new List<CampusVirtualInputProblem>();
        var byId = fields.ToDictionary(f => f.Id);
        var seen = new HashSet<long>();
        var given = new HashSet<long>();
        void Bad(long id, string name) => problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Answer, Name: name, FieldId: id));

        foreach (var input in values)
        {
            if (!byId.TryGetValue(input.FieldId, out var field) || !field.CanFill || !seen.Add(input.FieldId))
            {
                Bad(input.FieldId, "field");
                continue;
            }

            var several = field.Kind is CampusVirtualDatabaseFieldKind.Checkboxes or CampusVirtualDatabaseFieldKind.MultiMenu;
            if (several ? input.Value is not null : input.Values is not null)
            {
                Bad(field.Id, several ? "values" : "value");
                continue;
            }

            if (several)
            {
                var chosen = input.Values ?? [];
                if (chosen.Distinct(StringComparer.Ordinal).Count() != chosen.Count || chosen.Any(v => !field.Options.Contains(v, StringComparer.Ordinal)))
                {
                    Bad(field.Id, "values");
                    continue;
                }

                if (chosen.Count > 0)
                {
                    data.Add(new DatabaseDataItem(field.Id, null, JsonSerializer.Serialize(field.Options.Where(o => chosen.Contains(o, StringComparer.Ordinal)))));
                    given.Add(field.Id);
                }

                continue;
            }

            var value = input.Value?.Trim() ?? "";
            if (value.Length == 0)
            {
                continue;
            }

            switch (field.Kind)
            {
                case CampusVirtualDatabaseFieldKind.Text or CampusVirtualDatabaseFieldKind.TextArea:
                    if (value.EnumerateRunes().Count() > TextMaxChars)
                    {
                        problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "value", Max: TextMaxChars, FieldId: field.Id));
                        continue;
                    }

                    if (field.Kind == CampusVirtualDatabaseFieldKind.Text)
                    {
                        data.Add(new DatabaseDataItem(field.Id, null, JsonSerializer.Serialize(value)));
                    }
                    else
                    {
                        // The student's plain text as the HTML Moodle's editor stores, with its format, and no draft files.
                        data.Add(new DatabaseDataItem(field.Id, "", JsonSerializer.Serialize(MoodleText.TextToHtml(value))));
                        data.Add(new DatabaseDataItem(field.Id, "content1", JsonSerializer.Serialize(HtmlFormat)));
                        data.Add(new DatabaseDataItem(field.Id, "itemid", "0"));
                    }

                    break;
                case CampusVirtualDatabaseFieldKind.Number:
                    if (!Decimal().IsMatch(value))
                    {
                        Bad(field.Id, "value");
                        continue;
                    }

                    data.Add(new DatabaseDataItem(field.Id, null, JsonSerializer.Serialize(value.Replace(',', '.'))));
                    break;
                case CampusVirtualDatabaseFieldKind.Date:
                    if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                        || date.Year is < FirstYear or > LastYear)
                    {
                        Bad(field.Id, "value");
                        continue;
                    }

                    data.Add(new DatabaseDataItem(field.Id, "day", JsonSerializer.Serialize(date.Day.ToString(CultureInfo.InvariantCulture))));
                    data.Add(new DatabaseDataItem(field.Id, "month", JsonSerializer.Serialize(date.Month.ToString(CultureInfo.InvariantCulture))));
                    data.Add(new DatabaseDataItem(field.Id, "year", JsonSerializer.Serialize(date.Year.ToString(CultureInfo.InvariantCulture))));
                    break;
                case CampusVirtualDatabaseFieldKind.Menu or CampusVirtualDatabaseFieldKind.RadioButtons:
                    if (!field.Options.Contains(value, StringComparer.Ordinal))
                    {
                        Bad(field.Id, "value");
                        continue;
                    }

                    data.Add(new DatabaseDataItem(field.Id, null, JsonSerializer.Serialize(value)));
                    break;
                default: // a URL
                    if (value.Length > UrlMaxChars || !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                        || url.Host.Length == 0)
                    {
                        Bad(field.Id, "value");
                        continue;
                    }

                    data.Add(new DatabaseDataItem(field.Id, null, JsonSerializer.Serialize(value)));
                    break;
            }

            given.Add(field.Id);
        }

        problems.AddRange(fields.Where(f => f.Required && f.CanFill && !given.Contains(f.Id) && problems.All(p => p.FieldId != f.Id))
            .Select(f => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Required, FieldId: f.Id)));
        if (data.Count == 0 && problems.Count == 0)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty));
        }

        return (data, problems);
    }

    [GeneratedRegex(@"^-?[0-9]{1,15}([.,][0-9]{1,15})?$")]
    private static partial Regex Decimal();

    [GeneratedRegex(@"@@PLUGINFILE@@/([^""'\s<>?#]+)")]
    private static partial Regex PluginFile();
}
