using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The <c>CampusVirtual:StaffDirectory</c> section: how the staff pages are read.</summary>
public sealed class StaffDirectoryOptions
{
    public const string Section = "CampusVirtual:StaffDirectory";

    public bool Enabled { get; set; } = true;

    /// <summary>A source is read again once its rows are this old.</summary>
    public int RefreshDays { get; set; } = 7;

    /// <summary>The pause between two pages of one site: a few pages a week, one at a time.</summary>
    public int PageDelaySeconds { get; set; } = 5;

    /// <summary>A read that finds fewer people than this, or under half of what is stored, is taken for a changed or broken
    /// page: the stored rows stay.</summary>
    public int MinEntries { get; set; } = 10;
}

/// <summary>A person read from a staff page.</summary>
public sealed record StaffListing(string Name, string Email, string PageUrl);

/// <summary>A department's public staff page set.</summary>
public sealed record StaffSource(string Id, string Name, Uri IndexUrl);

/// <summary>A staff page to look a teacher up on, when no address was found for them.</summary>
public sealed record ChatStaffPage(string Name, string Url);

/// <summary>Teachers' names made comparable for the staff directory: the staff pages write "Prof.dr.ing. Daniel CURIAC",
/// Campus Virtual "Daniel Curiac" or "CURIAC Daniel".</summary>
public static partial class StaffNames
{
    /// <summary>Titles and ranks the staff pages write before a name, beyond <see cref="Titles"/>.</summary>
    private static readonly HashSet<string> RankWords = new(StringComparer.Ordinal)
    {
        "profesor", "professor", "emeritus", "emerit", "conferentiar", "lector", "lecturer", "asistent", "assistant", "assoc", "associate",
        "eng", "habil", "math", "fiz", "arh", "sef", "lucrari", "senior", "researcher", "cercetator",
    };

    /// <summary>The name's words without diacritics, titles, initials or case, in alphabetical order: two names match only
    /// when they have exactly the same words.</summary>
    public static string Key(string name) =>
        string.Join(' ', NameToken().Matches(CourseNames.Fold(WebUtility.HtmlDecode(name))).Select(m => m.Value)
            .Where(w => w.Length > 1 && !Titles.Contains(w) && !RankWords.Contains(w)).Order(StringComparer.Ordinal));
}

/// <summary>
/// Reads the AC faculty's two public staff pages (CampusPulse-ro/api#86): the Computer and Information Technology
/// department's (<c>cs.upt.ro/people/academic-staff</c>, paged, addresses written <c>first.last (at) cs.upt.ro</c>) and
/// the Automation and Applied Informatics department's (<c>www.aut.upt.ro/cadre_titulare.php</c>, <c>mailto:</c> links).
/// robots.txt allows both (checked 2026-12-07). Only UPT addresses are kept.
/// </summary>
public static partial class StaffPages
{
    public static readonly StaffSource Cs = new("cs", "Departamentul de Calculatoare și Tehnologia Informației (cs.upt.ro)",
        new Uri("https://cs.upt.ro/people/academic-staff"));

    public static readonly StaffSource Aut = new("aut", "Departamentul de Automatică și Informatică Aplicată (aut.upt.ro)",
        new Uri("https://www.aut.upt.ro/cadre_titulare.php"));

    public static readonly IReadOnlyList<StaffSource> Sources = [Cs, Aut];

    /// <summary>At most this many pages of one site a refresh.</summary>
    public const int MaxPages = 20;

    [GeneratedRegex(@"<h3 class=""people-teaser-info"">\s*<a href=""(?<href>[^""]+)"">(?<name>[^<]+)</a>", RegexOptions.CultureInvariant)]
    private static partial Regex CsName();

    [GeneratedRegex(@"glyphicon-envelope""></span>(?:&nbsp;|\s)*(?<local>[A-Za-z0-9._%+-]+)\s*\(at\)\s*(?<domain>[A-Za-z0-9.-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CsEmail();

    [GeneratedRegex(@"[?&]page=(?<n>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex CsPage();

    [GeneratedRegex(@"<div class=""persoana"">(?<body>.*?)</div>", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex AutPerson();

    [GeneratedRegex(@"<b>(?<name>[^<]+)</b>", RegexOptions.CultureInvariant)]
    private static partial Regex AutName();

    [GeneratedRegex(@"href=""mailto:(?<email>[^""?]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex AutEmail();

    [GeneratedRegex(@"^[a-z0-9._%+-]+@([a-z0-9-]+\.)*upt\.ro$", RegexOptions.CultureInvariant)]
    private static partial Regex UptAddress();

    /// <summary>A work address at UPT, lower-cased; null for anything else (a private address is never kept).</summary>
    public static string? UptEmail(string raw)
    {
        var email = WebUtility.HtmlDecode(raw).Trim().ToLowerInvariant();
        return email.Length <= StaffDirectoryEntry.EmailMaxLength && UptAddress().IsMatch(email) ? email : null;
    }

    /// <summary>The people of one cs.upt.ro page: each teaser row's name (its profile link) and address.</summary>
    public static IReadOnlyList<StaffListing> ParseCs(string html, Uri page)
    {
        var found = new List<StaffListing>();
        var rows = html.Split("people-teaser-row");
        foreach (var row in rows.Skip(1))
        {
            if (CsName().Match(row) is not { Success: true } name || CsEmail().Match(row) is not { Success: true } address
                || UptEmail($"{address.Groups["local"].Value}@{address.Groups["domain"].Value}") is not { } email)
            {
                continue;
            }

            var profile = Uri.TryCreate(page, WebUtility.HtmlDecode(name.Groups["href"].Value), out var link) && link.Host == page.Host && link.Scheme == page.Scheme ? link : page;
            found.Add(new StaffListing(Clean(name.Groups["name"].Value), email, profile.AbsoluteUri));
        }

        return found;
    }

    /// <summary>How many pages cs.upt.ro's list has (its pager's highest <c>?page=</c>, counted from 0).</summary>
    public static int CsPageCount(string html) =>
        Math.Min(MaxPages, CsPage().Matches(html).Select(m => int.Parse(m.Groups["n"].ValueSpan, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max() + 1);

    public static Uri CsPageUrl(int page) => page == 0 ? Cs.IndexUrl : new Uri($"{Cs.IndexUrl.AbsoluteUri}?page={page}");

    /// <summary>The people of aut.upt.ro's list: each <c>persoana</c> block's bold name and <c>mailto:</c> address.</summary>
    public static IReadOnlyList<StaffListing> ParseAut(string html, Uri page)
    {
        var found = new List<StaffListing>();
        foreach (Match person in AutPerson().Matches(html))
        {
            var body = person.Groups["body"].Value;
            if (AutName().Match(body) is { Success: true } name && AutEmail().Match(body) is { Success: true } address
                && UptEmail(Uri.UnescapeDataString(address.Groups["email"].Value)) is { } email)
            {
                found.Add(new StaffListing(Clean(name.Groups["name"].Value), email, page.AbsoluteUri));
            }
        }

        return found;
    }

    private static string Clean(string text) => string.Join(' ', WebUtility.HtmlDecode(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>A teacher's address from the stored staff pages: only for an exact name match with one address.</summary>
public sealed class StaffDirectory(CampusPulseDbContext db)
{
    public async Task<StaffDirectoryEntry?> FindAsync(string fullName, CancellationToken cancellationToken)
    {
        var key = StaffNames.Key(fullName);
        if (!key.Contains(' ', StringComparison.Ordinal))
        {
            return null; // one word is no name to match on
        }

        var matches = await db.StaffDirectory.AsNoTracking().Where(e => e.NameKey == key).ToListAsync(cancellationToken);
        return matches.Select(m => m.Email).Distinct().Count() == 1 ? matches.OrderBy(m => m.Source, StringComparer.Ordinal).First() : null;
    }

    /// <summary>The pages to look a teacher up on, when no address was found.</summary>
    public static IReadOnlyList<ChatStaffPage> Pages => [.. StaffPages.Sources.Select(s => new ChatStaffPage(s.Name, s.IndexUrl.AbsoluteUri))];
}

/// <summary>The HTTP client for the staff pages (a typed client on the default proxy: on the Pi, the egress proxy, whose
/// allow-list has <c>cs.upt.ro:443</c> and <c>www.aut.upt.ro:443</c>).</summary>
public sealed class StaffPageClient(HttpClient http)
{
    public const long MaxPageBytes = 2 * 1024 * 1024;

    public async Task<string> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxPageBytes)
        {
            throw new HttpRequestException("The page is too large.");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return bytes.LongLength > MaxPageBytes ? throw new HttpRequestException("The page is too large.") : Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>
/// Keeps <c>staff_directory</c> fresh: once an hour it looks for a source older than <c>RefreshDays</c> and reads it again,
/// one page at a time (<c>PageDelaySeconds</c> apart), replacing that source's rows. A read that fails or finds too few
/// people keeps the stored rows. Logs counts only, never names or addresses.
/// </summary>
public sealed partial class StaffDirectoryRefresher(IServiceScopeFactory scopes, TimeProvider time, IOptions<StaffDirectoryOptions> options,
    CampusVirtualConfiguration configuration, ILogger<StaffDirectoryRefresher> logger) : BackgroundService
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || configuration.Keys is null)
        {
            return; // no Campus Virtual here, so no teacher cards to serve
        }

        do
        {
            try
            {
                await RefreshDueAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, "all", e.GetType().Name);
            }
        }
        while (await WaitAsync(stoppingToken));
    }

    private async Task<bool> WaitAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(CheckInterval, time, stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Reads again every source whose rows are older than <c>RefreshDays</c> (or that has none); returns the
    /// sources refreshed.</summary>
    public async Task<IReadOnlyList<string>> RefreshDueAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var refreshed = new List<string>();
        foreach (var source in StaffPages.Sources)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
            var newest = await db.StaffDirectory.Where(e => e.Source == source.Id).MaxAsync(e => (DateTimeOffset?)e.FetchedAt, cancellationToken);
            if (newest is { } at && time.GetUtcNow() - at < TimeSpan.FromDays(settings.RefreshDays))
            {
                continue;
            }

            if (await RefreshAsync(scope.ServiceProvider, db, source, cancellationToken))
            {
                refreshed.Add(source.Id);
            }
        }

        return refreshed;
    }

    private async Task<bool> RefreshAsync(IServiceProvider services, CampusPulseDbContext db, StaffSource source, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var client = services.GetRequiredService<StaffPageClient>();
        var listings = new List<StaffListing>();
        try
        {
            if (source == StaffPages.Cs)
            {
                var first = await client.GetAsync(StaffPages.CsPageUrl(0), cancellationToken);
                listings.AddRange(StaffPages.ParseCs(first, StaffPages.CsPageUrl(0)));
                for (var page = 1; page < StaffPages.CsPageCount(first); page++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(settings.PageDelaySeconds), time, cancellationToken);
                    listings.AddRange(StaffPages.ParseCs(await client.GetAsync(StaffPages.CsPageUrl(page), cancellationToken), StaffPages.CsPageUrl(page)));
                }
            }
            else
            {
                listings.AddRange(StaffPages.ParseAut(await client.GetAsync(source.IndexUrl, cancellationToken), source.IndexUrl));
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, source.Id, e.GetType().Name);
            return false;
        }

        var people = listings.DistinctBy(l => (l.Name, l.Email)).ToList();
        var stored = await db.StaffDirectory.CountAsync(e => e.Source == source.Id, cancellationToken);
        if (people.Count < settings.MinEntries || people.Count * 2 < stored)
        {
            LogTooFew(logger, source.Id, people.Count, stored);
            return false;
        }

        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.StaffDirectory.Where(e => e.Source == source.Id).ExecuteDeleteAsync(cancellationToken);
        db.StaffDirectory.AddRange(people.Select(p => new StaffDirectoryEntry(source.Id, p.Name, StaffNames.Key(p.Name), p.Email,
            p.PageUrl.Length <= StaffDirectoryEntry.PageUrlMaxLength ? p.PageUrl : source.IndexUrl.AbsoluteUri, now)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogRefreshed(logger, source.Id, people.Count);
        return true;
    }

    [LoggerMessage(EventId = 880, Level = LogLevel.Information, Message = "Staff directory {Source}: {Count} people read")]
    private static partial void LogRefreshed(ILogger logger, string source, int count);

    [LoggerMessage(EventId = 881, Level = LogLevel.Warning, Message = "Staff directory {Source}: {Count} people read, {Stored} stored; kept the stored ones")]
    private static partial void LogTooFew(ILogger logger, string source, int count, int stored);

    [LoggerMessage(EventId = 882, Level = LogLevel.Warning, Message = "Staff directory {Source} couldn't be read: {Reason}")]
    private static partial void LogFailed(ILogger logger, string source, string reason);
}
