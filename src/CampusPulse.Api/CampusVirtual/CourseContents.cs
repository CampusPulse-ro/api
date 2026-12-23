using System.Text.Json;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>When an item was first seen and last changed, by what CampusPulse kept of a course (its signature: name and
/// files), for "new since your last visit".</summary>
public sealed record CampusVirtualItemSeen(string Signature, DateTimeOffset FirstSeenAt, DateTimeOffset ChangedAt);

/// <summary>
/// Builds a course's contents (CampusPulse-ro/api#86) from <c>core_course_get_contents</c>, as the course page shows them:
/// <list type="bullet">
/// <item>hidden sections and items left out, empty sections too unless they have a summary; restricted items kept, with
/// their reason in plain text;</item>
/// <item>Moodle 5 subsections (a <c>subsection</c> item pointing at a delegated section, which comes after all the others)
/// nested at the item's place;</item>
/// <item>the course part and the lab part (moodle-audit §4): mode <c>parts</c> when a section names the course part
/// (lecture, curs…) and another a lab, seminar or project, or while a section has the student's re-tag (so a re-tag never
/// switches the grouping off, and can always be read back); then each item's part comes from the student's re-tag of its section, its own name when that clearly says another part ("Lab 1 assignment" in "Course
/// 1"), its section's name, or nothing (Other). Week-based courses (mode <c>weeks</c>) keep the teacher's order and get a
/// kind chip from item names; the rest stays as on Campus Virtual (<c>plain</c>);</item>
/// <item>files registered for the student (<see cref="CampusVirtualFiles"/>), links read, labels' HTML cleaned.</item>
/// </list>
/// </summary>
public sealed class CourseContents(Guid userId, long courseId, string siteUrl, CampusVirtualFiles files,
    IReadOnlyDictionary<long, CampusVirtualPart> retags, IReadOnlyDictionary<long, CampusVirtualItemSeen> seen, DateTimeOffset? lastVisit,
    DateTimeOffset now)
{
    private static readonly CampusVirtualPart[] PartOrder =
        [CampusVirtualPart.Info, CampusVirtualPart.Course, CampusVirtualPart.Lab, CampusVirtualPart.Seminar, CampusVirtualPart.Project,
            CampusVirtualPart.Exam, CampusVirtualPart.Other];

    private readonly Dictionary<long, CampusVirtualItemSeen> _seenNow = [];

    /// <summary>What was seen in this build, to keep for the next one.</summary>
    public IReadOnlyDictionary<long, CampusVirtualItemSeen> Seen => _seenNow;

    public CampusVirtualContents Build(JsonElement body)
    {
        var all = body.ValueKind == JsonValueKind.Array ? body.EnumerateArray().ToList() : [];
        var delegated = all.Where(s => MoodleJson.String(s, "component") == "mod_subsection")
            .Where(s => MoodleJson.Number(s, "id") is not null).ToDictionary(s => MoodleJson.Number(s, "id")!.Value);
        var normal = all.Where(s => MoodleJson.String(s, "component") is null && MoodleJson.Bool(s, "uservisible") != false).ToList();

        var numbered = normal.Where(s => (MoodleJson.Number(s, "section") ?? 0) > 0).ToList();
        var named = numbered.Select(s => CourseNames.PartOfSection(MoodleJson.String(s, "name") ?? "")).OfType<CampusVirtualPart>().ToHashSet();
        var grouped = named.Contains(CampusVirtualPart.Course)
            && named.Overlaps([CampusVirtualPart.Lab, CampusVirtualPart.Seminar, CampusVirtualPart.Project]);
        var retagged = all.Any(s => MoodleJson.Bool(s, "uservisible") != false && SectionPart(s).Source == CampusVirtualPartSource.Student);
        var mode = grouped || retagged
                ? CampusVirtualContentsMode.Parts
                : numbered.Count(s => CourseNames.IsWeek(MoodleJson.String(s, "name") ?? "")) is var weeks and >= 2 && weeks * 2 >= numbered.Count
                    ? CampusVirtualContentsMode.Weeks
                    : CampusVirtualContentsMode.Plain;

        var sections = new List<CampusVirtualSection>();
        foreach (var raw in normal)
        {
            if (BuildSection(raw, mode, delegated, parent: null) is { } section)
            {
                sections.Add(section);
            }
        }

        IReadOnlyList<CampusVirtualPartCount> parts = [];
        if (mode == CampusVirtualContentsMode.Parts)
        {
            var counts = Leaves(sections).GroupBy(i => i.Part ?? CampusVirtualPart.Other).ToDictionary(g => g.Key, g => g.Count());
            parts = [.. PartOrder.Where(counts.ContainsKey).Select(p => new CampusVirtualPartCount(p, counts[p]))];
        }

        return new CampusVirtualContents(courseId, mode, parts, sections, now);
    }

    /// <summary>Every item that is not a subsection, nested ones included.</summary>
    public static IEnumerable<CampusVirtualItem> Leaves(IEnumerable<CampusVirtualSection> sections) =>
        sections.SelectMany(s => s.Items).SelectMany(i => i.Subsection is { } sub ? Leaves([sub]) : [i]);

    private (CampusVirtualPart? Part, CampusVirtualPartSource? Source) SectionPart(JsonElement raw)
    {
        var id = MoodleJson.Number(raw, "id") ?? 0;
        if ((MoodleJson.Number(raw, "section") ?? 0) == 0 && MoodleJson.String(raw, "component") is null)
        {
            return (CampusVirtualPart.Info, CampusVirtualPartSource.Section);
        }

        if (retags.TryGetValue(id, out var retag))
        {
            return (retag, CampusVirtualPartSource.Student);
        }

        return CourseNames.PartOfSection(MoodleJson.String(raw, "name") ?? "") is { } part
            ? (part, CampusVirtualPartSource.Section)
            : (null, null);
    }

    private CampusVirtualSection? BuildSection(JsonElement raw, CampusVirtualContentsMode mode, IReadOnlyDictionary<long, JsonElement> delegated,
        (CampusVirtualPart? Part, CampusVirtualPartSource? Source)? parent)
    {
        if (MoodleJson.Bool(raw, "uservisible") == false)
        {
            return null;
        }

        var id = MoodleJson.Number(raw, "id") ?? 0;
        var name = MoodleText.Formatted(MoodleJson.String(raw, "name") ?? "");
        var own = SectionPart(raw);
        var (part, source) = own.Part is null && parent is { } inherited ? inherited : own;
        var items = new List<CampusVirtualItem>();
        foreach (var module in MoodleJson.Array(raw, "modules"))
        {
            if (BuildItem(module, mode, name, part, source, delegated) is { } item)
            {
                items.Add(item);
            }
        }

        var summary = files.CleanHtml(userId, courseId, MoodleJson.String(raw, "summary"));
        if (items.Count == 0 && summary.Length == 0)
        {
            return null;
        }

        return new CampusVirtualSection(id, (int)(MoodleJson.Number(raw, "section") ?? 0), name, summary,
            mode == CampusVirtualContentsMode.Parts ? part ?? CampusVirtualPart.Other : null,
            mode == CampusVirtualContentsMode.Parts ? source ?? CampusVirtualPartSource.None : null,
            source == CampusVirtualPartSource.Student && own.Source == CampusVirtualPartSource.Student, items.Any(i => i.IsNew), items);
    }

    private CampusVirtualItem? BuildItem(JsonElement m, CampusVirtualContentsMode mode, string sectionName, CampusVirtualPart? sectionPart,
        CampusVirtualPartSource? sectionSource, IReadOnlyDictionary<long, JsonElement> delegated)
    {
        if (MoodleJson.Number(m, "id") is not { } cmid)
        {
            return null;
        }

        var visible = MoodleJson.Bool(m, "uservisible") != false;
        var restriction = MoodleJson.String(m, "availabilityinfo") is { } info ? MoodleText.Plain(info) : null;
        if (!visible && restriction is null)
        {
            return null; // hidden, not merely restricted
        }

        var modName = MoodleJson.String(m, "modname") ?? "";
        var name = MoodleText.Formatted(MoodleJson.String(m, "name") ?? "");

        var fileRefs = new List<CampusVirtualFileRef>();
        CampusVirtualLink? link = null;
        long newestFile = 0;
        foreach (var content in MoodleJson.Array(m, "contents"))
        {
            var url = MoodleJson.String(content, "fileurl");
            if (url is null)
            {
                continue;
            }

            if (MoodleJson.String(content, "type") == "url")
            {
                link ??= Links.Of(url);
                continue;
            }

            var modified = MoodleJson.Number(content, "timemodified") ?? 0;
            newestFile = Math.Max(newestFile, modified);
            if (files.Register(userId, courseId, url, PathName(content), MoodleJson.String(content, "mimetype"),
                    MoodleJson.Number(content, "filesize"), MoodleJson.Time(content, "timemodified")) is { } file)
            {
                fileRefs.Add(file);
            }
        }

        CampusVirtualSection? subsection = null;
        if (modName == "subsection" && SubsectionId(m) is { } sectionId && delegated.TryGetValue(sectionId, out var nested))
        {
            subsection = BuildSection(nested, mode, delegated, (sectionPart, sectionSource));
            if (subsection is null)
            {
                return null;
            }
        }

        // Its part: the student's re-tag of its section, its own name when it says another part, its section's, or none.
        CampusVirtualPart? part = null;
        CampusVirtualPartSource? partSource = null;
        string? movedFrom = null;
        if (mode == CampusVirtualContentsMode.Parts)
        {
            var itemPart = subsection is null ? CourseNames.PartOfItem(name) : subsection.Part;
            if (sectionSource is CampusVirtualPartSource.Student || sectionPart is CampusVirtualPart.Info)
            {
                (part, partSource) = (sectionPart, sectionSource);
            }
            else if (itemPart is { } own && own != CampusVirtualPart.Other && own != sectionPart)
            {
                (part, partSource) = (own, CampusVirtualPartSource.Item);
                movedFrom = sectionPart is null ? null : sectionName;
            }
            else
            {
                (part, partSource) = sectionPart is { } fromSection
                    ? (fromSection, sectionSource ?? CampusVirtualPartSource.Section)
                    : (CampusVirtualPart.Other, CampusVirtualPartSource.None);
            }
        }

        CampusVirtualPart? chip = null;
        if (mode == CampusVirtualContentsMode.Weeks)
        {
            chip = CourseNames.PartOfItem(name) ?? CourseNames.PartOfSection(sectionName);
        }

        var signature = $"{name}|{newestFile}|{fileRefs.Count}";
        var before = seen.GetValueOrDefault(cmid);
        var record = before is null ? new CampusVirtualItemSeen(signature, now, now)
            : before.Signature == signature ? before
            : before with { Signature = signature, ChangedAt = now };
        _seenNow[cmid] = record;
        // New: added or changed since the last visit, but only once CampusPulse knew the course before (a first look
        // marks nothing).
        var isNew = lastVisit is { } visit && seen.Count > 0 && record.ChangedAt > visit;

        bool? done = null;
        if ((MoodleJson.Number(m, "completion") ?? 0) > 0 && MoodleJson.Object(m, "completiondata") is { } completion)
        {
            done = (MoodleJson.Number(completion, "state") ?? 0) >= 1;
        }

        var dates = MoodleJson.Array(m, "dates").Select(d => MoodleJson.Time(d, "timestamp") is { } at
                ? new CampusVirtualItemDate(MoodleText.Plain(MoodleJson.String(d, "label") ?? ""), at, MoodleJson.String(d, "dataid"))
                : null)
            .OfType<CampusVirtualItemDate>().ToList();

        return new CampusVirtualItem(cmid, modName, name, part, partSource, movedFrom, chip, visible, visible ? null : restriction,
            isNew || subsection?.IsNew == true, done, dates, fileRefs, link,
            modName == "label" ? files.CleanHtml(userId, courseId, MoodleJson.String(m, "description")) : null, subsection,
            $"{siteUrl}/mod/{modName}/view.php?id={cmid}");
    }

    /// <summary>A file's name within its activity, with its folder path when it has one ("/week1/notes.pdf" →
    /// "week1/notes.pdf").</summary>
    private static string? PathName(JsonElement content)
    {
        var name = MoodleJson.String(content, "filename");
        var path = MoodleJson.String(content, "filepath") ?? "/";
        return name is null ? null : (path.Trim('/') is { Length: > 0 } folder ? $"{folder}/{name}" : name);
    }

    private static long? SubsectionId(JsonElement module)
    {
        if (MoodleJson.String(module, "customdata") is not { } custom)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(custom);
            return MoodleJson.Number(document.RootElement, "sectionid");
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Reading a link item's address: its domain, the service behind it, and YouTube's embed address.</summary>
public static class Links
{
    /// <summary>Null when it isn't a web page's address: the item goes out with its name only.</summary>
    public static CampusVirtualLink? Of(string url)
    {
        if (WebAddress.Parse(url) is not { } uri)
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var service = host switch
        {
            _ when host.EndsWith("youtube.com", StringComparison.Ordinal) || host == "youtu.be" => "youtube",
            _ when host.EndsWith("-my.sharepoint.com", StringComparison.Ordinal) || host == "onedrive.live.com" || host == "1drv.ms" => "onedrive",
            _ when host.EndsWith("sharepoint.com", StringComparison.Ordinal) => "sharepoint",
            _ when host.EndsWith("teams.microsoft.com", StringComparison.Ordinal) => "teams",
            _ when host.EndsWith("docs.google.com", StringComparison.Ordinal) || host.EndsWith("drive.google.com", StringComparison.Ordinal) => "google",
            _ when host.EndsWith("dropbox.com", StringComparison.Ordinal) => "dropbox",
            _ when host.EndsWith("zoom.us", StringComparison.Ordinal) => "zoom",
            _ => null,
        };
        return new CampusVirtualLink(uri.ToString(), host, service, service == "youtube" ? YouTubeEmbed(uri) : null);
    }

    private static string? YouTubeEmbed(Uri uri)
    {
        string? id = null;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            id = uri.AbsolutePath.Trim('/');
        }
        else if (uri.AbsolutePath.StartsWith("/embed/", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal))
        {
            id = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
        }
        else
        {
            id = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p[0] == "v" && p.Length == 2)?[1];
        }

        return id is { Length: > 0 and <= 32 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? $"https://www.youtube-nocookie.com/embed/{id}"
            : null;
    }
}
