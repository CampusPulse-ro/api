using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Where a conversation lives. Only Campus Virtual's messaging today; a CampusPulse chat (Sebastian's long-term direction,
/// UX spec 08 §8.9) would be a channel of its own beside it: each conversation carries its channel and is never mixed with
/// another's, which is why these shapes name no Moodle concept and their ids are text.
/// </summary>
public enum ChatChannel
{
    CampusVirtual,
}

public enum ChatConversationKind
{
    /// <summary>Two people.</summary>
    Private,

    /// <summary>A course group with messaging on (teachers make them).</summary>
    Group,

    /// <summary>The student's notes to self.</summary>
    Self,
}

/// <summary>
/// A person as a chat shows them. <see cref="Online"/> only when they show it; <see cref="CanMessage"/>: Moodle takes a
/// message to them from the student now (false: blocked, privacy, no shared course any more), and
/// <see cref="RequiresContact"/> when only contacts may write to them; <see cref="StaffIn"/>: the student's courses where
/// they are teaching staff (course contacts).
/// </summary>
public sealed record ChatPerson(ChatChannel Channel, string Id, string FullName, CampusVirtualFileRef? Photo, bool? Online, bool IsContact,
    bool Blocked, bool CanMessage, bool RequiresContact, bool ContactRequestSent, bool ContactRequestReceived, bool Deleted,
    IReadOnlyList<string> StaffIn);

/// <summary>A message. <see cref="Text"/>: plain text (paragraphs and line breaks as line breaks); <see cref="Html"/>: the
/// same sanitised, links kept.</summary>
public sealed record ChatMessage(string Id, string AuthorId, bool Own, string Text, string Html, DateTimeOffset? SentAt);

/// <summary>A conversation. <see cref="Title"/>: the other person's name (private), the group's name, empty for notes to
/// self; <see cref="Members"/>: the others (a group lists up to 10); <see cref="CanSend"/>: Moodle takes a message in it
/// now.</summary>
public sealed record ChatConversation(ChatChannel Channel, string Id, ChatConversationKind Kind, string Title, string? Subtitle,
    CampusVirtualFileRef? Photo, int MemberCount, IReadOnlyList<ChatPerson> Members, ChatMessage? LastMessage, int Unread, bool Starred,
    bool Muted, bool CanSend);

/// <summary>Unread conversations by kind, the starred ones apart: a starred conversation counts as <see cref="Starred"/> only, as
/// Campus Virtual counts.</summary>
public sealed record ChatUnreadCounts(int Private, int Group, int Self, int Starred)
{
    /// <summary>Every unread conversation (the Messages badge).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Total => Private + Group + Self + Starred;
}

/// <summary>A page of the student's conversations (50, the latest activity first); <see cref="More"/> when there may be
/// more.</summary>
public sealed record ChatConversationPage(IReadOnlyList<ChatConversation> Conversations, bool More, ChatUnreadCounts Unread);

/// <summary>A conversation with a page of its messages, oldest first (20; <c>page</c> 1 is the 20 before, and so on).</summary>
public sealed record ChatConversationDetail(ChatConversation Conversation, IReadOnlyList<ChatMessage> Messages, bool More);

/// <summary>A message to send: plain text, at most <see cref="Chats.MaxMessageBytes"/> bytes of UTF-8.</summary>
public sealed record ChatSend(string Text);

/// <summary>The first message to a person: their id (a person's <see cref="ChatPerson.Id"/>) and the text.</summary>
public sealed record ChatStart(string UserId, string Text);

/// <summary>Where a teacher's email address was found: their Campus Virtual profile (shown to course participants), their
/// department's public staff page (an exact name match with one address), or the text of a course the student shares with
/// them.</summary>
public enum ChatEmailSource
{
    CampusVirtual,
    StaffPage,
    CourseText,
}

/// <summary>A course the student shares with a person, and the person's roles there.</summary>
public sealed record ChatSharedCourse(long CourseId, string ShortName, string FullName, IReadOnlyList<string> Roles);

/// <summary>A person's card: their messaging state, the email where one can be found (<see cref="EmailSource"/>; Moodle
/// hides most), the courses shared with the student, and the private conversation with them, if any.
/// <see cref="StaffPages"/>, for teaching staff only: the staff page the address came from, or, with no address, the
/// departments' pages to look them up on.</summary>
public sealed record ChatPersonDetail(ChatPerson Person, string? Email, ChatEmailSource? EmailSource, IReadOnlyList<ChatSharedCourse> Courses,
    string? ConversationId, IReadOnlyList<ChatStaffPage> StaffPages);

/// <summary>People found by name, staff of the student's courses first.</summary>
public sealed record ChatPeople(IReadOnlyList<ChatPerson> People);

/// <summary>A contact request the student received.</summary>
public sealed record ChatContactRequest(ChatPerson From, DateTimeOffset? At);

/// <summary>Reading Moodle's messaging answers (lab fixtures <c>messaging/</c>, <c>contacts/</c>).</summary>
public static partial class Chats
{
    /// <summary><c>core_message_get_unread_conversation_counts</c>' answer: by kind (1 private, 2 group, 3 self) and starred.</summary>
    public static ChatUnreadCounts UnreadCounts(JsonElement counts)
    {
        var types = MoodleJson.Object(counts, "types") ?? default;
        int Count(string name) => (int)(MoodleJson.Number(types, name) ?? 0);
        return new ChatUnreadCounts(Count("1"), Count("2"), Count("3"), (int)(MoodleJson.Number(counts, "favourites") ?? 0));
    }

    /// <summary>Moodle's limit: 4096 bytes of UTF-8, not characters (measured on the lab: 2048 × "ă", 1024 emoji).</summary>
    public const int MaxMessageBytes = 4096;

    public static string Id(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A person id from the API back to Moodle's; null when it isn't one.</summary>
    public static long? MoodleId(string? id) =>
        long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    public static ChatConversationKind KindOf(long? type) => type switch
    {
        2 => ChatConversationKind.Group,
        3 => ChatConversationKind.Self,
        _ => ChatConversationKind.Private,
    };

    /// <summary>The problem with a message to send, if any: empty, or over Moodle's byte limit.</summary>
    public static CampusVirtualInputProblem? Check(string? text)
    {
        var trimmed = (text ?? "").Trim();
        return trimmed.Length == 0 ? new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty)
            : System.Text.Encoding.UTF8.GetByteCount(trimmed) > MaxMessageBytes
                ? new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Max: MaxMessageBytes)
                : null;
    }

    /// <summary>
    /// A person's email in a course's own text (its summary): an address on the same line or in the same paragraph as their
    /// surname, or a <c>mailto:</c> link whose text names them. Only the address the teacher's course gives the students.
    /// </summary>
    public static string? EmailInCourseText(string fullName, IEnumerable<string?> courseTexts)
    {
        var names = CourseNames.Fold(fullName).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(n => n.Length > 2).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        foreach (var html in courseTexts.OfType<string>())
        {
            foreach (var block in Block().Split(html))
            {
                var folded = CourseNames.Fold(MoodleText.HtmlToText(block));
                if (names.Count(n => Regex.IsMatch(folded, $@"\b{Regex.Escape(n)}\b")) < Math.Min(2, names.Count))
                {
                    continue;
                }

                if (Address().Match(block) is { Success: true } address)
                {
                    return address.Value;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"</p>|<br\s*/?>|</li>|</div>|\n", RegexOptions.IgnoreCase)]
    private static partial Regex Block();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Address();

    /// <summary>A Moodle member (<c>core_message</c>'s user shape) as a person.</summary>
    public static ChatPerson Person(JsonElement m, long me, CampusVirtualFiles files, Guid userId, IReadOnlyDictionary<long, List<string>> staff)
    {
        var id = MoodleJson.Number(m, "id") ?? 0;
        var requests = MoodleJson.Array(m, "contactrequests").ToList();
        var photo = MoodleJson.String(m, "profileimageurl") is { } url ? files.Register(userId, null, url, null, null, null, null) : null;
        return new ChatPerson(ChatChannel.CampusVirtual, Id(id), MoodleText.Formatted(MoodleJson.String(m, "fullname") ?? ""), photo,
            MoodleJson.Bool(m, "showonlinestatus") == true ? MoodleJson.Bool(m, "isonline") : null, MoodleJson.Bool(m, "iscontact") == true,
            MoodleJson.Bool(m, "isblocked") == true, MoodleJson.Bool(m, "canmessage") != false, MoodleJson.Bool(m, "requirescontact") == true,
            requests.Any(r => MoodleJson.Number(r, "userid") == me && MoodleJson.Number(r, "requesteduserid") == id),
            requests.Any(r => MoodleJson.Number(r, "userid") == id && MoodleJson.Number(r, "requesteduserid") == me),
            MoodleJson.Bool(m, "isdeleted") == true, staff.TryGetValue(id, out var courses) ? courses : []);
    }

    public static ChatMessage Message(JsonElement m, long me, CampusVirtualFiles files, Guid userId)
    {
        var html = MoodleJson.String(m, "text") ?? "";
        var author = MoodleJson.Number(m, "useridfrom") ?? 0;
        return new ChatMessage(Id(MoodleJson.Number(m, "id") ?? 0), Id(author), author == me, Text(html), files.CleanHtml(userId, null, html),
            MoodleJson.Time(m, "timecreated"));
    }

    /// <summary>A message's HTML as the text the sender typed: Moodle stores a line break as <c>&lt;br /&gt;</c> plus the
    /// newline itself (measured on the lab), which is one line break, not two.</summary>
    public static string Text(string html) => MoodleText.HtmlToText(BreakAndNewline().Replace(html, "<br>")).Trim();

    [GeneratedRegex(@"<br\s*/?>[ \t]*\r?\n?", RegexOptions.IgnoreCase)]
    private static partial Regex BreakAndNewline();

    /// <summary>A conversation from <c>core_message_get_conversations</c> or <c>_get_conversation</c>.</summary>
    public static ChatConversation Conversation(JsonElement c, long me, CampusVirtualFiles files, Guid userId,
        IReadOnlyDictionary<long, List<string>> staff)
    {
        var kind = KindOf(MoodleJson.Number(c, "type"));
        var members = MoodleJson.Array(c, "members").Where(m => kind == ChatConversationKind.Self || MoodleJson.Number(m, "id") != me)
            .Select(m => Person(m, me, files, userId, staff)).ToList();
        var other = kind == ChatConversationKind.Private ? members.FirstOrDefault() : null;
        var last = MoodleJson.Array(c, "messages").Select(m => Message(m, me, files, userId)).MaxBy(m => m.SentAt);
        var image = MoodleJson.String(c, "imageurl") is { } url ? files.Register(userId, null, url, null, null, null, null) : null;
        var unread = (int)(MoodleJson.Number(c, "unreadcount") ?? (MoodleJson.Bool(c, "isread") == false ? 1 : 0));
        return new ChatConversation(ChatChannel.CampusVirtual, Id(MoodleJson.Number(c, "id") ?? 0), kind,
            other?.FullName ?? MoodleText.Formatted(MoodleJson.String(c, "name") ?? ""), MoodleJson.String(c, "subname") is { } sub ? MoodleText.Formatted(sub) : null,
            other?.Photo ?? image, (int)(MoodleJson.Number(c, "membercount") ?? members.Count + 1), members, last, unread,
            MoodleJson.Bool(c, "isfavourite") == true, MoodleJson.Bool(c, "ismuted") == true, MoodleJson.Bool(c, "cansendmessagetoconversation") == true);
    }
}
