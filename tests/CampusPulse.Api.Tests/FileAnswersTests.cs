using CampusPulse.Api.CampusVirtual;

namespace CampusPulse.Api.Tests;

/// <summary>Opened by itself, a file from Campus Virtual is never a page (CampusPulse-ro/api#240).</summary>
public sealed class FileAnswersTests
{
    [Theory]
    [InlineData("application/pdf", "application/pdf", true)]
    [InlineData("image/png", "image/png", true)]
    [InlineData("IMAGE/JPEG", "image/jpeg", true)]
    [InlineData("video/mp4", "video/mp4", true)]
    [InlineData("audio/mpeg", "audio/mpeg", true)]
    [InlineData("text/plain", "text/plain", true)]
    [InlineData("text/csv", "text/csv", true)]
    [InlineData("application/json", "application/json", true)]
    // What a browser would take for a page, or run: its text.
    [InlineData("text/html", "text/plain", true)]
    [InlineData("Text/HTML; charset=utf-8", "text/plain", true)]
    [InlineData("application/xhtml+xml", "text/plain", true)]
    [InlineData("text/xml", "text/plain", true)]
    [InlineData("application/xml", "text/plain", true)]
    [InlineData("application/rss+xml", "text/plain", true)]
    [InlineData("application/vnd.wap.xhtml+xml", "text/plain", true)]
    [InlineData("application/x-javascript", "text/plain", true)]
    [InlineData("text/javascript", "text/plain", true)]
    [InlineData("text/x-something-new", "text/plain", true)]
    // An <img> draws it; by itself it is saved.
    [InlineData("image/svg+xml", "image/svg+xml", false)]
    // Everything else is saved.
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", false)]
    [InlineData("application/zip", "application/zip", false)]
    [InlineData("multipart/related", "multipart/related", false)]
    [InlineData("message/rfc822", "message/rfc822", false)]
    [InlineData("image/something-new", "image/something-new", false)]
    [InlineData("application/octet-stream", "application/octet-stream", false)]
    [InlineData("document/unknown", "application/octet-stream", false)]
    [InlineData("nonsense", "application/octet-stream", false)]
    [InlineData(null, "application/octet-stream", false)]
    public void Only_what_a_browser_shows_without_running_anything_is_shown(string? given, string type, bool inline)
    {
        Assert.Equal((type, inline), FileAnswers.For(given, null, download: false));
        Assert.Equal((type, inline), FileAnswers.For("application/octet-stream", given, download: false)); // Campus Virtual didn't say, its listing did
        Assert.False(FileAnswers.For(given, null, download: true).Inline);
    }

    [Fact]
    public void A_download_keeps_its_own_type() =>
        Assert.Equal(("text/html", false), FileAnswers.For("text/html", "text/plain", download: true));
}
