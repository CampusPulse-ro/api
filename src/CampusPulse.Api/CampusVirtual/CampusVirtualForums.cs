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
public sealed class CampusVirtualForums(CampusPulseDbContext db, MoodleClient moodle, CampusVirtualCourseLists lists, CampusVirtualKept kept, CampusVirtualFiles files, TimeProvider time,
    IOptions<CampusVirtualOptions> options, IOptions<CampusVirtualPollerOptions> poller)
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
        var staff = await lists.StaffAsync(open, courseId, cancellationToken);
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

    /// <summary>
    /// The announcements of the student's courses, or of one. <paramref name="fresh"/> false: as last read, by the poller or for a screen,
    /// when that isn't older than the poller's interval (api#213); read now when there is no such copy.
    /// </summary>
    public async Task<CampusVirtualAnnouncements> AnnouncementsAsync(OpenConnection open, long? courseId, bool fresh, CancellationToken cancellationToken) =>
        (fresh ? null : await KeptAsync(open, courseId, cancellationToken)) ?? (await FeedAsync(open, courseId, freshCourses: false, cancellationToken)).Announcements;

    /// <summary>Marks every announcement of the feed read: in CampusPulse, and on Campus Virtual for the forums Moodle
    /// tracks (reading an unread discussion marks it there). Answers the feed as it now stands: nothing new.</summary>
    public async Task<CampusVirtualAnnouncements> MarkAnnouncementsReadAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken)
    {
        var feed = await FeedAsync(open, courseId, freshCourses: true, cancellationToken); // it marks what it finds read
        foreach (var item in feed.TrackedUnread)
        {
            await moodle.ReadAsync(open.Session, MoodleFunctions.DiscussionPosts, new MoodleParams().Add("discussionid", item)
                .Add("sortby", "created").Add("sortdirection", "ASC"), cancellationToken);
        }

        var announcements = feed.Announcements;
        await MarkReadAsync(open.Session.UserId, [.. announcements.Items.Where(a => a.IsNew).Select(a => a.DiscussionId)], cancellationToken);
        return announcements with
        {
            Items = [.. announcements.Items.Select(a => a with { IsNew = false })],
            Courses = [.. announcements.Courses.Select(c => c with { NewCount = 0 })],
        };
    }

    private sealed record Feed(CampusVirtualAnnouncements Announcements, IReadOnlyList<long> TrackedUnread);

    /// <summary>The kept copy as an answer; null when it can't answer: too old, a course it doesn't have (the student may have enrolled
    /// since), or one course of a feed that was cut.</summary>
    private async Task<CampusVirtualAnnouncements?> KeptAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken)
    {
        if (kept.Peek<KeptAnnouncements>(open, AnnouncementsKeptFor) is not { } copy || (courseId is { } wanted && !(copy.Whole && copy.Courses.ContainsKey(wanted))))
        {
            return null;
        }

        var items = copy.Items.Where(i => courseId is null || i.CourseId == courseId).ToList();
        var current = copy.Courses.Keys.ToHashSet();
        if (courseId is null && kept.Peek<StudentCourseList>(open) is { } list)
        {
            current = [.. Feeding(list.Courses).Select(c => c.Id)];
            if (!current.All(copy.Courses.ContainsKey))
            {
                return null;
            }

            items.RemoveAll(i => !current.Contains(i.CourseId)); // left since
        }

        var reads = await ReadTimesAsync(open.Session.UserId, [.. items.Where(i => i.IsNew).Select(i => i.DiscussionId)], cancellationToken);
        return Answer([.. items.Select(i => i.IsNew && reads.TryGetValue(i.DiscussionId, out var read) && read >= copy.AsOf ? i with { IsNew = false } : i)],
            copy.Courses, copy.AsOf, courseId is { } one ? copy.WithOlder.Contains(one) : !copy.Whole || copy.WithOlder.Any(current.Contains));
    }

    /// <summary>As long as the poller takes to read them again for a student who isn't using the app.</summary>
    private TimeSpan AnnouncementsKeptFor => TimeSpan.FromMinutes(Math.Max(poller.Value.AnnouncementsActiveMinutes, poller.Value.AnnouncementsIdleMinutes));

    private IEnumerable<StudentCourse> Feeding(IEnumerable<StudentCourse> courses)
    {
        var now = time.GetUtcNow();
        return courses.Where(c => c.EndsAt is not { } end || end > now - EndedCourseGrace);
    }

    private static CampusVirtualAnnouncements Answer(IReadOnlyList<CampusVirtualAnnouncement> items, IReadOnlyDictionary<long, StudentCourse> courses, DateTimeOffset asOf,
        bool hasOlder) =>
        new(items, [.. items.GroupBy(i => i.CourseId)
            .Select(g => new CampusVirtualAnnouncementCourse(g.Key, courses[g.Key].ShortName, courses[g.Key].FullName, g.Count(i => i.IsNew)))
            .OrderBy(c => c.ShortName, StringComparer.Ordinal)], asOf, hasOlder);

    private static IOrderedEnumerable<CampusVirtualAnnouncement> NewestFirst(IEnumerable<CampusVirtualAnnouncement> items) =>
        items.OrderByDescending(i => i.PostedAt).ThenByDescending(i => i.DiscussionId);

    private async Task<Feed> FeedAsync(OpenConnection open, long? courseId, bool freshCourses, CancellationToken cancellationToken)
    {
        var session = open.Session;
        var asOf = CampusVirtualCourses.Truncated(time.GetUtcNow());
        // One course asked for: read again before saying it isn't the student's.
        var enrolled = courseId is { } wanted
            ? [await lists.FindAsync(open, wanted, freshCourses, cancellationToken) ?? throw new CampusVirtualNotFoundException()]
            : Feeding(await lists.CoursesAsync(open, freshCourses, cancellationToken));
        var courses = enrolled.ToDictionary(c => c.Id);
        var raw = new List<(ForumRef Forum, JsonElement Discussion)>();
        var withOlder = new HashSet<long>();
        if (courses.Count > 0)
        {
            var forums = await moodle.ReadAsync(session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", courses.Keys),
                cancellationToken);
            // Campus Virtual says how many discussions the student can see in each: one without any isn't asked.
            var news = (forums.ValueKind == JsonValueKind.Array ? forums.EnumerateArray() : Enumerable.Empty<JsonElement>())
                .Where(f => MoodleJson.String(f, "type") == "news" && MoodleJson.Number(f, "course") is { } c && courses.ContainsKey(c)
                    && MoodleJson.Number(f, "numdiscussions") != 0)
                .Select(f => new ForumRef(MoodleJson.Number(f, "cmid") ?? 0, MoodleJson.Number(f, "id") ?? 0, MoodleJson.Number(f, "course")!.Value, f, 0))
                .ToList();
            foreach (var forum in news)
            {
                var body = await moodle.ReadAsync(session, MoodleFunctions.ForumDiscussions, new MoodleParams().Add("forumid", forum.Id)
                    .Add("sortorder", -1).Add("page", 0).Add("perpage", PerPage), cancellationToken);
                var discussions = MoodleJson.Array(body, "discussions").ToList();
                raw.AddRange(discussions.Select(d => (forum, d)));
                if (discussions.Count >= PerPage && MoodleJson.Number(forum.Settings, "numdiscussions") is null or > PerPage)
                {
                    withOlder.Add(forum.CourseId);
                }
            }
        }

        var reads = await ReadTimesAsync(session.UserId, [.. raw.Select(r => MoodleJson.Number(r.Discussion, "discussion")).OfType<long>()],
            cancellationToken);
        var (items, trackedUnread) = (new List<CampusVirtualAnnouncement>(), new HashSet<long>());
        foreach (var (forum, d) in raw)
        {
            if (Summary(open, forum, d, reads) is not { } summary)
            {
                continue;
            }

            items.Add(new CampusVirtualAnnouncement(summary.Id, forum.Cmid, forum.CourseId, courses[forum.CourseId].FullName, summary.Name,
                Forums.Excerpt(MoodleJson.String(d, "message")), summary.AuthorName, summary.AuthorPhoto, summary.CreatedAt, summary.ModifiedAt,
                summary.Replies, summary.IsNew, summary.HasAttachments, summary.Pinned));
            if (summary.Unread > 0)
            {
                trackedUnread.Add(summary.Id);
            }
        }

        List<CampusVirtualAnnouncement> listed = [.. NewestFirst(items).Take(MaxAnnouncements)];
        await files.SaveAsync(cancellationToken);
        Keep(open, courseId, listed, new KeptAnnouncements(listed, courses, asOf, listed.Count == items.Count, withOlder));
        return new Feed(Answer(listed, courses, asOf, withOlder.Count > 0 || listed.Count < items.Count), [.. listed.Select(i => i.DiscussionId).Where(trackedUnread.Contains)]);
    }

    /// <summary>Keeps the whole feed. Of one course's, only what was posted since goes into the copy there is: a student told of an
    /// announcement finds it in the feed.</summary>
    private void Keep(OpenConnection open, long? courseId, IReadOnlyList<CampusVirtualAnnouncement> listed, KeptAnnouncements read)
    {
        if (courseId is null)
        {
            kept.Put(open, read, read.AsOf, AnnouncementsKeptFor);
        }
        else if (kept.Peek<KeptAnnouncements>(open, AnnouncementsKeptFor) is { } copy && copy.Courses.ContainsKey(courseId.Value))
        {
            var known = copy.Items.Select(i => i.DiscussionId).ToHashSet();
            if (listed.Where(i => i.PostedAt >= copy.AsOf && !known.Contains(i.DiscussionId)).ToList() is { Count: > 0 } added)
            {
                List<CampusVirtualAnnouncement> all = [.. NewestFirst(copy.Items.Concat(added))];
                var merged = copy with
                {
                    Items = [.. all.Take(MaxAnnouncements)],
                    Whole = copy.Whole && all.Count <= MaxAnnouncements,
                    WithOlder = copy.WithOlder.Union(read.WithOlder).ToHashSet(),
                };
                kept.Put(open, merged, copy.AsOf, AnnouncementsKeptFor);
            }
        }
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
