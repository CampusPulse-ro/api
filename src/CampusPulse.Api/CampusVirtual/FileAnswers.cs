using System.Net.Http.Headers;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// How a file from Campus Virtual goes out, so that opened by itself it is never a page of ours (api#240): a teacher or a student
/// made it, and it can be anything. Only what a browser shows without running anything in it is shown (<c>inline</c>); a web page,
/// code or XML as plain text; the rest is saved (<c>attachment</c>). A download is always saved, with its own type.
/// Every answer has <c>nosniff</c>, so the type here is what a browser goes by.
/// </summary>
public static class FileAnswers
{
    public const string Unknown = "application/octet-stream";
    public const string Pdf = "application/pdf";
    private const string PlainText = "text/plain";

    /// <summary>Shown with their own type: pictures, PDF, and text that a browser shows as text (sound and film too, below).</summary>
    private static readonly HashSet<string> Shown = new(StringComparer.Ordinal)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/bmp", "image/x-icon", "image/vnd.microsoft.icon", Pdf, PlainText,
        "text/csv", "text/markdown", "application/json",
    };

    /// <param name="given">The type Campus Virtual answered with.</param>
    /// <param name="listed">The type its listing gave.</param>
    /// <param name="download">Asked for as a download.</param>
    public static (string Type, bool Inline) For(string? given, string? listed, bool download)
    {
        var type = Known(given) ?? Known(listed) ?? Unknown;
        if (download)
        {
            return (type, false);
        }

        if (Shown.Contains(type) || type.StartsWith("audio/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal))
        {
            return (type, true);
        }

        // Its own type, or an <img> doesn't draw it (there its scripts never run); opened by itself it is saved.
        if (type == "image/svg+xml")
        {
            return (type, false);
        }

        return IsWritten(type) ? (PlainText, true) : (type, false);
    }

    /// <summary>A type as <c>type/subtype</c> in lower case; null for none, one that says nothing, or something else.</summary>
    private static string? Known(string? type) =>
        MediaTypeHeaderValue.TryParse(type, out var parsed) && parsed.MediaType?.ToLowerInvariant() is { } media and not (Unknown or "document/unknown") ? media : null;

    private static bool IsWritten(string type) => type.StartsWith("text/", StringComparison.Ordinal) || type.EndsWith("+xml", StringComparison.Ordinal)
        || type.EndsWith("/xml", StringComparison.Ordinal)
        || type.Contains("html", StringComparison.Ordinal) || type.Contains("javascript", StringComparison.Ordinal) || type.Contains("ecmascript", StringComparison.Ordinal);
}
