using System.Text.Json;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A chat write the API didn't send: why, as a problem.</summary>
public sealed class ChatRefusedException(CampusVirtualNotEditable? reason, CampusVirtualInputProblem? input = null)
    : Exception("The chat write wasn't sent.")
{
    public CampusVirtualNotEditable? Reason { get; } = reason;

    public CampusVirtualInputProblem? Input { get; } = input;
}

/// <summary>Moodle never blocks teaching staff (they may message anyone, <c>canmessageevenifblocked</c>): it answers a block
/// as done and changes nothing, so the API doesn't send one.</summary>
public sealed class ChatStaffNotBlockableException() : Exception("Teaching staff can't be blocked on Campus Virtual.");

/// <summary>
/// Campus Virtual's messaging through the API (CampusPulse-ro/api#86, UX spec 08): conversations, messages, sending
/// (no confirmation dialog: the Send button names the recipient, Sebastian's decision), marking read (opening a
/// conversation does, on Campus Virtual), star, mute, delete for the student; people (search, card with the email where
/// one can be found, block), contacts and contact requests. Every write is checked against a fresh read first (the
/// conversation takes messages, the person may be messaged or asked, a request exists to answer), and every function
/// acting as a user is pinned to the student's own (<see cref="MoodleFunctions.ActingUser"/>).
/// </summary>
public sealed class CampusVirtualChat(MoodleClient moodle, CampusVirtualFiles files, StaffDirectory directory)
{
    public const int PageSize = 50;
    public const int MessagePageSize = 20;
    public const int MaxPeople = 50;

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidparameter", "nopermissions", "accessdenied", "requireloginerror", "notincourse", "usernotfound",
        "errorconversationdoesnotexist",
    };

    private sealed record Course(long Id, string ShortName, string FullName, string? Summary);

    private sealed record Staff(IReadOnlyDictionary<long, List<string>> ByPerson, IReadOnlyList<Course> Courses);

    private Staff? _staff;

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

    private static MoodleParams Me(OpenConnection open, string name = "userid") => new MoodleParams().Add(name, open.Row.MoodleUserId);

    /// <summary>The student's courses and their teaching staff (course contacts): a person's <c>staffIn</c>.</summary>
    private async Task<Staff> StaffAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        if (_staff is not null)
        {
            return _staff;
        }

        var enrolled = await moodle.ReadAsync(open.Session, MoodleFunctions.UsersCourses, Me(open), cancellationToken);
        var ids = (enrolled.ValueKind == JsonValueKind.Array ? enrolled.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(c => MoodleJson.Number(c, "id")).OfType<long>().ToList();
        var byPerson = new Dictionary<long, List<string>>();
        var courses = new List<Course>();
        if (ids.Count > 0)
        {
            var body = await moodle.ReadAsync(open.Session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "ids")
                .Add("value", string.Join(',', ids)), cancellationToken);
            foreach (var c in MoodleJson.Array(body, "courses"))
            {
                var course = new Course(MoodleJson.Number(c, "id") ?? 0, MoodleJson.String(c, "shortname") ?? "",
                    MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? ""), MoodleJson.String(c, "summary"));
                courses.Add(course);
                foreach (var contact in MoodleJson.Array(c, "contacts").Select(x => MoodleJson.Number(x, "id")).OfType<long>().Distinct())
                {
                    (byPerson.TryGetValue(contact, out var list) ? list : byPerson[contact] = []).Add(course.ShortName);
                }
            }
        }

        return _staff = new Staff(byPerson, courses);
    }

    // --- conversations ---

    public async Task<ChatConversationPage> ConversationsAsync(OpenConnection open, string? filter, ChatConversationKind? kind, int page,
        CancellationToken cancellationToken)
    {
        var parameters = Me(open).Add("limitfrom", page * PageSize).Add("limitnum", PageSize + 1).Add("mergeself", true);
        if (kind is { } k)
        {
            parameters.Add("type", k switch { ChatConversationKind.Group => 2, ChatConversationKind.Self => 3, _ => 1 });
        }

        if (filter == "starred")
        {
            parameters.Add("favourites", true);
        }

        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.Conversations, parameters, cancellationToken);
        var raw = MoodleJson.Array(body, "conversations").ToList();
        var staff = await StaffAsync(open, cancellationToken);
        var me = open.Row.MoodleUserId;
        var list = raw.Take(PageSize).Select(c => Chats.Conversation(c, me, files, open.Session.UserId, staff.ByPerson))
            .Where(c => filter != "unread" || c.Unread > 0).ToList();
        var unread = await UnreadCountsAsync(open, cancellationToken);
        await files.SaveAsync(cancellationToken);
        return new ChatConversationPage(list, raw.Count > PageSize, unread);
    }

    /// <summary>Unread conversations by kind, as Campus Virtual counts them (exact right after a conversation is marked
    /// read: measured on the lab).</summary>
    public async Task<ChatUnreadCounts> UnreadCountsAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        var counts = await moodle.ReadAsync(open.Session, MoodleFunctions.UnreadConversationCounts, Me(open), cancellationToken);
        return Chats.UnreadCounts(counts);
    }

    private async Task<JsonElement> RawConversationAsync(OpenConnection open, long conversationId, CancellationToken cancellationToken) =>
        await FoundAsync(() => moodle.ReadAsync(open.Session, MoodleFunctions.Conversation, Me(open).Add("conversationid", conversationId)
            .Add("includecontactrequests", true).Add("includeprivacyinfo", true).Add("memberlimit", 10).Add("messagelimit", 1)
            .Add("newestmessagesfirst", true), cancellationToken));

    public async Task<ChatConversation> ConversationAsync(OpenConnection open, long conversationId, CancellationToken cancellationToken)
    {
        var raw = await RawConversationAsync(open, conversationId, cancellationToken);
        var staff = await StaffAsync(open, cancellationToken);
        var conversation = Chats.Conversation(raw, open.Row.MoodleUserId, files, open.Session.UserId, staff.ByPerson);
        await files.SaveAsync(cancellationToken);
        return conversation;
    }

    /// <summary>A conversation and a page of its messages, oldest first. Reading doesn't mark it read: the client does,
    /// when it opens the conversation (<see cref="MarkReadAsync"/>).</summary>
    public async Task<ChatConversationDetail> DetailAsync(OpenConnection open, long conversationId, int page, CancellationToken cancellationToken)
    {
        var conversation = await ConversationAsync(open, conversationId, cancellationToken);
        var body = await FoundAsync(() => moodle.ReadAsync(open.Session, MoodleFunctions.ConversationMessages, Me(open, "currentuserid")
            .Add("convid", conversationId).Add("limitfrom", page * MessagePageSize).Add("limitnum", MessagePageSize + 1).Add("newest", true),
            cancellationToken));
        var raw = MoodleJson.Array(body, "messages").ToList();
        var messages = raw.Take(MessagePageSize).Select(m => Chats.Message(m, open.Row.MoodleUserId, files, open.Session.UserId))
            .OrderBy(m => m.SentAt).ThenBy(m => Chats.MoodleId(m.Id)).ToList();
        await files.SaveAsync(cancellationToken);
        return new ChatConversationDetail(conversation, messages, raw.Count > MessagePageSize);
    }

    /// <summary>Sends a message, after a fresh read says the conversation takes one; answers the conversation's latest
    /// page.</summary>
    public async Task<ChatConversationDetail> SendAsync(OpenConnection open, long conversationId, string? text, CancellationToken cancellationToken)
    {
        if (Chats.Check(text) is { } problem)
        {
            throw new ChatRefusedException(null, problem);
        }

        var conversation = await ConversationAsync(open, conversationId, cancellationToken);
        if (!conversation.CanSend)
        {
            throw new ChatRefusedException(CampusVirtualNotEditable.NotAllowed);
        }

        var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.SendMessage, new MoodleParams().Add("conversationid", conversationId)
            .Add("messages[0][text]", text!.Trim()).Add("messages[0][textformat]", 2), cancellationToken);
        if (answer.ValueKind != JsonValueKind.Array || answer.GetArrayLength() == 0)
        {
            throw new MoodleWriteRefusedException([]);
        }

        return await DetailAsync(open, conversationId, 0, cancellationToken);
    }

    /// <summary>The first message to a person (it makes the private conversation, or adds to the one there is), when a
    /// fresh read says the student may message them; answers the conversation.</summary>
    public async Task<ChatConversationDetail> StartAsync(OpenConnection open, long userId, string? text, CancellationToken cancellationToken)
    {
        if (Chats.Check(text) is { } problem)
        {
            throw new ChatRefusedException(null, problem);
        }

        var person = await PersonRawAsync(open, userId, cancellationToken);
        if (MoodleJson.Bool(person, "isblocked") == true || MoodleJson.Bool(person, "canmessage") == false
            || (MoodleJson.Bool(person, "requirescontact") == true && MoodleJson.Bool(person, "iscontact") != true))
        {
            throw new ChatRefusedException(CampusVirtualNotEditable.NotAllowed);
        }

        var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.SendFirstMessage, new MoodleParams().Add("messages[0][touserid]", userId)
            .Add("messages[0][text]", text!.Trim()).Add("messages[0][textformat]", 2).Add("messages[0][clientmsgid]", Guid.NewGuid().ToString("N")),
            cancellationToken);
        var sent = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().FirstOrDefault() : default;
        if (sent.ValueKind != JsonValueKind.Object || MoodleJson.String(sent, "errormessage") is { } error
            || MoodleJson.Number(sent, "conversationid") is not { } conversationId)
        {
            // An unsent message comes back as an item with errormessage, not as an exception.
            throw new MoodleWriteRefusedException(sent.ValueKind == JsonValueKind.Object && MoodleJson.String(sent, "errormessage") is { } why
                ? [MoodleText.Plain(why)]
                : []);
        }

        return await DetailAsync(open, conversationId, 0, cancellationToken);
    }

    /// <summary>Marks every message of the conversation read on Campus Virtual: what opening it does.</summary>
    public async Task MarkReadAsync(OpenConnection open, long conversationId, CancellationToken cancellationToken)
    {
        await RawConversationAsync(open, conversationId, cancellationToken); // 404 when it isn't the student's
        await moodle.WriteAsync(open.Session, MoodleFunctions.MarkConversationRead, Me(open).Add("conversationid", conversationId), cancellationToken);
    }

    public async Task<ChatConversation> StarAsync(OpenConnection open, long conversationId, bool on, CancellationToken cancellationToken)
    {
        await RawConversationAsync(open, conversationId, cancellationToken);
        await moodle.WriteAsync(open.Session, on ? MoodleFunctions.StarConversation : MoodleFunctions.UnstarConversation,
            Me(open).AddList("conversations", [conversationId]), cancellationToken);
        return await ConversationAsync(open, conversationId, cancellationToken);
    }

    public async Task<ChatConversation> MuteAsync(OpenConnection open, long conversationId, bool on, CancellationToken cancellationToken)
    {
        await RawConversationAsync(open, conversationId, cancellationToken);
        await moodle.WriteAsync(open.Session, on ? MoodleFunctions.MuteConversation : MoodleFunctions.UnmuteConversation,
            Me(open).AddList("conversationids", [conversationId]), cancellationToken);
        return await ConversationAsync(open, conversationId, cancellationToken);
    }

    /// <summary>Deletes the conversation for the student only (the others keep their copy).</summary>
    public async Task DeleteAsync(OpenConnection open, long conversationId, CancellationToken cancellationToken)
    {
        await RawConversationAsync(open, conversationId, cancellationToken);
        await moodle.WriteAsync(open.Session, MoodleFunctions.DeleteConversation, Me(open).AddList("conversationids", [conversationId]),
            cancellationToken);
    }

    // --- people ---

    private async Task<JsonElement> PersonRawAsync(OpenConnection open, long userId, CancellationToken cancellationToken)
    {
        var body = await FoundAsync(() => moodle.ReadAsync(open.Session, MoodleFunctions.MemberInfo, Me(open, "referenceuserid")
            .AddList("userids", [userId]).Add("includecontactrequests", true).Add("includeprivacyinfo", true), cancellationToken));
        return body.ValueKind == JsonValueKind.Array && body.EnumerateArray().FirstOrDefault(m => MoodleJson.Number(m, "id") == userId) is
        { ValueKind: JsonValueKind.Object } person
            ? person
            : throw new CampusVirtualNotFoundException();
    }

    /// <summary>People who share a course with the student, by name (2 to 100 characters), teaching staff first.</summary>
    public async Task<ChatPeople> SearchAsync(OpenConnection open, string query, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.SearchUsers, Me(open).Add("search", query).Add("limitfrom", 0)
            .Add("limitnum", MaxPeople), cancellationToken);
        var staff = await StaffAsync(open, cancellationToken);
        var people = MoodleJson.Array(body, "contacts").Concat(MoodleJson.Array(body, "noncontacts"))
            .Select(m => Chats.Person(m, open.Row.MoodleUserId, files, open.Session.UserId, staff.ByPerson))
            .DistinctBy(p => p.Id).OrderBy(p => p.StaffIn.Count == 0).ThenBy(p => p.FullName, StringComparer.CurrentCulture).ToList();
        await files.SaveAsync(cancellationToken);
        return new ChatPeople(people);
    }

    /// <summary>A person's card: messaging state, the courses shared with the student (their roles there), the email where
    /// one can be found (their profile, when they show it to course participants; else the text of a shared course), and
    /// the private conversation with them.</summary>
    public async Task<ChatPersonDetail> PersonAsync(OpenConnection open, long userId, CancellationToken cancellationToken)
    {
        var raw = await PersonRawAsync(open, userId, cancellationToken);
        var staff = await StaffAsync(open, cancellationToken);
        var person = Chats.Person(raw, open.Row.MoodleUserId, files, open.Session.UserId, staff.ByPerson);
        var courses = new List<ChatSharedCourse>();
        string? email = null;
        ChatEmailSource? source = null;
        IReadOnlyList<ChatStaffPage> staffPages = [];
        if (staff.Courses.Count > 0)
        {
            var parameters = new MoodleParams();
            for (var i = 0; i < staff.Courses.Count; i++)
            {
                parameters.Add($"userlist[{i}][userid]", userId).Add($"userlist[{i}][courseid]", staff.Courses[i].Id);
            }

            var profiles = await moodle.ReadAsync(open.Session, MoodleFunctions.CourseUserProfiles, parameters, cancellationToken);
            foreach (var profile in profiles.ValueKind == JsonValueKind.Array ? profiles.EnumerateArray() : Enumerable.Empty<JsonElement>())
            {
                if (MoodleJson.Number(profile, "id") != userId)
                {
                    continue;
                }

                email ??= MoodleJson.String(profile, "email") is { } shown && shown.Contains('@', StringComparison.Ordinal) ? shown.Trim() : null;
                var roles = MoodleJson.Array(profile, "roles").Select(r => MoodleJson.String(r, "shortname")).OfType<string>().ToList();
                foreach (var shared in MoodleJson.Array(profile, "enrolledcourses"))
                {
                    if (MoodleJson.Number(shared, "id") is { } id && staff.Courses.FirstOrDefault(c => c.Id == id) is { } course
                        && courses.All(c => c.CourseId != id))
                    {
                        courses.Add(new ChatSharedCourse(id, course.ShortName, course.FullName, roles));
                    }
                }
            }

            source = email is null ? null : ChatEmailSource.CampusVirtual;
            // Teaching staff: a course contact, or a teacher (editing or not) in a course they share, never a classmate.
            var teaches = person.StaffIn.Count > 0 || courses.Any(c => c.Roles.Any(r => r is "editingteacher" or "teacher" or "manager"));
            if (email is null && teaches && await directory.FindAsync(person.FullName, cancellationToken) is { } listed)
            {
                (email, source) = (listed.Email, ChatEmailSource.StaffPage);
                staffPages = [new ChatStaffPage(StaffPages.Sources.FirstOrDefault(s => s.Id == listed.Source)?.Name ?? listed.Source, listed.PageUrl)];
            }

            if (email is null && person.StaffIn.Count > 0
                && Chats.EmailInCourseText(person.FullName, staff.Courses.Where(c => person.StaffIn.Contains(c.ShortName)).Select(c => c.Summary)) is { } found)
            {
                (email, source) = (found, ChatEmailSource.CourseText);
            }

            if (email is null && teaches)
            {
                staffPages = StaffDirectory.Pages;
            }
        }

        string? conversationId = null;
        try
        {
            var between = await moodle.ReadAsync(open.Session, MoodleFunctions.ConversationBetweenUsers, Me(open).Add("otheruserid", userId)
                .Add("includecontactrequests", true).Add("includeprivacyinfo", true).Add("memberlimit", 0).Add("messagelimit", 0), cancellationToken);
            conversationId = MoodleJson.Number(between, "id") is { } id ? Chats.Id(id) : null;
        }
        catch (MoodleErrorException)
        {
            // No conversation with them yet.
        }

        await files.SaveAsync(cancellationToken);
        return new ChatPersonDetail(person, email, source, courses, conversationId, staffPages);
    }

    /// <summary>Blocks or unblocks a person. Teaching staff can't be blocked (Moodle answers as done and changes nothing):
    /// refused before anything is sent, and a block Moodle didn't make is refused too.</summary>
    public async Task<ChatPersonDetail> BlockAsync(OpenConnection open, long userId, bool on, CancellationToken cancellationToken)
    {
        var person = await PersonRawAsync(open, userId, cancellationToken);
        if (on && MoodleJson.Bool(person, "canmessageevenifblocked") == true)
        {
            throw new ChatStaffNotBlockableException();
        }

        await moodle.WriteAsync(open.Session, on ? MoodleFunctions.BlockUser : MoodleFunctions.UnblockUser,
            Me(open).Add(on ? "blockeduserid" : "unblockeduserid", userId), cancellationToken);
        if (on && MoodleJson.Bool(await PersonRawAsync(open, userId, cancellationToken), "isblocked") != true)
        {
            throw new ChatStaffNotBlockableException();
        }

        return await PersonAsync(open, userId, cancellationToken);
    }

    public async Task<ChatPeople> ContactsAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.Contacts, Me(open).Add("limitfrom", 0).Add("limitnum", 200), cancellationToken);
        var staff = await StaffAsync(open, cancellationToken);
        var people = (body.ValueKind == JsonValueKind.Array ? body.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(m => Chats.Person(m, open.Row.MoodleUserId, files, open.Session.UserId, staff.ByPerson))
            .OrderBy(p => p.FullName, StringComparer.CurrentCulture).ToList();
        await files.SaveAsync(cancellationToken);
        return new ChatPeople(people);
    }

    public async Task<IReadOnlyList<ChatContactRequest>> RequestsAsync(OpenConnection open, CancellationToken cancellationToken)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.ContactRequests, Me(open).Add("limitfrom", 0).Add("limitnum", 200),
            cancellationToken);
        var staff = await StaffAsync(open, cancellationToken);
        var me = open.Row.MoodleUserId;
        var requests = (body.ValueKind == JsonValueKind.Array ? body.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(m => new ChatContactRequest(Chats.Person(m, me, files, open.Session.UserId, staff.ByPerson),
                MoodleJson.Array(m, "contactrequests").Where(r => MoodleJson.Number(r, "requesteduserid") == me)
                    .Select(r => MoodleJson.Time(r, "timecreated")).FirstOrDefault()))
            .ToList();
        await files.SaveAsync(cancellationToken);
        return requests;
    }

    /// <summary>Asks a person to be a contact, when they aren't one, no request is pending and Moodle lets the student ask.</summary>
    public async Task<ChatPersonDetail> RequestContactAsync(OpenConnection open, long userId, CancellationToken cancellationToken)
    {
        var raw = await PersonRawAsync(open, userId, cancellationToken);
        var person = Chats.Person(raw, open.Row.MoodleUserId, files, open.Session.UserId, new Dictionary<long, List<string>>());
        if (person.IsContact || person.ContactRequestSent || person.Blocked || MoodleJson.Bool(raw, "cancreatecontact") == false)
        {
            throw new ChatRefusedException(CampusVirtualNotEditable.NotAllowed);
        }

        await moodle.WriteAsync(open.Session, MoodleFunctions.CreateContactRequest, Me(open).Add("requesteduserid", userId), cancellationToken);
        return await PersonAsync(open, userId, cancellationToken);
    }

    /// <summary>Accepts or declines the contact request a person sent the student (404 when there is none).</summary>
    public async Task<ChatPersonDetail> AnswerRequestAsync(OpenConnection open, long userId, bool accept, CancellationToken cancellationToken)
    {
        if ((await RequestsAsync(open, cancellationToken)).All(r => Chats.MoodleId(r.From.Id) != userId))
        {
            throw new CampusVirtualNotFoundException();
        }

        await moodle.WriteAsync(open.Session, accept ? MoodleFunctions.ConfirmContactRequest : MoodleFunctions.DeclineContactRequest,
            Me(open, "requesteduserid").Add("userid", userId), cancellationToken);
        return await PersonAsync(open, userId, cancellationToken);
    }
}
