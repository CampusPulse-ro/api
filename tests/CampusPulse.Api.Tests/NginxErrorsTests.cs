using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.Tests;

/// <summary>The errors nginx answers itself (<c>deploy/pi/nginx-campuspulse-errors.conf</c>), read as a client reads them.</summary>
public sealed partial class NginxErrorsTests
{
    /// <summary>A write may have reached Campus Virtual before a 502 or a 504, never before a 413 (api#260).</summary>
    [Fact]
    public void They_are_problems_and_say_whether_a_write_may_have_been_made()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "deploy", "pi", "nginx-campuspulse-errors.conf")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("The repository's deploy folder isn't above the tests.");
        }

        var conf = File.ReadAllText(Path.Combine(folder.FullName, "deploy", "pi", "nginx-campuspulse-errors.conf"));
        var answers = Answer().Matches(conf).ToDictionary(m => int.Parse(m.Groups[1].Value), m => JsonDocument.Parse(m.Groups[2].Value).RootElement);
        Assert.Equal([413, 502, 504], answers.Keys.Order());
        // What a browser may read of them, as of the API's own errors (api#279).
        Assert.Equal(answers.Count, conf.Split("""add_header Access-Control-Expose-Headers "X-Request-Id, Retry-After, Date" always;""").Length - 1);
        foreach (var (status, body) in answers)
        {
            Assert.Equal((status, "$request_id"), (body.GetProperty("status").GetInt32(), body.GetProperty("requestId").GetString()));
            Assert.All((string[])["type", "title", "detail"], name => Assert.NotEmpty(body.GetProperty(name).GetString()!));
            Assert.Equal(status != 413, body.TryGetProperty("mayBeWritten", out var may) && may.GetBoolean());
        }
    }

    [GeneratedRegex(@"^\s*return (\d{3}) '(\{.*\})';\s*$", RegexOptions.Multiline)]
    private static partial Regex Answer();
}
