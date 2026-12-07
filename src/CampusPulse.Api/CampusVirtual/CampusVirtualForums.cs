using System.Text.Json;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A forum as the API found it: its course module, instance, course, Moodle's settings, and group mode.</summary>
public sealed record ForumRef(long Cmid, long Id, long CourseId, JsonElement Settings, int GroupMode)
{
    public CampusVirtualForumKind Kind => Forums.KindOf(MoodleJson.String(Settings, "type"));

    public bool Tracked => MoodleJson.Bool(Settings, "istracked") == true;

    public string Name => MoodleText.Formatted(MoodleJson.String(Settings, "name") ?? "");
}

/// <summary>
/// Forums and announcements through the API (CampusPulse-ro/api#86): a forum, its discussions, a discussion's posts, new
/// discussions, replies, edits and deletions, and the news forums of the student's courses as one feed.
/// <para><b>Read state.</b> When Moodle tracks a forum's read posts for the student, its own unread state is used, and
/// reading a discussion marks it read on Campus Virtual (<c>mod_forum_get_discussion_posts</c> does that itself).
/// Moodle doesn't track by default, so CampusPulse also keeps when the student last opened each discussion
/// (<c>campus_virtual_discussion_reads</c>): posted or changed after that, or after they connected Campus Virtual for one
/// never opened, is new.</para>
/// </summary>
public sealed class CampusVirtualForums(CampusPulseDbContext db, MoodleClient moodle, CampusVirtualFiles files, TimeProvider time,
    IOptions<CampusVirtualOptions> options)
{
    public const int PerPage = 20;
    public const int MaxAnnouncements = 50;

    /// <summary>A course that ended this long ago no longer feeds announcements (unless asked for by itself).</summary>
    public static readonly TimeSpan EndedCourseGrace = TimeSpan.FromDays(30);

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
        "noviewdiscussionspermission", "cannotviewdiscussion",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    /// <summary>Runs a read whose "no such thing for this student" errors mean 404.</summary>
    private static async Task<T> FoundAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (MoodleErrorException e) when (NotFoundCodes.Contains(e.ErrorCode))
        {
            throw new CampusVirtualNotFoundException();
        }
    }

    // --- a forum ---

    /// <summary>The forum at course module <paramref name="cmid"/>, or 404.</summary>
    public async Task<ForumRef> ForumAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        var cm = await FoundAsync(async () => MoodleJson.Object(await moodle.ReadAsync(open.Session, MoodleFunctions.CourseModule,
            new MoodleParams().Add("cmid", cmid), cancellationToken), "cm"));
        if (cm is not { } module || MoodleJson.String(module, "modname") != "forum" || MoodleJson.Number(module, "course") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var forums = await moodle.ReadAsync(open.Session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = Forums.Find(forums, f => MoodleJson.Number(f, "cmid") == cmid) ?? throw new CampusVirtualNotFoundException();
        return new ForumRef(cmid, MoodleJson.Number(settings, "id") ?? 0, courseId, settings, (int)(MoodleJson.Number(module, "groupmode") ?? 0));
    }

    /// <summary>The groups the student may post to, in a forum with groups.</summary>
    public async Task<IReadOnlyList<CampusVirtualForumGroup>> GroupsAsync(OpenConnection open, ForumRef forum, CancellationToken cancellationToken)
    {
        if (forum.GroupMode == 0)
        {
            return [];
        }

        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.ActivityAllowedGroups, new MoodleParams().Add("cmid", forum.Cmid),
            cancellationToken);
        return [.. MoodleJson.Array(body, "groups").Select(g => (Id: MoodleJson.Number(g, "id"), Name: MoodleJson.String(g, "name")))
            .Where(g => g.Id is not null).Select(g => new CampusVirtualForumGroup(g.Id!.Value, MoodleText.Formatted(g.Name ?? "")))];
    }

    /// <summary>Moodle's answer to "may the student start a discussion now" (in <paramref name="groupId"/>):
    /// <c>status</c> and <c>cancreateattachment</c>.</summary>
    public async Task<(bool CanStart, bool CanAttach)> CanStartAsync(OpenConnection open, ForumRef forum, long? groupId,
        CancellationToken cancellationToken)
    {
        var parameters = new MoodleParams().Add("forumid", forum.Id);
        if (groupId is { } group)
        {
            parameters.Add("groupid", group);
        }

        var answer = await moodle.ReadAsync(open.Session, MoodleFunctions.CanAddDiscussion, parameters, cancellationToken);
        return (MoodleJson.Bool(answer, "status") == true, MoodleJson.Bool(answer, "cancreateattachment") == true);
    }

    public async Task<CampusVirtualForum> ForumInfoAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        var forum = await ForumAsync(open, cmid, cancellationToken);
        var groups = await GroupsAsync(open, forum, cancellationToken);
        var access = await moodle.ReadAsync(open.Session, MoodleFunctions.ForumAccess, new MoodleParams().Add("forumid", forum.Id), cancellationToken);
        var (canStart, canAttach) = await CanStartAsync(open, forum, groups.Count > 0 ? groups[0].Id : null, cancellationToken);
        var settings = forum.Settings;
        var canReply = MoodleJson.Bool(access, forum.Kind == CampusVirtualForumKind.News ? "canreplynews" : "canreplypost") == true;
        var intro = files.CleanHtml(open.Session.UserId, forum.CourseId, MoodleJson.String(settings, "intro"));
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualForum(cmid, forum.Id, forum.CourseId, forum.Name, forum.Kind, intro, canStart,
            canReply, canAttach || MoodleJson.Bool(access, "cancreateattachment") == true, Forums.MaxAttachments(settings), Forums.MaxBytes(settings),
            MoodleJson.Time(settings, "duedate"), MoodleJson.Time(settings, "cutoffdate"), forum.Tracked, MoodleJson.Number(settings, "forcesubscribe") is 1,
            Forums.Completion(settings), groups, ModuleUrl(cmid));
    }

    // --- discussions ---

    public async Task<CampusVirtualDiscussionPage> DiscussionsAsync(OpenConnection open, long cmid, int page, CancellationToken cancellationToken)
    {
        var forum = await ForumAsync(open, cmid, cancellationToken);
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.ForumDiscussions, new MoodleParams().Add("forumid", forum.Id)
            .Add("sortorder", -1).Add("page", page).Add("perpage", PerPage), cancellationToken);
        var raw = MoodleJson.Array(body, "discussions").ToList();
        var reads = await ReadTimesAsync(open.Session.UserId, [.. raw.Select(d => MoodleJson.Number(d, "discussion")).OfType<long>()], cancellationToken);
        var discussions = raw.Select(d => Summary(open, forum, d, reads)).OfType<CampusVirtualDiscussionSummary>().ToList();
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualDiscussionPage(cmid, page, raw.Count == PerPage, discussions);
    }

    private CampusVirtualDiscussionSummary? Summary(OpenConnection open, ForumRef forum, JsonElement d, IReadOnlyDictionary<long, DateTimeOffset> reads)
    {
        if (MoodleJson.Number(d, "discussion") is not { } id)
        {
            return null;
        }

        var modified = MoodleJson.Time(d, "timemodified");
        var unread = forum.Tracked ? (int?)(MoodleJson.Number(d, "numunread") ?? 0) : null;
        var isNew = unread is { } count ? count > 0
            : MoodleJson.Number(d, "usermodified") != open.Row.MoodleUserId && modified > (reads.TryGetValue(id, out var read) ? read : open.Row.ConnectedAt);
        var photo = MoodleJson.String(d, "userpictureurl") is { } url ? files.Register(open.Session.UserId, null, url, null, null, null, null) : null;
        return new CampusVirtualDiscussionSummary(id, MoodleJson.Number(d, "id") ?? 0, MoodleText.Formatted(MoodleJson.String(d, "name") ?? ""),
            MoodleJson.Number(d, "userid"), MoodleText.Formatted(MoodleJson.String(d, "userfullname") ?? ""), photo,
            (int)(MoodleJson.Number(d, "numreplies") ?? 0), unread, isNew, MoodleJson.Bool(d, "pinned") == true, MoodleJson.Bool(d, "locked") == true,
            MoodleJson.Bool(d, "attachment") == true, MoodleJson.Bool(d, "canreply") == true, MoodleJson.Time(d, "created"), modified,
            MoodleJson.Number(d, "groupid") is { } group and > 0 ? group : null);
    }

    /// <summary>
    /// A discussion with its posts, oldest first; marks it read (Moodle on Campus Virtual when it tracks the forum, and
    /// CampusPulse). The posts' "new" is what it was before this read.
    /// </summary>
    public async Task<CampusVirtualDiscussion> DiscussionAsync(OpenConnection open, long discussionId, CancellationToken cancellationToken)
    {
        var session = open.Session;
        var body = await FoundAsync(() => moodle.ReadAsync(session, MoodleFunctions.DiscussionPosts, new MoodleParams()
            .Add("discussionid", discussionId).Add("sortby", "created").Add("sortdirection", "ASC"), cancellationToken));
        if (MoodleJson.Number(body, "forumid") is not { } forumId || MoodleJson.Number(body, "courseid") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var forums = await moodle.ReadAsync(session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = Forums.Find(forums, f => MoodleJson.Number(f, "id") == forumId) ?? throw new CampusVirtualNotFoundException();
        var forum = new ForumRef(MoodleJson.Number(settings, "cmid") ?? 0, forumId, courseId, settings, 0);
        var staff = await StaffIdsAsync(open, courseId, cancellationToken);
        var me = open.Row.MoodleUserId;
        var raw = MoodleJson.Array(body, "posts").ToList();
        var access = await moodle.ReadAsync(session, MoodleFunctions.ForumAccess, new MoodleParams().Add("forumid", forumId), cancellationToken);
        var mustPost = forum.Kind == CampusVirtualForumKind.QAndA && MoodleJson.Bool(access, "canviewqandawithoutposting") != true
            && !raw.Any(p => MoodleJson.Bool(p, "hasparent") == true && MoodleJson.Number(MoodleJson.Object(p, "author") ?? default, "id") == me);

        var reads = await ReadTimesAsync(session.UserId, [discussionId], cancellationToken);
        var since = reads.TryGetValue(discussionId, out var read) ? read : open.Row.ConnectedAt;
        var posts = raw.Select(p => Post(open, forum, p, staff, since)).OfType<CampusVirtualPost>().OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).ToList();
        var first = posts.FirstOrDefault(p => p.ParentId is null);
        await files.SaveAsync(cancellationToken);
        await MarkReadAsync(session.UserId, [discussionId], cancellationToken);
        return new CampusVirtualDiscussion(discussionId, forum.Cmid, courseId, forum.Name, forum.Kind, first?.Subject ?? posts.FirstOrDefault()?.Subject ?? "",
            first?.CanReply == true, MoodleJson.Bool(access, "cancreateattachment") == true && Forums.MaxAttachments(settings) > 0,
            Forums.MaxAttachments(settings), Forums.MaxBytes(settings), forum.Tracked, mustPost, posts.Count(p => p.IsNew), posts,
            $"{Site}/mod/forum/discuss.php?d={discussionId}");
    }

    private CampusVirtualPost? Post(OpenConnection open, ForumRef forum, JsonElement p, IReadOnlySet<long> staff, DateTimeOffset since)
    {
        if (MoodleJson.Number(p, "id") is not { } id)
        {
            return null;
        }

        var userId = open.Session.UserId;
        var author = MoodleJson.Object(p, "author") ?? default;
        var authorId = MoodleJson.Number(author, "id");
        var own = authorId == open.Row.MoodleUserId;
        var created = MoodleJson.Time(p, "timecreated");
        var isNew = !own && (forum.Tracked ? MoodleJson.Bool(p, "unread") == true : created > since);
        var photo = MoodleJson.Object(author, "urls") is { } urls && MoodleJson.String(urls, "profileimage") is { } url
            ? files.Register(userId, null, url, null, null, null, null)
            : null;
        var attachments = MoodleJson.Array(p, "attachments")
            // A post's attachments carry "url" (a bare /pluginfile.php address, rewritten on registering); other files "fileurl".
            .Select(a => (MoodleJson.String(a, "url") ?? MoodleJson.String(a, "fileurl")) is { } fileUrl
                ? files.Register(userId, forum.CourseId, fileUrl, MoodleJson.String(a, "filename"), MoodleJson.String(a, "mimetype"),
                    MoodleJson.Number(a, "filesize"), MoodleJson.Time(a, "timemodified"))
                : null)
            .OfType<CampusVirtualFileRef>().ToList();
        var can = MoodleJson.Object(p, "capabilities") ?? default;
        return new CampusVirtualPost(id, MoodleJson.Bool(p, "hasparent") == true ? MoodleJson.Number(p, "parentid") : null,
            MoodleText.Formatted(MoodleJson.String(p, "subject") ?? ""), files.CleanHtml(userId, forum.CourseId, MoodleJson.String(p, "message")),
            authorId, MoodleText.Formatted(MoodleJson.String(author, "fullname") ?? ""), photo, authorId is { } a && staff.Contains(a), own,
            created, MoodleJson.Time(p, "timemodified"), isNew, MoodleJson.Bool(p, "isdeleted") == true, MoodleJson.Bool(p, "isprivatereply") == true,
            attachments, MoodleJson.Bool(can, "reply") == true, MoodleJson.Bool(can, "edit") == true, MoodleJson.Bool(can, "delete") == true);
    }

    /// <summary>The course's contacts (its teaching staff), whose posts carry the teacher label.</summary>
    private async Task<IReadOnlySet<long>> StaffIdsAsync(OpenConnection open, long courseId, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "id").Add("value", courseId),
            cancellationToken);
        return MoodleJson.Array(body, "courses").Where(c => MoodleJson.Number(c, "id") == courseId)
            .SelectMany(c => MoodleJson.Array(c, "contacts")).Select(c => MoodleJson.Number(c, "id")).OfType<long>().ToHashSet();
    }

    /// <summary>One post with the student's capabilities on it (<c>reply</c>, <c>edit</c>, <c>delete</c>), or 404.</summary>
    public async Task<JsonElement> PostAsync(OpenConnection open, long postId, CancellationToken cancellationToken)
    {
        var body = await FoundAsync(() => moodle.ReadAsync(open.Session, MoodleFunctions.DiscussionPost, new MoodleParams().Add("postid", postId),
            cancellationToken));
        return MoodleJson.Object(body, "post") ?? throw new CampusVirtualNotFoundException();
    }

    /// <summary>The forum a discussion is in (its limits, for a reply with files).</summary>
    public async Task<ForumRef> ForumOfDiscussionAsync(OpenConnection open, long discussionId, CancellationToken cancellationToken)
    {
        var body = await FoundAsync(() => moodle.ReadAsync(open.Session, MoodleFunctions.DiscussionPosts, new MoodleParams()
            .Add("discussionid", discussionId).Add("sortby", "created").Add("sortdirection", "ASC"), cancellationToken));
        if (MoodleJson.Number(body, "forumid") is not { } forumId || MoodleJson.Number(body, "courseid") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var forums = await moodle.ReadAsync(open.Session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = Forums.Find(forums, f => MoodleJson.Number(f, "id") == forumId) ?? throw new CampusVirtualNotFoundException();
        return new ForumRef(MoodleJson.Number(settings, "cmid") ?? 0, forumId, courseId, settings, 0);
    }

    // --- announcements ---

    /// <summary>The news forums' latest discussions of the student's courses (or of <paramref name="courseId"/>), newest
    /// first, with the courses that have any. 404 for a course the student isn't in.</summary>
    public async Task<CampusVirtualAnnouncements> AnnouncementsAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken) =>
        (await FeedAsync(open, courseId, cancellationToken)).Announcements;

    /// <summary>Marks every announcement of the feed read: in CampusPulse, and on Campus Virtual for the forums Moodle
    /// tracks (reading an unread discussion marks it there). Answers the feed as it now stands: nothing new.</summary>
    public async Task<CampusVirtualAnnouncements> MarkAnnouncementsReadAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken)
    {
        var feed = await FeedAsync(open, courseId, cancellationToken);
        foreach (var item in feed.TrackedUnread)
        {
            await moodle.ReadAsync(open.Session, MoodleFunctions.DiscussionPosts, new MoodleParams().Add("discussionid", item)
                .Add("sortby", "created").Add("sortdirection", "ASC"), cancellationToken);
        }

        var announcements = feed.Announcements;
        await MarkReadAsync(open.Session.UserId, [.. announcements.Items.Where(a => a.IsNew).Select(a => a.DiscussionId)], cancellationToken);
        return new CampusVirtualAnnouncements([.. announcements.Items.Select(a => a with { IsNew = false })],
            [.. announcements.Courses.Select(c => c with { NewCount = 0 })]);
    }

    private sealed record Feed(CampusVirtualAnnouncements Announcements, IReadOnlyList<long> TrackedUnread);

    private async Task<Feed> FeedAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken)
    {
        var session = open.Session;
        var now = time.GetUtcNow();
        var enrolled = await moodle.ReadAsync(session, MoodleFunctions.UsersCourses, new MoodleParams().Add("userid", open.Row.MoodleUserId),
            cancellationToken);
        var courses = (enrolled.ValueKind == JsonValueKind.Array ? enrolled.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(c => MoodleJson.Number(c, "id") is not null)
            .Where(c => courseId is { } only ? MoodleJson.Number(c, "id") == only : MoodleJson.Time(c, "enddate") is not { } end || end > now - EndedCourseGrace)
            .ToDictionary(c => MoodleJson.Number(c, "id")!.Value, c => (Short: MoodleJson.String(c, "shortname") ?? "",
                Full: MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? "")));
        if (courseId is { } wanted && !courses.ContainsKey(wanted))
        {
            throw new CampusVirtualNotFoundException();
        }

        if (courses.Count == 0)
        {
            return new Feed(new CampusVirtualAnnouncements([], []), []);
        }

        var forums = await moodle.ReadAsync(session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", courses.Keys),
            cancellationToken);
        var news = (forums.ValueKind == JsonValueKind.Array ? forums.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(f => MoodleJson.String(f, "type") == "news" && MoodleJson.Number(f, "course") is { } c && courses.ContainsKey(c))
            .Select(f => new ForumRef(MoodleJson.Number(f, "cmid") ?? 0, MoodleJson.Number(f, "id") ?? 0, MoodleJson.Number(f, "course")!.Value, f, 0))
            .ToList();
        var raw = new List<(ForumRef Forum, JsonElement Discussion)>();
        foreach (var forum in news)
        {
            var body = await moodle.ReadAsync(session, MoodleFunctions.ForumDiscussions, new MoodleParams().Add("forumid", forum.Id)
                .Add("sortorder", -1).Add("page", 0).Add("perpage", PerPage), cancellationToken);
            raw.AddRange(MoodleJson.Array(body, "discussions").Select(d => (forum, d)));
        }

        var reads = await ReadTimesAsync(session.UserId, [.. raw.Select(r => MoodleJson.Number(r.Discussion, "discussion")).OfType<long>()],
            cancellationToken);
        var items = new List<(CampusVirtualAnnouncement Item, bool TrackedUnread)>();
        foreach (var (forum, d) in raw)
        {
            if (Summary(open, forum, d, reads) is not { } summary)
            {
                continue;
            }

            items.Add((new CampusVirtualAnnouncement(summary.Id, forum.Cmid, forum.CourseId, courses[forum.CourseId].Full, summary.Name,
                Forums.Excerpt(MoodleJson.String(d, "message")), summary.AuthorName, summary.AuthorPhoto, summary.CreatedAt, summary.ModifiedAt,
                summary.Replies, summary.IsNew, summary.HasAttachments, summary.Pinned), summary.Unread > 0));
        }

        var ordered = items.OrderByDescending(i => i.Item.PostedAt).ThenByDescending(i => i.Item.DiscussionId).Take(MaxAnnouncements).ToList();
        var listed = ordered.Select(i => i.Item).ToList();
        var withAny = listed.Select(i => i.CourseId).ToHashSet();
        var filter = courses.Where(c => withAny.Contains(c.Key))
            .Select(c => new CampusVirtualAnnouncementCourse(c.Key, c.Value.Short, c.Value.Full, listed.Count(i => i.CourseId == c.Key && i.IsNew)))
            .OrderBy(c => c.ShortName, StringComparer.Ordinal).ToList();
        await files.SaveAsync(cancellationToken);
        return new Feed(new CampusVirtualAnnouncements(listed, filter), [.. ordered.Where(i => i.TrackedUnread).Select(i => i.Item.DiscussionId)]);
    }

    // --- read state ---

    private async Task<IReadOnlyDictionary<long, DateTimeOffset>> ReadTimesAsync(Guid userId, IReadOnlyCollection<long> discussionIds,
        CancellationToken cancellationToken) =>
        discussionIds.Count == 0
            ? new Dictionary<long, DateTimeOffset>()
            : await db.CampusVirtualDiscussionReads.AsNoTracking().Where(r => r.UserId == userId && discussionIds.Contains(r.DiscussionId))
                .ToDictionaryAsync(r => r.DiscussionId, r => r.ReadAt, cancellationToken);

    /// <summary>Records that the student read these discussions now (never moving a later time back).</summary>
    public async Task MarkReadAsync(Guid userId, IReadOnlyCollection<long> discussionIds, CancellationToken cancellationToken)
    {
        if (discussionIds.Count == 0)
        {
            return;
        }

        var now = CampusVirtualCourses.Truncated(time.GetUtcNow());
        var ids = discussionIds.Distinct().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campus_virtual_discussion_reads (user_id, discussion_id, read_at)
            SELECT {userId}, d, {now} FROM unnest({ids}) AS d
            ON CONFLICT (user_id, discussion_id) DO UPDATE SET read_at = GREATEST(campus_virtual_discussion_reads.read_at, EXCLUDED.read_at)
            """, cancellationToken);
    }

    private string ModuleUrl(long cmid) => $"{Site}/mod/forum/view.php?id={cmid}";
}
