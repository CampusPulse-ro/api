using System.Text.Json;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The Moodle release Campus Virtual runs, for the log (CampusPulse-ro/api#235): newer versions change some of the calls the
/// API makes (README, "What newer Moodle versions change for these calls"), so an update is worth a look. It is in
/// <c>core_webservice_get_site_info</c>, read when a student connects, and once a day by the poller, for all students together.
/// In memory: each start logs the release once.
/// </summary>
public sealed partial class CampusVirtualRelease(TimeProvider time, ILogger<CampusVirtualRelease> logger)
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);

    private readonly Lock _gate = new();
    private DateTimeOffset? _readAt;
    private string? _release;

    /// <summary>True when the release is to be read now; until a day later no other caller is told so.</summary>
    public bool TakeTurn()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_readAt is { } at && now - at < Every)
            {
                return false;
            }

            _readAt = now;
            return true;
        }
    }

    /// <summary>Takes an answer of <c>core_webservice_get_site_info</c>: logs its release when it is the first or another one.</summary>
    public void Seen(JsonElement siteInfo)
    {
        if (MoodleJson.String(siteInfo, "release") is not { Length: > 0 } release)
        {
            return;
        }

        string? before;
        lock (_gate)
        {
            (before, _release, _readAt) = (_release, release, time.GetUtcNow());
        }

        if (before is null)
        {
            LogRuns(logger, release);
        }
        else if (before != release)
        {
            LogUpdated(logger, release, before);
        }
    }

    [LoggerMessage(EventId = 900, Level = LogLevel.Information, Message = "Campus Virtual runs Moodle {Release}")]
    private static partial void LogRuns(ILogger logger, string release);

    [LoggerMessage(EventId = 901, Level = LogLevel.Warning,
        Message = "Campus Virtual runs Moodle {Release} now, {Before} before: look at what changed for the calls the API makes")]
    private static partial void LogUpdated(ILogger logger, string release, string before);
}
