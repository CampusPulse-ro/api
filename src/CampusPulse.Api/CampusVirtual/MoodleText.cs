using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Moodle's text as the apps show it, ported from mobile's <c>assign.ts</c> and <c>activities.ts</c>
/// (CampusPulse-ro/api#86), with the same rules.</summary>
public static partial class MoodleText
{
    /// <summary>A Moodle string or warning (HTML, sometimes escaped twice) as plain text on one line (mobile's
    /// <c>moodleText</c>).</summary>
    public static string Plain(string value)
    {
        var text = value;
        for (var i = 0; i < 2 && EscapedEntity().IsMatch(text); i++)
        {
            text = DecodeEntities(text);
        }

        return Spaces().Replace(Tag().Replace(text, ""), " ").Trim();
    }

    /// <summary>Formatted text (a name, a course) as plain text: tags dropped, every HTML entity decoded (mobile's
    /// <c>plainText</c>).</summary>
    public static string Formatted(string text) => AnyEntity().Replace(EmptyOrTag().Replace(text, ""), match =>
    {
        var body = match.Groups[1].Value;
        if (body[0] == '#')
        {
            var hex = body.Length > 1 && body[1] is 'x' or 'X';
            var ok = hex
                ? int.TryParse(body.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
                : int.TryParse(body.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out code);
            return ok && code is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF) ? char.ConvertFromUtf32(code) : match.Value;
        }

        return body.ToLowerInvariant() switch
        {
            "amp" => "&",
            "lt" => "<",
            "gt" => ">",
            "quot" => "\"",
            "apos" => "'",
            "nbsp" => " ",
            _ => System.Net.WebUtility.HtmlDecode(match.Value), // the others by name (&ndash;, &rsquo;…); an unknown one stays
        };
    }).Trim();

    /// <summary>Moodle's HTML (an online text) as editable plain text: one line per paragraph or break (mobile's
    /// <c>htmlToText</c>).</summary>
    public static string HtmlToText(string html)
    {
        var text = Break().Replace(html, "\n");
        text = BlockEnd().Replace(text, "\n");
        text = DecodeEntities(Tag().Replace(text, ""));
        return BlankLines().Replace(text, "\n\n").Trim();
    }

    /// <summary>Plain text the student typed, as the HTML Moodle stores: escaped, one paragraph per line (mobile's
    /// <c>textToHtml</c>).</summary>
    public static string TextToHtml(string text)
    {
        var html = new StringBuilder();
        foreach (var line in LineBreak().Split(text))
        {
            if (line.Trim().Length > 0)
            {
                html.Append("<p>").Append(line.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                    .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal)).Append("</p>");
            }
        }

        return html.ToString();
    }

    /// <summary>Words as Moodle counts them (<c>count_words</c>): apostrophes and dashes join, <c>_</c> splits, 1.5 is
    /// one (mobile's <c>countWords</c>, checked against Moodle 5.2).</summary>
    public static int CountWords(string text)
    {
        var plain = WordJoiners().Replace(text.Replace('_', ' '), "");
        plain = DecimalPoint().Replace(plain, "$1$2");
        return Word().Count(plain);
    }

    /// <summary>Whether an online text shows files or media plain text can't: images pasted on the website (Moodle keeps them
    /// with the text and gives their address as <c>…/webservice/pluginfile.php/…/assignsubmission_onlinetext/…</c>; measured,
    /// never the stored <c>@@PLUGINFILE@@</c>), or any image, sound, video or frame. Changing the text from here would drop
    /// them, so it is changed on Campus Virtual only.</summary>
    public static bool HasEmbeddedFiles(string html) => html.Contains("@@PLUGINFILE@@", StringComparison.Ordinal)
        || html.Contains("/assignsubmission_onlinetext/", StringComparison.Ordinal) || Media().IsMatch(html);

    /// <summary>A submission's online text as Moodle stores it, from the one its web service gives: the addresses of the text's
    /// own files back as <c>@@PLUGINFILE@@</c>. Only those of submission <paramref name="submissionId"/>.</summary>
    public static string Stored(string html, long? submissionId) => submissionId is not { } id
        ? html
        : OwnTextFile().Replace(html, match => match.Groups["id"].Value == id.ToString(CultureInfo.InvariantCulture) ? "@@PLUGINFILE@@/" : match.Value);

    private static string DecodeEntities(string text)
    {
        text = NumericEntity().Replace(text, match =>
            long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                ? ((char)(code & 0xFFFF)).ToString() // as JavaScript's String.fromCharCode
                : "\0");
        return text.Replace("&nbsp;", " ", StringComparison.Ordinal).Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"<\s*(img|picture|video|audio|iframe|object|embed)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Media();

    [GeneratedRegex(@"https?://[^\s""'<>]*?/webservice/pluginfile\.php/\d+/assignsubmission_onlinetext/submissions_onlinetext/(?<id>\d+)/")]
    private static partial Regex OwnTextFile();

    [GeneratedRegex(@"&(lt|gt|amp|quot|#\d+);")]
    private static partial Regex EscapedEntity();

    [GeneratedRegex(@"&#(\d+);")]
    private static partial Regex NumericEntity();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex EmptyOrTag();

    [GeneratedRegex(@"&(#x[0-9a-f]+|#[0-9]+|[a-z]+);", RegexOptions.IgnoreCase)]
    private static partial Regex AnyEntity();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex Break();

    [GeneratedRegex(@"</(p|div|li|h[1-6])>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEnd();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineBreak();

    [GeneratedRegex("['\"’-]")]
    private static partial Regex WordJoiners();

    [GeneratedRegex(@"([0-9])[.,]([0-9])")]
    private static partial Regex DecimalPoint();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}

/// <summary>Reading Moodle's answers defensively: Moodle omits fields depending on the activity and the site's version,
/// and some numbers come as strings.</summary>
internal static class MoodleJson
{
    public static JsonElement? Object(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    public static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    public static long? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var n) => n,
            JsonValueKind.Number when value.TryGetDouble(out var d) && double.IsFinite(d) => (long)d,
            JsonValueKind.String when long.TryParse(value.GetString()!.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                out var s) => s,
            _ => null,
        };
    }

    /// <summary>A decimal number, as a number or as Moodle's text in either decimal separator ("0,50", "7.25"); null
    /// when absent or empty.</summary>
    public static double? Real(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var d) && double.IsFinite(d) => d,
            JsonValueKind.String => RealText(value.GetString()),
            _ => null,
        };
    }

    /// <summary>"0,50" or "7.25" (no thousands separators: Moodle writes none in marks) as a number.</summary>
    public static double? RealText(string? text) =>
        double.TryParse((text ?? "").Trim().Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
            ? d
            : null;

    /// <summary>A non-empty string, else null.</summary>
    public static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    /// <summary>True, false, or null when absent or not a boolean.</summary>
    public static bool? Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    /// <summary>Seconds since the epoch as an instant; 0 or absent is null (Moodle's "not set").</summary>
    public static DateTimeOffset? Time(JsonElement element, string name) =>
        Number(element, name) is { } seconds and > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
}
