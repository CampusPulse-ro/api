using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The <c>CampusVirtual</c> configuration section (CampusPulse-ro/api#86).</summary>
public sealed class CampusVirtualOptions
{
    public const string Section = "CampusVirtual";

    /// <summary>The Moodle site: UPT's Campus Virtual. The throwaway test Moodle in local checks.</summary>
    public string BaseUrl { get; set; } = "https://cv.upt.ro";

    /// <summary>The key file tokens are encrypted with (<see cref="CampusVirtualKeyRing"/>). Unset: Campus Virtual is off
    /// (503), except in Development, where each start makes a key up.</summary>
    public string? KeyFile { get; set; }

    /// <summary>How long a token lives on the site (Moodle's "User created token duration": UPT keeps the default, 12
    /// weeks, measured 2026-11-30). Only used to tell the latest a stored token can expire.</summary>
    public int TokenLifetimeDays { get; set; } = 84;

    /// <summary>One web service call's timeout.</summary>
    public int CallTimeoutSeconds { get; set; } = 20;

    /// <summary>A submission with files: the request's timeout, and each upload's.</summary>
    public int UploadTimeoutSeconds { get; set; } = 300;

    /// <summary>The largest submission request (its files and fields together). UPT's own limit is 100 MB a file.</summary>
    public long MaxSubmissionBytes { get; set; } = 105 * 1024 * 1024;

    /// <summary>The most connections this process opens to Campus Virtual at once for calls and uploads; more wait for one. On
    /// the Pi each is a tunnel through the egress proxy that stage and prod share (its <c>MaxClients</c>,
    /// deploy/pi/tinyproxy.conf, is sized for both), so one environment's uploads can't take every tunnel.</summary>
    public int MaxConnections { get; set; } = 16;

    /// <summary>The same for downloads, on connections of their own.</summary>
    public int MaxDownloadConnections { get; set; } = 16;

    /// <summary>The most calls this process makes to Campus Virtual a second, every student's together (web service
    /// calls, uploads, file fetches): UPT's server isn't ours to load. Calls past it wait their turn
    /// (<see cref="CampusVirtualTurns"/>).</summary>
    public int MaxCallsPerSecond { get; set; } = 8;

    /// <summary>How many of one student's requests run at once, by kind (<see cref="CampusVirtualPlaces"/>).</summary>
    public int MaxReadsPerStudent { get; set; } = 4;

    public int MaxActionsPerStudent { get; set; } = 4;

    public int MaxDownloadsPerStudent { get; set; } = 3;

    /// <summary>How long a whole download may take, and how long it may stand still (nothing from Campus Virtual, or nothing taken
    /// by the client).</summary>
    public int DownloadTimeoutSeconds { get; set; } = 1800;

    public int DownloadIdleSeconds { get; set; } = 60;

    /// <summary>How long a file link (<see cref="CampusVirtualFileLinks"/>) works, in minutes (1 to 60).</summary>
    public int FileLinkMinutes { get; set; } = 10;
}

/// <summary>Whether Campus Virtual can be used here: a key ring when configured (<see cref="Keys"/>), and whether it is
/// one made up for this process (Development).</summary>
public sealed record CampusVirtualConfiguration(CampusVirtualKeyRing? Keys, bool Ephemeral);

public static partial class CampusVirtualSetup
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9.\-]+:[0-9]{1,5}$")]
    private static partial System.Text.RegularExpressions.Regex EndpointShape();

    public const string UploadTimeoutPolicy = "campus-virtual-upload";
    public const string DownloadTimeoutPolicy = "campus-virtual-download";

    /// <summary>
    /// Campus Virtual through the API (CampusPulse-ro/api#86): the key ring (read now, so a bad key file fails the start),
    /// the Moodle client (a typed HttpClient on the default proxy, like the other outside services: on the Pi, the egress
    /// proxy, whose allow-list has <c>cv.upt.ro:443</c>), and the connections.
    /// </summary>
    public static CampusVirtualConfiguration AddCampusPulseCampusVirtual(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(CampusVirtualOptions.Section);
        var settings = section.Get<CampusVirtualOptions>() ?? new CampusVirtualOptions();
        if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUrl) || baseUrl.Scheme is not ("https" or "http")
            || settings.TokenLifetimeDays < 1 || settings.CallTimeoutSeconds < 1 || settings.UploadTimeoutSeconds < 1
            || settings.MaxSubmissionBytes < 1 || settings.MaxConnections < 1 || settings.MaxDownloadConnections < 1 || settings.MaxCallsPerSecond < 1
            || settings.MaxReadsPerStudent < 1 || settings.MaxActionsPerStudent < 1 || settings.MaxDownloadsPerStudent < 1
            || settings.DownloadTimeoutSeconds < 1 || settings.DownloadIdleSeconds < 1
            || settings.FileLinkMinutes is < 1 or > 60)
        {
            throw new InvalidOperationException("CampusVirtual__BaseUrl must be an http(s) URL, CampusVirtual__TokenLifetimeDays, "
                + "__CallTimeoutSeconds, __UploadTimeoutSeconds, __DownloadTimeoutSeconds, __DownloadIdleSeconds, __MaxSubmissionBytes, "
                + "__MaxConnections, __MaxDownloadConnections, __MaxCallsPerSecond, __MaxReadsPerStudent, __MaxActionsPerStudent and "
                + "__MaxDownloadsPerStudent at least 1, and __FileLinkMinutes 1 to 60.");
        }

        CampusVirtualConfiguration configuration;
        if (!string.IsNullOrWhiteSpace(settings.KeyFile))
        {
            configuration = new CampusVirtualConfiguration(CampusVirtualKeyRing.Load(settings.KeyFile.Trim()), Ephemeral: false);
        }
        else
        {
            configuration = builder.Environment.IsDevelopment()
                ? new CampusVirtualConfiguration(CampusVirtualKeyRing.Ephemeral(), Ephemeral: true)
                : new CampusVirtualConfiguration(null, Ephemeral: false);
        }

        builder.Services.AddSingleton(configuration);
        builder.Services.Configure<CampusVirtualOptions>(section);
        static void Client(IServiceProvider provider, HttpClient client)
        {
            var options = provider.GetRequiredService<IOptions<CampusVirtualOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            // Each call has its own timeout (CallTimeoutSeconds, UploadTimeoutSeconds, DownloadTimeoutSeconds).
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CampusPulse", "1.0"));
        }

        // UseProxy with no Proxy of its own: HttpClient.DefaultProxy (HTTPS_PROXY), as the other clients.
        // No request logging of their own: a file's URL carries the token in its query string (Moodle wants it there), and
        // the client factory's handlers would log request URIs. The usage log (MoodleClient) is what is logged.
        builder.Services.AddHttpClient<MoodleClient>(Client)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { MaxConnectionsPerServer = settings.MaxConnections })
            .RemoveAllLoggers();
        builder.Services.AddHttpClient(MoodleClient.Downloads, Client)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { MaxConnectionsPerServer = settings.MaxDownloadConnections })
            .RemoveAllLoggers();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(new CampusVirtualTurns(settings.MaxCallsPerSecond));
        builder.Services.AddSingleton<CampusVirtualPlaces>();
        builder.Services.AddSingleton<CampusVirtualRelease>();
        builder.Services.AddScoped<CampusVirtualConnections>();
        builder.Services.AddScoped<CampusVirtualFiles>();
        builder.Services.AddScoped<CampusVirtualCourses>();
        builder.Services.AddSingleton<CampusVirtualFileLinks>();
        builder.Services.AddScoped<CampusVirtualForums>();
        builder.Services.AddScoped<CampusVirtualChoices>();
        builder.Services.AddScoped<CampusVirtualQuizzes>();
        builder.Services.AddScoped<CampusVirtualQuestionnaires>();
        builder.Services.AddScoped<CampusVirtualAttendance>();
        builder.Services.AddScoped<CampusVirtualFeedbacks>();
        builder.Services.AddScoped<CampusVirtualDatabases>();
        builder.Services.AddScoped<CampusVirtualQuizPasswords>();
        builder.Services.AddScoped<CampusVirtualQuizAttempts>();
        builder.Services.AddScoped<CampusVirtualAssignmentExtensions>();
        builder.Services.AddScoped<CampusVirtualDeadlinesLeftOut>();
        // Secure-window quizzes in the app by default, "open book" off (CampusVirtual__SecureWindowQuizzes, __QuizOpenBook).
        builder.Services.AddOptions<CampusVirtualQuizPolicy>().Bind(builder.Configuration.GetSection(CampusVirtualOptions.Section))
            .Validate(o => Enum.IsDefined(o.SecureWindowQuizzes), "CampusVirtual:SecureWindowQuizzes must be InApp or CampusVirtual.")
            .ValidateOnStart();
        builder.Services.AddScoped<CampusVirtualWatches>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<CampusVirtualKept>();
        builder.Services.AddScoped<CampusVirtualCourseLists>();
        builder.Services.AddSingleton<SubmissionLocks>();
        // The office-file converter (DocumentConverterOptions): off unless its endpoint and cache are set.
        builder.Services.AddOptions<DocumentConverterOptions>().Bind(builder.Configuration.GetSection(DocumentConverterOptions.Section))
            .Validate(o => o.CacheMaxBytes >= 1 && o.MaxSourceBytes >= 1 && o.TimeoutSeconds >= 10 && o.UploadHours >= 1
                && o.MaxPendingPerStudent >= 1 && o.MaxUploadsPerStudent >= 1 && o.UploadsMaxBytes >= 1
                && (string.IsNullOrWhiteSpace(o.Endpoint) || EndpointShape().IsMatch(o.Endpoint)),
                "Converter:Endpoint must be host:port; CacheMaxBytes, MaxSourceBytes, UploadHours, MaxPendingPerStudent, "
                + "MaxUploadsPerStudent and UploadsMaxBytes at least 1, TimeoutSeconds at least 10.")
            .ValidateOnStart();
        builder.Services.AddSingleton<IDocumentConverter, TcpDocumentConverter>();
        builder.Services.AddSingleton<DocumentConversionWorker>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<DocumentConversionWorker>());
        builder.Services.AddScoped<DocumentConversions>();
        builder.Services.AddScoped<CampusVirtualChat>();
        builder.Services.AddScoped<Notifier>();
        builder.Services.AddScoped<CampusVirtualPolling>();
        builder.Services.AddScoped<CampusVirtualAccessNotices>();
        builder.Services.AddOptions<CampusVirtualPollerOptions>().Bind(builder.Configuration.GetSection(CampusVirtualPollerOptions.Section))
            .Validate(o => o.TickSeconds >= 1 && o.ActiveMinutes >= 1 && o.MessagesActiveSeconds >= 1 && o.MessagesIdleMinutes >= 1
                && o.PopupsActiveMinutes >= 1 && o.PopupsIdleMinutes >= 1 && o.AnnouncementsActiveMinutes >= 1 && o.AnnouncementsIdleMinutes >= 1
                && o.GradesActiveMinutes >= 1 && o.GradesIdleMinutes >= 1 && o.CountsHours >= 1 && o.MaxStudentsPerTick >= 1
                && o.StudentsAtOnce >= 1 && o.WatchTickSeconds >= 1 && o.MaxWatchesPerTick >= 1,
                "Every CampusVirtual:Poller interval, MaxStudentsPerTick, MaxWatchesPerTick and StudentsAtOnce must be at least 1.")
            .ValidateOnStart();
        builder.Services.AddSingleton<CampusVirtualPoller>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<CampusVirtualPoller>());
        builder.Services.AddOptions<StaffDirectoryOptions>().Bind(builder.Configuration.GetSection(StaffDirectoryOptions.Section))
            .Validate(o => o.RefreshDays >= 1 && o.PageDelaySeconds >= 0 && o.MinEntries >= 1,
                "CampusVirtual:StaffDirectory:RefreshDays and MinEntries must be at least 1, PageDelaySeconds at least 0.")
            .ValidateOnStart();
        builder.Services.AddHttpClient<StaffPageClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CampusPulse", "1.0"));
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(staff directory; +https://github.com/CampusPulse-ro/api)"));
        });
        builder.Services.AddScoped<StaffDirectory>();
        builder.Services.AddSingleton<StaffDirectoryRefresher>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<StaffDirectoryRefresher>());
        builder.Services.AddRequestTimeouts(options => options
            .AddPolicy(UploadTimeoutPolicy, Http.RequestLimits.TimeoutPolicy(TimeSpan.FromSeconds(settings.UploadTimeoutSeconds)))
            .AddPolicy(DownloadTimeoutPolicy, Http.RequestLimits.TimeoutPolicy(TimeSpan.FromSeconds(settings.DownloadTimeoutSeconds))));
        return configuration;
    }
}
