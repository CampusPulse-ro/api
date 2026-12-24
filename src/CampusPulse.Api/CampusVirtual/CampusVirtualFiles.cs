using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Ganss.Xss;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A Campus Virtual file as the API gives it: <see cref="FileId"/> opens it through
/// <c>GET /me/campus-virtual/files/{fileId}</c>; the rest is what Campus Virtual says about it (any of it may be
/// missing).</summary>
public sealed record CampusVirtualFileRef(Guid FileId, string Name, string? MimeType, long? Size, DateTimeOffset? ModifiedAt);

/// <summary>
/// The files a student's own listings name (CampusPulse-ro/api#86). Every file URL a response would carry is registered
/// for that student (<see cref="CampusVirtualFile"/>) and replaced by an opaque id, so the file proxy serves a file only
/// to a student whose own course contents, activity or course page listed it, and only Campus Virtual's own
/// <c>/webservice/pluginfile.php</c> URLs (never another host: the token goes with the request). Registrations collected
/// while a response is built are written in one statement (<see cref="SaveAsync"/>).
/// </summary>
public sealed partial class CampusVirtualFiles(CampusPulseDbContext db, IOptions<CampusVirtualOptions> options, TimeProvider time)
{
    public const string WebServicePath = "/webservice/pluginfile.php/";
    private const string PlainPath = "/pluginfile.php/";

    private readonly Dictionary<Guid, CampusVirtualFile> _pending = [];

    /// <summary>The proxy's path for a file id (relative: clients resolve it against the API).</summary>
    public static string ProxyPath(Guid fileId) => $"/me/campus-virtual/files/{fileId}";

    public static bool IsPluginFilePath(string sitePath) => sitePath.StartsWith(WebServicePath, StringComparison.Ordinal);

    /// <summary>The site-relative path of one of Campus Virtual's own file URLs, made a web service URL (HTML carries bare
    /// <c>/pluginfile.php/</c> ones, which the token can't open) and without any token; null for anything else (another
    /// host, another kind of URL).</summary>
    public string? SitePathOf(string url)
    {
        var site = options.Value.BaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || !Uri.TryCreate(site + "/", UriKind.Absolute, out var siteUri)
            || !string.Equals(uri.Scheme, siteUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, siteUri.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != siteUri.Port)
        {
            return null;
        }

        var basePath = siteUri.AbsolutePath.TrimEnd('/');
        var path = uri.AbsolutePath;
        if (!path.StartsWith(basePath + "/", StringComparison.Ordinal))
        {
            return null;
        }

        // An address may say where it is in a roundabout way (also encoded, once or twice): that isn't one of Campus Virtual's own.
        if (Uri.UnescapeDataString(Uri.UnescapeDataString(url)).Split('/', '\\', '?').Any(part => part is "." or ".."))
        {
            return null;
        }

        path = path[basePath.Length..];
        if (path.StartsWith(PlainPath, StringComparison.Ordinal))
        {
            path = "/webservice" + path;
        }

        if (!IsPluginFilePath(path))
        {
            return null;
        }

        var query = string.Join('&', uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("token=", StringComparison.OrdinalIgnoreCase)));
        return basePath + path + (query.Length > 0 ? "?" + query : "");
    }

    /// <summary>Whether <paramref name="sitePath"/> is a course's (an activity's, a section's, a block's file), rather than one
    /// student's: a hand-in, its feedback, a quiz answer's attachment, their own area. The part of Moodle a file belongs to is the
    /// one after its context's id (<c>…/pluginfile.php/74/mod_resource/content/0/slides.pptx</c>); what isn't known is taken as a
    /// student's.</summary>
    public static bool IsCourseContent(string sitePath)
    {
        var parts = sitePath.Split('?')[0].Split("/pluginfile.php/", 2) is [_, var rest] ? rest.Split('/') : [];
        return parts.Length > 1 && (parts[1] is "course" or "coursecat" || parts[1].StartsWith("block_", StringComparison.Ordinal)
            || (parts[1].StartsWith("mod_", StringComparison.Ordinal) && parts[1] != "mod_workshop"));
    }

    /// <summary>The file id of <paramref name="sitePath"/> for <paramref name="userId"/>: the same file keeps its id, and
    /// two students never share one.</summary>
    public static Guid IdOf(Guid userId, string sitePath) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:D}\n{sitePath}")).AsSpan(0, 16));

    /// <summary>Registers a file for the student and gives its reference; null when it isn't one of Campus Virtual's own
    /// files.</summary>
    public CampusVirtualFileRef? Register(Guid userId, long? courseId, string url, string? name, string? mimeType, long? size,
        DateTimeOffset? modifiedAt)
    {
        if (SitePathOf(url) is not { } path)
        {
            return null;
        }

        var fileName = string.IsNullOrWhiteSpace(name) ? NameOf(path) : name.Trim();
        if (fileName.Length > CampusVirtualFile.FileNameMaxLength)
        {
            fileName = fileName[..CampusVirtualFile.FileNameMaxLength];
        }

        var mime = string.IsNullOrWhiteSpace(mimeType) || mimeType.Length > CampusVirtualFile.MimeTypeMaxLength ? null : mimeType;
        var id = IdOf(userId, path);
        _pending[id] = new CampusVirtualFile(id, userId, courseId, path, fileName, mime, size, modifiedAt, time.GetUtcNow());
        return new CampusVirtualFileRef(id, fileName, mime, size, modifiedAt);
    }

    /// <summary>The file name a URL ends with, decoded.</summary>
    private static string NameOf(string path)
    {
        var last = path.Split('?')[0].TrimEnd('/');
        return Uri.UnescapeDataString(last[(last.LastIndexOf('/') + 1)..]);
    }

    /// <summary>Writes what <see cref="Register"/> collected: new files added, known ones refreshed.</summary>
    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_pending.Count == 0)
        {
            return;
        }

        var files = _pending.Values.ToList();
        _pending.Clear();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO campus_virtual_files (id, user_id, course_id, url, file_name, mime_type, size, modified_at, listed_at)
            SELECT * FROM unnest(@ids, @users, @courses, @urls, @names, @mimes, @sizes, @modified, @listed)
            ON CONFLICT (id) DO UPDATE SET course_id = COALESCE(excluded.course_id, campus_virtual_files.course_id),
                file_name = excluded.file_name, mime_type = COALESCE(excluded.mime_type, campus_virtual_files.mime_type),
                size = COALESCE(excluded.size, campus_virtual_files.size),
                modified_at = COALESCE(excluded.modified_at, campus_virtual_files.modified_at), listed_at = excluded.listed_at
            """,
            [
                ArrayOf("ids", NpgsqlDbType.Uuid, files.Select(f => f.Id).ToArray()),
                ArrayOf("users", NpgsqlDbType.Uuid, files.Select(f => f.UserId).ToArray()),
                ArrayOf("courses", NpgsqlDbType.Bigint, files.Select(f => f.CourseId).ToArray()),
                ArrayOf("urls", NpgsqlDbType.Text, files.Select(f => f.Url).ToArray()),
                ArrayOf("names", NpgsqlDbType.Text, files.Select(f => f.FileName).ToArray()),
                ArrayOf("mimes", NpgsqlDbType.Text, files.Select(f => f.MimeType).ToArray()),
                ArrayOf("sizes", NpgsqlDbType.Bigint, files.Select(f => f.Size).ToArray()),
                ArrayOf("modified", NpgsqlDbType.TimestampTz, files.Select(f => f.ModifiedAt).ToArray()),
                ArrayOf("listed", NpgsqlDbType.TimestampTz, files.Select(f => f.ListedAt).ToArray()),
            ],
            cancellationToken);
    }

    private static NpgsqlParameter ArrayOf(string name, NpgsqlDbType type, object values) =>
        new(name, NpgsqlDbType.Array | type) { Value = values };

    /// <summary>The student's own file with this id, or null.</summary>
    public Task<CampusVirtualFile?> FindAsync(Guid userId, Guid fileId, CancellationToken cancellationToken) =>
        db.CampusVirtualFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.UserId == userId, cancellationToken);

    /// <summary>Which of these ids are the student's own files.</summary>
    public async Task<HashSet<Guid>> OwnAsync(Guid userId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken) =>
        [.. await db.CampusVirtualFiles.AsNoTracking().Where(f => f.UserId == userId && fileIds.Contains(f.Id)).Select(f => f.Id)
            .ToListAsync(cancellationToken)];

    private static readonly string[] FormTags = ["form", "fieldset", "legend", "button", "keygen"];
    private static readonly string[] ControlTags = ["input", "select", "option", "optgroup", "textarea", "datalist", "output"];
    private static readonly string[] FormAttributes = ["action", "method", "enctype", "accept-charset", "formaction", "form", "for", "contenteditable"];
    private static readonly string[] MapTags = ["map", "area"];
    private static readonly string[] NameAttributes = ["name", "usemap"];
    private static readonly string[] PlacingStyles = ["position", "z-index", "top", "right", "bottom", "left", "inset"];

    /// <summary>What moves a box, by itself or with an animation of the client's own.</summary>
    private static readonly string[] MovingStyles = ["transform", "perspective", "backface-visibility", "animation", "transition"];

    /// <summary>A cell over more columns than this, or an element deeper than this, is no page any more; a client would have to draw it.
    /// The deepest of 1,924 recorded texts has 18 levels.</summary>
    public const int MaxSpan = 50;

    public const int MaxDepth = 50;

    /// <summary>The rows a cell may cover: one cell beside a whole year's results is a real table.</summary>
    public const int MaxRowSpan = 1000;

    /// <summary>The elements a client gets of one text (a phone draws them all at once), then <see cref="Rest"/>. The most in a recorded text are 463
    /// (api#275).</summary>
    public const int MaxElements = 5000;

    /// <summary>Formatting tags open at once, more than any text needs (47 in a recorded one).</summary>
    public const int MaxOpenFormatting = 100;

    /// <summary>What stands where a text was cut, in both languages: the text is the same for every student.</summary>
    public const string Rest = "<p><em>The rest is on Campus Virtual. / Restul e pe Campus Virtual.</em></p>";

    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "keygen", "link", "meta", "param", "source", "track", "wbr",
    };

    /// <summary>
    /// Campus Virtual's HTML (a label, a page, a summary) as clients may show it: sanitised (no scripts, event handlers,
    /// frames, forms or <c>javascript:</c> links; the text inside a form stays), without styles that place or move a box (where it ends on the
    /// screen is the client's: a block with <c>contain: paint</c>), and every Campus Virtual file it points at (images, links) registered
    /// for the student and pointed at the file proxy instead (<c>/me/campus-virtual/files/{fileId}</c>, relative: clients
    /// fetch it from the API with their token). Other links stay as they are. <paramref name="keepGaps"/>: a quiz question's
    /// text, whose gaps the API marked (<see cref="QuizQuestionHtml.GapAttribute"/>): the marks stay. <paramref name="keepControls"/>:
    /// a finished attempt's question, whose answers Moodle shows in disabled fields and lists: those stay (outside a form they send
    /// nothing).
    /// </summary>
    public string CleanHtml(Guid userId, long? courseId, string? html, bool keepGaps = false, bool keepControls = false)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        var sanitizer = Allowing(keepGaps, keepControls);
        sanitizer.RemovingTag += (_, e) =>
        {
            if (e.Tag.LocalName is "form" or "fieldset" or "legend" or "button" or "map")
            {
                e.Tag.Replace([.. e.Tag.ChildNodes]); // a page written inside one is still the page
                e.Cancel = true;
            }
        };
        sanitizer.PostProcessDom += (_, e) => Bound(e.Document.Body, sanitizer.StyleFormatter);
        sanitizer.FilterUrl += (_, e) =>
        {
            if (Register(userId, courseId, e.OriginalUrl, null, null, null, null) is { } file)
            {
                e.SanitizedUrl = ProxyPath(file.FileId);
            }
        };
        var (written, all) = Writable(html);
        var clean = Cut(sanitizer.Sanitize(written).Trim());
        return all || clean.EndsWith(Rest, StringComparison.Ordinal) ? clean : clean + Rest;
    }

    /// <summary>What of a text is worth reading, before a parser makes elements of it: at most <see cref="MaxElements"/> tags (<c>All</c>: there were no more).
    /// A parser repeats formatting that is never closed in every paragraph after it, as browsers do; with more than <see cref="MaxOpenFormatting"/>
    /// at once a short text becomes millions of elements, so such a text loses its formatting, not its words.</summary>
    private static (string Html, bool All) Writable(string html)
    {
        var (tags, open, most) = (0, 0, 0);
        var all = true;
        for (var tag = AnyTag().Match(html); tag.Success; tag = tag.NextMatch())
        {
            var ends = tag.Groups[1].Length > 0;
            if (!ends && ++tags > MaxElements)
            {
                (html, all) = (html[..tag.Index], false);
                break;
            }

            open = !tag.Groups[2].Success ? open : ends ? Math.Max(0, open - 1) : open + 1;
            most = Math.Max(most, open);
        }

        return (most > MaxOpenFormatting ? FormattingTag().Replace(html, "") : html, all);
    }

    [GeneratedRegex(@"<(/?)(?:(a|b|big|code|em|font|i|nobr|s|small|strike|strong|tt|u)(?=[\s/>])|[a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"</?(?:a|b|big|code|em|font|i|nobr|s|small|strike|strong|tt|u)(?=[\s/>])[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FormattingTag();

    /// <summary>The first <see cref="MaxElements"/> of a text just written by the sanitizer: every tag is lower case and closed there, and every attribute in
    /// double quotes. What is open at that point is closed.</summary>
    private static string Cut(string html)
    {
        var (elements, open) = (0, new Stack<string>());
        for (var at = html.IndexOf('<', StringComparison.Ordinal); at >= 0 && at + 1 < html.Length;)
        {
            var ends = html[at + 1] == '/';
            var name = at + (ends ? 2 : 1);
            var after = name;
            while (after < html.Length && (char.IsAsciiLetterOrDigit(html[after]) || html[after] == '-'))
            {
                after++;
            }

            if (ends)
            {
                open.TryPop(out _);
            }
            else if (after > name)
            {
                if (++elements > MaxElements)
                {
                    return html[..at] + string.Concat(open.Select(tag => $"</{tag}>")) + Rest;
                }

                if (html[name..after] is var tag && !VoidTags.Contains(tag))
                {
                    open.Push(tag);
                }
            }

            // To the tag's end: a > in an attribute isn't it.
            for (var quoted = false; after < html.Length && (quoted || html[after] != '>'); after++)
            {
                quoted ^= html[after] == '"';
            }

            at = html.IndexOf('<', Math.Min(after, html.Length));
        }

        return html;
    }

    /// <summary>Keeps <see cref="MaxSpan"/>, <see cref="MaxRowSpan"/> and <see cref="MaxDepth"/> (what lies deeper stays, as text), and takes out negative margins.</summary>
    private static void Bound(IElement? body, IStyleFormatter styles)
    {
        var open = new Stack<(IElement Element, int Depth)>();
        foreach (var element in body?.Children ?? Enumerable.Empty<IElement>())
        {
            open.Push((element, 1));
        }

        while (open.TryPop(out var at))
        {
            foreach (var (span, most) in ((string, int)[])[("colspan", MaxSpan), ("rowspan", MaxRowSpan), ("span", MaxSpan)])
            {
                if (at.Element.GetAttribute(span) is { } written)
                {
                    var cells = int.TryParse(written, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, most) : 1;
                    at.Element.SetAttribute(span, cells.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (at.Element.HasAttribute("style") && at.Element.GetStyle() is { } style
                && style.Where(p => p.Name.StartsWith("margin", StringComparison.Ordinal) && p.Value.Contains('-', StringComparison.Ordinal)).Select(p => p.Name).ToList()
                    is { Count: > 0 } negative)
            {
                negative.ForEach(name => style.RemoveProperty(name));
                at.Element.SetAttribute("style", style.ToCss(styles));
            }

            if (at.Depth >= MaxDepth && at.Element.ChildElementCount > 0)
            {
                at.Element.TextContent = at.Element.TextContent;
                continue;
            }

            foreach (var child in at.Element.Children)
            {
                open.Push((child, at.Depth + 1));
            }
        }
    }

    /// <summary>What Campus Virtual's HTML may contain: the library's defaults (no scripts, frames, <c>style</c> elements, ids or classes)
    /// without forms, names, image maps and styles that place or move a box. From the defaults, so that what an update of the
    /// library takes out is out here too; what one adds fails a test first (<c>CampusVirtualHtmlTests</c>, api#237).</summary>
    public static HtmlSanitizer Allowing(bool keepGaps = false, bool keepControls = false)
    {
        var sanitizer = new HtmlSanitizer();
        if (keepGaps)
        {
            sanitizer.AllowedAttributes.Add(QuizQuestionHtml.GapAttribute);
        }

        sanitizer.AllowedTags.ExceptWith(FormTags);
        sanitizer.AllowedTags.ExceptWith(MapTags);
        if (!keepControls)
        {
            sanitizer.AllowedTags.ExceptWith(ControlTags);
        }

        sanitizer.AllowedAttributes.ExceptWith(FormAttributes);
        sanitizer.AllowedAttributes.ExceptWith(NameAttributes);
        sanitizer.AllowedCssProperties.ExceptWith(PlacingStyles);
        sanitizer.AllowedCssProperties.ExceptWith([.. sanitizer.AllowedCssProperties.Where(p => MovingStyles.Any(m => p == m || p.StartsWith(m + "-", StringComparison.Ordinal)))]);
        sanitizer.AllowedSchemes.Add("mailto");
        return sanitizer;
    }
}
