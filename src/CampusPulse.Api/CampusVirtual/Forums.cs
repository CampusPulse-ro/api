using System.Text.Json;
using System.Text.RegularExpressions;
using Ganss.Xss;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Moodle's forum types. <c>general</c> for any other.</summary>
public enum CampusVirtualForumKind
{
    /// <summary>A course's announcements: only teachers post.</summary>
    News,
    General,

    /// <summary>Questions and answers: a student sees the others' replies only after posting their own.</summary>
    QAndA,

    /// <summary>One discussion, started by the teacher.</summary>
    Single,

    /// <summary>Each student starts one discussion.</summary>
    EachUser,
    Blog,
    Social,
}

/// <summary>A course group the student may post to, in a forum with groups.</summary>
public sealed record CampusVirtualForumGroup(long Id, string Name);

/// <summary>What the forum counts towards the activity's completion (0: not required).</summary>
public sealed record CampusVirtualForumCompletion(int Discussions, int Replies, int Posts);

/// <summary>
/// A forum (CampusPulse-ro/api#86): its kind, intro, what the student may do in it now, attachment limits, dates, and
/// whether Moodle tracks its read posts for the student (<see cref="Tracked"/>; when it doesn't, CampusPulse keeps which
/// discussions the student opened). <see cref="MaxBytes"/> null: the course's or site's own limit.
/// </summary>
public sealed record CampusVirtualForum(long Cmid, long Id, long CourseId, string Name, CampusVirtualForumKind Kind, string IntroHtml,
    bool CanStartDiscussion, bool CanReply, bool CanAttach, int MaxAttachments, long? MaxBytes, DateTimeOffset? DueAt,
    DateTimeOffset? CutoffAt, bool Tracked, bool ByEmail, CampusVirtualForumCompletion? Completion, IReadOnlyList<CampusVirtualForumGroup> Groups,
    string CvUrl);

/// <summary>A discussion in a forum's list. <see cref="Unread"/>: Moodle's count of unread posts, when it tracks the forum;
/// <see cref="IsNew"/>: unread posts (tracked) or changed since the student last opened it in CampusPulse.</summary>
public sealed record CampusVirtualDiscussionSummary(long Id, long FirstPostId, string Name, long? AuthorId, string AuthorName,
    CampusVirtualFileRef? AuthorPhoto, int Replies, int? Unread, bool IsNew, bool Pinned, bool Locked, bool HasAttachments, bool CanReply,
    DateTimeOffset? CreatedAt, DateTimeOffset? ModifiedAt, long? GroupId);

/// <summary>A page of a forum's discussions (20, pinned first, then the latest activity); <see cref="More"/> when the next
/// page may have more.</summary>
public sealed record CampusVirtualDiscussionPage(long ForumCmid, int Page, bool More, IReadOnlyList<CampusVirtualDiscussionSummary> Discussions);

/// <summary>A post. <see cref="Html"/> is sanitised, with Campus Virtual's images and links to its files pointing at the
/// file proxy; <see cref="Attachments"/> are file references. <see cref="IsNew"/>: unread (tracked) or posted since the
/// student last opened the discussion, never the student's own.</summary>
public sealed record CampusVirtualPost(long Id, long? ParentId, string Subject, string Html, long? AuthorId, string AuthorName,
    CampusVirtualFileRef? AuthorPhoto, bool AuthorIsStaff, bool Own, DateTimeOffset? CreatedAt, DateTimeOffset? ModifiedAt, bool IsNew,
    bool Deleted, bool PrivateReply, IReadOnlyList<CampusVirtualFileRef> Attachments, bool CanReply, bool CanEdit, bool CanDelete);

/// <summary>
/// A discussion with its posts, oldest first. Reading it marks it read: on Campus Virtual when Moodle tracks the forum
/// (Moodle does it as it answers), and in CampusPulse always. <see cref="MustPostToSeeReplies"/>: a Q&amp;A forum that shows
/// the others' replies only after the student posted. The attachment limits are the forum's, for the composer.
/// </summary>
public sealed record CampusVirtualDiscussion(long Id, long ForumCmid, long CourseId, string ForumName, CampusVirtualForumKind Kind, string Name,
    bool CanReply, bool CanAttach, int MaxAttachments, long? MaxBytes, bool Tracked, bool MustPostToSeeReplies, int NewCount,
    IReadOnlyList<CampusVirtualPost> Posts, string CvUrl);

/// <summary>What deleting a post left: the discussion read again, or none when the post was its first (Moodle deletes the
/// whole discussion then).</summary>
public sealed record CampusVirtualPostDeleted(bool DiscussionDeleted, CampusVirtualDiscussion? Discussion);

/// <summary>A post's new text: <see cref="Message"/> as for a new post; <see cref="Subject"/> null keeps it.</summary>
public sealed record CampusVirtualPostEdit(string Message, string? Subject = null);

/// <summary>One announcement: a discussion of a course's news forum, newest first in the feed. <see cref="Excerpt"/> is
/// the start of its first post as plain text.</summary>
public sealed record CampusVirtualAnnouncement(long DiscussionId, long ForumCmid, long CourseId, string CourseName, string Subject, string Excerpt,
    string AuthorName, CampusVirtualFileRef? AuthorPhoto, DateTimeOffset? PostedAt, DateTimeOffset? ModifiedAt, int Replies, bool IsNew,
    bool HasAttachments, bool Pinned);

/// <summary>A course with announcements, for the feed's filter.</summary>
public sealed record CampusVirtualAnnouncementCourse(long CourseId, string ShortName, string FullName, int NewCount);

/// <summary>The announcements of the student's courses (or one), newest first, at most
/// <see cref="CampusVirtualForums.MaxAnnouncements"/>: each news forum's latest 20. <see cref="AsOf"/>: when they were read on
/// Campus Virtual; what the student read since is not new. <see cref="HasOlder"/>: Campus Virtual has older ones than these, of the courses
/// asked for (api#257).</summary>
public sealed record CampusVirtualAnnouncements(IReadOnlyList<CampusVirtualAnnouncement> Items, IReadOnlyList<CampusVirtualAnnouncementCourse> Courses,
    DateTimeOffset AsOf, bool HasOlder = false);

/// <summary>The feed of all the student's courses as last read, by the poller or for a screen (CampusPulse-ro/api#213).
/// <see cref="Courses"/>: every course that was asked for, with announcements or without. <see cref="Whole"/>: nothing was left out for
/// being over <see cref="CampusVirtualForums.MaxAnnouncements"/>. <see cref="WithOlder"/>: the courses whose forum has more than was read of it.</summary>
public sealed record KeptAnnouncements(IReadOnlyList<CampusVirtualAnnouncement> Items, IReadOnlyDictionary<long, StudentCourse> Courses, DateTimeOffset AsOf, bool Whole,
    IReadOnlySet<long> WithOlder);

/// <summary>Reading Moodle's forum answers (lab fixtures <c>forum/</c>).</summary>
public static partial class Forums
{
    public const int MaxSubjectChars = 255;

    private static readonly HtmlSanitizer Composer = NewComposer();

    public static CampusVirtualForumKind KindOf(string? type) => type switch
    {
        "news" => CampusVirtualForumKind.News,
        "qanda" => CampusVirtualForumKind.QAndA,
        "single" => CampusVirtualForumKind.Single,
        "eachuser" => CampusVirtualForumKind.EachUser,
        "blog" => CampusVirtualForumKind.Blog,
        "social" => CampusVirtualForumKind.Social,
        _ => CampusVirtualForumKind.General,
    };

    /// <summary>A forum's settings from <c>mod_forum_get_forums_by_courses</c>, or null when it isn't there.</summary>
    public static JsonElement? Find(JsonElement forums, Func<JsonElement, bool> match) =>
        forums.ValueKind == JsonValueKind.Array && forums.EnumerateArray().FirstOrDefault(match) is { ValueKind: JsonValueKind.Object } forum
            ? forum
            : null;

    /// <summary>The forum's own attachment limit in bytes; null when it uses the course's or site's (0).</summary>
    public static long? MaxBytes(JsonElement forum) => MoodleJson.Number(forum, "maxbytes") is { } bytes and > 0 ? bytes : null;

    public static int MaxAttachments(JsonElement forum) => (int)Math.Clamp(MoodleJson.Number(forum, "maxattachments") ?? 0, 0, 100);

    public static CampusVirtualForumCompletion? Completion(JsonElement forum)
    {
        var completion = new CampusVirtualForumCompletion((int)(MoodleJson.Number(forum, "completiondiscussions") ?? 0),
            (int)(MoodleJson.Number(forum, "completionreplies") ?? 0), (int)(MoodleJson.Number(forum, "completionposts") ?? 0));
        return completion is { Discussions: 0, Replies: 0, Posts: 0 } ? null : completion;
    }

    /// <summary>
    /// The message a student typed, as HTML for Moodle: plain text (no composer tag in it) becomes escaped paragraphs;
    /// HTML keeps only what the composer makes (paragraphs, line breaks, bold, italic, lists, links, code, quotes), so what
    /// goes out is what the student wrote. Empty when nothing is left.
    /// </summary>
    public static string MessageHtml(string message)
    {
        var html = Tag().IsMatch(message) ? Composer.Sanitize(message) : MoodleText.TextToHtml(message);
        return MoodleText.HtmlToText(html).Trim().Length == 0 ? "" : html.Trim();
    }

    /// <summary>A tag of the composer's own (what makes a message HTML); anything else looking like one is text.</summary>
    [GeneratedRegex(@"</?(p|br|strong|b|em|i|u|ul|ol|li|a|code|pre|blockquote)(\s[^<>]*)?/?>", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();

    private static HtmlSanitizer NewComposer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        sanitizer.AllowedTags.UnionWith(["p", "br", "strong", "b", "em", "i", "u", "ul", "ol", "li", "a", "code", "pre", "blockquote"]);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedAttributes.Add("href");
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.UnionWith(["http", "https", "mailto"]);
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedAtRules.Clear();
        sanitizer.AllowedClasses.Clear();
        return sanitizer;
    }

    /// <summary>The start of a post as plain text, at most <paramref name="chars"/> characters, cut at a word.</summary>
    public static string Excerpt(string? html, int chars = 240)
    {
        var text = string.Join(' ', MoodleText.HtmlToText(html ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= chars)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', chars);
        return string.Concat(text.AsSpan(0, cut > chars / 2 ? cut : chars), "…");
    }
}
