using System.Net;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>Messages: Moodle's byte limit, a teacher's email in a course's text, and the acting-user pin.</summary>
public sealed class CampusVirtualChatRulesTests
{
    [Fact]
    public void A_message_is_checked_against_moodles_byte_limit()
    {
        Assert.Equal(CampusVirtualInputProblemKind.Empty, Chats.Check("  \n ")!.Kind);
        Assert.Null(Chats.Check(new string('a', 4096)));
        Assert.Null(Chats.Check(new string('ă', 2048)));
        Assert.Equal((CampusVirtualInputProblemKind.TooLong, (int?)4096), (Chats.Check(new string('ă', 2049))!.Kind, Chats.Check(new string('ă', 2049))!.Max));
        Assert.NotNull(Chats.Check(string.Concat(Enumerable.Repeat("😀", 1025))));
    }

    [Fact]
    public void A_message_reads_back_as_the_text_it_was_typed_as()
    {
        // Moodle stores a plain-text line break as "<br />" plus the newline (measured on the lab).
        Assert.Equal("Rândul doi\nși trei", Chats.Text("<p>Rândul doi<br />\nși trei</p>"));
        Assert.Equal("one\n\nthree", Chats.Text("<p>one<br />\n<br />\nthree</p>"));
        Assert.Equal("a < b & \"c\"", Chats.Text("<p>a &lt; b &amp; &quot;c&quot;</p>"));
    }

    [Fact]
    public void A_teachers_email_is_taken_from_the_course_text_only_next_to_their_name()
    {
        string?[] summaries =
        [
            "<p>Curs: Prof. dr. ing. Teodora TESTESCU, <a href=\"mailto:teodora.testescu@example.invalid\">e-mail</a></p>"
            + "<p>Laborator: Radu Asistentescu</p><p>Secretariat: secretariat@example.invalid</p>",
        ];

        Assert.Equal("teodora.testescu@example.invalid", Chats.EmailInCourseText("Teodora Testescu", summaries));
        Assert.Null(Chats.EmailInCourseText("Radu Asistentescu", summaries)); // his line has no address
        Assert.Null(Chats.EmailInCourseText("Teodora Popescu", summaries)); // one name in common isn't her
        Assert.Null(Chats.EmailInCourseText("Teodora Testescu", [null, "<p>No addresses here.</p>"]));
    }

    [Fact]
    public async Task A_messaging_function_acts_only_as_the_tokens_own_user()
    {
        const string token = "0123456789abcdef0123456789abcdef";
        var moodle = new FakeMoodle();
        moodle.Tokens[token] = (3301, "ana.pop", "Pop Ana");
        moodle.Answers["core_message_get_conversations"] = _ => new JsonObject { ["conversations"] = new JsonArray() };
        moodle.NullAnswers.Add("core_message_mark_all_conversation_messages_as_read");
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        var own = new MoodleSession(Guid.NewGuid(), token, 3301);
        var none = CancellationToken.None;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadAsync(own, MoodleFunctions.Conversations, new MoodleParams().Add("userid", 4), none)); // someone else's list
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadAsync(new MoodleSession(Guid.NewGuid(), token), MoodleFunctions.Conversations, new MoodleParams().Add("userid", 3301), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(own, MoodleFunctions.ConfirmContactRequest,
            new MoodleParams().Add("userid", 3301).Add("requesteduserid", 4), none)); // accepting a request made to someone else
        Assert.Empty(moodle.Calls);

        await client.ReadAsync(own, MoodleFunctions.Conversations, new MoodleParams().Add("userid", 3301), none);
        await client.WriteAsync(own, MoodleFunctions.MarkConversationRead, new MoodleParams().Add("userid", 3301).Add("conversationid", 7), none);
        Assert.Equal(2, moodle.Calls.Count); // and a write that answers null went through as done
    }
}

/// <summary>Conversations, messages and people against the lab's recorded answers (student1, Moodle id 3).</summary>
public sealed class CampusVirtualChatApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static readonly Dictionary<string, string> MessageLabels = new() { ["7"] = "student1_teacher", ["8"] = "student1_ta", ["5"] = "group_ctien41" };

    private sealed class Lab : IDisposable
    {
        public Lab(PostgresAppFactory factory)
        {
            App = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
            LabFixtures.Use(App.Moodle);
            var moodle = App.Moodle;
            moodle.Answers["core_message_get_conversations"] = fields =>
            {
                var all = LabFixtures.Response("core_message_get_conversations");
                if (fields.GetValueOrDefault("favourites") == "1")
                {
                    var list = all["conversations"]!.AsArray();
                    foreach (var c in list.Where(c => (bool?)c!["isfavourite"] != true).ToList())
                    {
                        list.Remove(c);
                    }
                }

                return all;
            };
            moodle.Answers["core_message_get_unread_conversation_counts"] = _ => LabFixtures.Response("core_message_get_unread_conversation_counts");
            moodle.Answers["core_message_get_conversation"] = fields =>
            {
                var id = fields["conversationid"];
                if (Overrides.TryGetValue(id, out var changed))
                {
                    return changed.DeepClone();
                }

                return LabFixtures.Response("core_message_get_conversations")["conversations"]!.AsArray()
                    .FirstOrDefault(c => c!["id"]!.ToString() == id)?.DeepClone() ?? LabForums.Error("invalidrecord");
            };
            moodle.Answers["core_message_get_conversation_messages"] = fields => MessageLabels.TryGetValue(fields["convid"], out var label)
                ? LabFixtures.Response("core_message_get_conversation_messages", label)
                : LabForums.Error("invalidrecord");
            moodle.Answers["core_message_send_messages_to_conversation"] = _ =>
                LabFixtures.Response("core_message_send_messages_to_conversation", "plain text");
            moodle.Answers["core_message_send_instant_messages"] = _ => LabFixtures.Response("core_message_send_instant_messages");
            moodle.NullAnswers.Add("core_message_mark_all_conversation_messages_as_read");
            foreach (var write in new[]
                     {
                         "core_message_set_favourite_conversations", "core_message_unset_favourite_conversations", "core_message_mute_conversations",
                         "core_message_unmute_conversations", "core_message_delete_conversations_by_id",
                         "core_message_confirm_contact_request", "core_message_decline_contact_request",
                     })
            {
                moodle.Answers[write] = _ => new JsonArray();
            }

            // Blocking as Moodle does it: the next member info says so (teaching staff are never blocked).
            moodle.Answers["core_message_block_user"] = fields =>
            {
                Blocked.Add(long.Parse(fields["blockeduserid"]));
                return new JsonArray();
            };
            moodle.Answers["core_message_unblock_user"] = fields =>
            {
                Blocked.Remove(long.Parse(fields["unblockeduserid"]));
                return new JsonArray();
            };
            moodle.Answers["core_message_create_contact_request"] = _ => new JsonObject { ["warnings"] = new JsonArray() };
            moodle.Answers["core_message_get_member_info"] = fields =>
            {
                var wanted = fields.Where(f => f.Key.StartsWith("userids[", StringComparison.Ordinal)).Select(f => f.Value).ToHashSet();
                var known = LabFixtures.Response("core_message_get_member_info").AsArray().Select(m => m!.DeepClone()).ToList();
                known.Add(new JsonObject
                {
                    ["id"] = 4,
                    ["fullname"] = "Șerban Testoiu",
                    ["isonline"] = null,
                    ["showonlinestatus"] = false,
                    ["isblocked"] = false,
                    ["iscontact"] = false,
                    ["isdeleted"] = false,
                    ["canmessage"] = true,
                    ["requirescontact"] = true,
                    ["cancreatecontact"] = true,
                    ["contactrequests"] = new JsonArray(),
                });
                foreach (var m in known)
                {
                    m!["isblocked"] = Blocked.Contains(long.Parse(m["id"]!.ToString())) && m["canmessageevenifblocked"]?.ToString() != "true";
                }

                return new JsonArray([.. known.Where(m => wanted.Contains(m!["id"]!.ToString()))]);
            };
            moodle.Answers["core_message_message_search_users"] = _ => LabFixtures.Response("core_message_message_search_users");
            moodle.Answers["core_message_get_user_contacts"] = _ => LabFixtures.Response("core_message_get_user_contacts");
            moodle.Answers["core_message_get_contact_requests"] = _ => Requests.DeepClone();
            moodle.Answers["core_user_get_course_user_profiles"] = _ => Profiles.DeepClone();
            moodle.Answers["core_message_get_conversation_between_users"] = fields => fields["otheruserid"] == "6"
                ? LabFixtures.Response("core_message_get_conversation_between_users")
                : LabForums.Error("invalidrecord");
        }

        public CampusVirtualApp App { get; }

        public Dictionary<string, JsonNode> Overrides { get; } = [];

        public HashSet<long> Blocked { get; } = [];

        public JsonNode Requests { get; set; } = new JsonArray();

        public JsonNode Profiles { get; set; } = LabFixtures.Response("core_user_get_course_user_profiles");

        public void Dispose() => App.Dispose();
    }

    private static Task<HttpResponseMessage> Send(CampusVirtualApp app, CampusVirtualApp.Student student, HttpMethod method, string path, object? body = null) =>
        app.Accounts.Send(method, path, body, student.AccessToken);

    [PostgresFact]
    public async Task Conversations_come_with_their_people_unread_counts_and_staff()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var page = await lab.App.Read<ChatConversationPage>(await lab.App.Get(student, "/me/campus-virtual/conversations"));
        var unread = await lab.App.Read<ChatConversationPage>(await lab.App.Get(student, "/me/campus-virtual/conversations?filter=unread"));
        var starred = await lab.App.Read<ChatConversationPage>(await lab.App.Get(student, "/me/campus-virtual/conversations?filter=starred"));

        Assert.Equal(new ChatUnreadCounts(2, 1, 0, 0), page.Unread);
        var teacher = page.Conversations.Single(c => c.Id == "7");
        Assert.Equal((ChatChannel.CampusVirtual, ChatConversationKind.Private, "Teodora Testescu", 2, true), (teacher.Channel, teacher.Kind, teacher.Title,
            teacher.Unread, teacher.CanSend));
        Assert.NotEmpty(Assert.Single(teacher.Members).StaffIn); // a contact of the student's courses
        Assert.Equal(("CTIEN4.1", ChatConversationKind.Group), (page.Conversations.Single(c => c.Id == "5").Title, page.Conversations.Single(c => c.Id == "5").Kind));
        Assert.Equal(ChatConversationKind.Self, page.Conversations.Single(c => c.Id == "1").Kind);
        Assert.Equal(["7", "5", "9"], unread.Conversations.Select(c => c.Id));
        Assert.Equal(["8", "1"], starred.Conversations.Select(c => c.Id));
        Assert.All(lab.App.Moodle.CallsOf("core_message_get_conversations"), c => Assert.Equal("3", c.Fields["userid"])); // the student's own
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.App.Get(student, "/me/campus-virtual/conversations?filter=everything")).StatusCode);
    }

    [PostgresFact]
    public async Task A_conversation_reads_oldest_first_and_opening_marks_it_read_on_campus_virtual()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var detail = await lab.App.Read<ChatConversationDetail>(await lab.App.Get(student, "/me/campus-virtual/conversations/7"));

        Assert.Equal(20, detail.Messages.Count);
        Assert.True(detail.More);
        Assert.Equal(detail.Messages.Select(m => m.SentAt).Order(), detail.Messages.Select(m => m.SentAt));
        Assert.All(detail.Messages, m => Assert.DoesNotContain("<p>", m.Text, StringComparison.Ordinal));
        Assert.Empty(lab.App.Moodle.CallsOf("core_message_mark_all_conversation_messages_as_read")); // reading alone doesn't

        Assert.Equal(HttpStatusCode.NoContent, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/7/read")).StatusCode);
        var read = Assert.Single(lab.App.Moodle.CallsOf("core_message_mark_all_conversation_messages_as_read")).Fields;
        Assert.Equal(("3", "7"), (read["userid"], read["conversationid"]));
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/conversations/999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/999/read")).StatusCode);
    }

    [PostgresFact]
    public async Task Sending_is_checked_first_and_answers_the_conversation()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var sent = await lab.App.Read<ChatConversationDetail>(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/7/messages",
            new { text = "  O întrebare despre laborator 😀  " }));
        var call = Assert.Single(lab.App.Moodle.CallsOf("core_message_send_messages_to_conversation")).Fields;
        Assert.Equal(("7", "O întrebare despre laborator 😀", "2"), (call["conversationid"], call["messages[0][text]"], call["messages[0][textformat]"]));
        Assert.Equal("7", sent.Conversation.Id);

        // Refused before anything is sent: empty, over 4096 bytes, a conversation Moodle says doesn't take messages.
        async Task<string?> KindOf(object body)
        {
            var (_, _, problem) = await CampusVirtualApp.ProblemOf(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/7/messages", body));
            return problem.GetProperty("inputProblems")[0].GetProperty("kind").GetString();
        }

        Assert.Equal("empty", await KindOf(new { text = " " }));
        Assert.Equal("tooLong", await KindOf(new { text = new string('ș', 2049) }));
        var closed = LabFixtures.Response("core_message_get_conversations")["conversations"]!.AsArray().First(c => c!["id"]!.ToString() == "7")!.DeepClone();
        closed["cansendmessagetoconversation"] = false;
        lab.Overrides["7"] = closed;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/7/messages",
            new { text = "Hello" })).StatusCode);
        Assert.Single(lab.App.Moodle.CallsOf("core_message_send_messages_to_conversation"));
    }

    [PostgresFact]
    public async Task A_first_message_goes_only_to_someone_the_student_may_message()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var started = await lab.App.Read<ChatConversationDetail>(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations",
            new { userId = "6", text = "Bună ziua!" }));
        var call = Assert.Single(lab.App.Moodle.CallsOf("core_message_send_instant_messages")).Fields;
        Assert.Equal(("6", "Bună ziua!", "2"), (call["messages[0][touserid]"], call["messages[0][text]"], call["messages[0][textformat]"]));
        Assert.Equal("8", started.Conversation.Id); // the conversation Moodle put it in

        // Contacts only, and not a contact: 409, nothing sent. An unsent message comes back with errormessage: 422.
        Assert.Equal(HttpStatusCode.Conflict, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations",
            new { userId = "4", text = "Hi" })).StatusCode);
        Assert.Single(lab.App.Moodle.CallsOf("core_message_send_instant_messages"));
        lab.App.Moodle.Answers["core_message_send_instant_messages"] = _ => new JsonArray(new JsonObject
        {
            ["msgid"] = -1,
            ["text"] = "Hi",
            ["errormessage"] = "Nu puteți trimite mesaje acestui utilizator.",
        });
        var (status, type, _) = await CampusVirtualApp.ProblemOf(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations",
            new { userId = "6", text = "Hi" }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused"), (status, type));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations",
            new { userId = "nobody", text = "Hi" })).StatusCode);
    }

    [PostgresFact]
    public async Task Star_mute_and_delete_act_on_the_students_own_conversation_only()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        Assert.Equal(HttpStatusCode.OK, (await Send(lab.App, student, HttpMethod.Put, "/me/campus-virtual/conversations/7/star")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(lab.App, student, HttpMethod.Delete, "/me/campus-virtual/conversations/7/mute")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(lab.App, student, HttpMethod.Delete, "/me/campus-virtual/conversations/7")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(lab.App, student, HttpMethod.Put, "/me/campus-virtual/conversations/999/star")).StatusCode);

        Assert.Equal(("3", "7"), (lab.App.Moodle.CallsOf("core_message_set_favourite_conversations").Single().Fields["userid"],
            lab.App.Moodle.CallsOf("core_message_set_favourite_conversations").Single().Fields["conversations[0]"]));
        Assert.Equal("7", lab.App.Moodle.CallsOf("core_message_unmute_conversations").Single().Fields["conversationids[0]"]);
        Assert.Equal("7", lab.App.Moodle.CallsOf("core_message_delete_conversations_by_id").Single().Fields["conversationids[0]"]);
    }

    [PostgresFact]
    public async Task People_come_staff_first_and_a_card_has_the_email_where_one_can_be_found()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var found = await lab.App.Read<ChatPeople>(await lab.App.Get(student, "/me/campus-virtual/people?q=Testescu"));
        Assert.Equal("Teodora Testescu", found.People[0].FullName);
        Assert.NotEmpty(found.People[0].StaffIn);
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.App.Get(student, "/me/campus-virtual/people?q=a")).StatusCode);

        // The email the profile shows course participants; the shared courses; the conversation with them.
        var ta = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/6"));
        Assert.Equal(("ta1@example.invalid", (ChatEmailSource?)ChatEmailSource.CampusVirtual, "8"), (ta.Email, ta.EmailSource, ta.ConversationId));
        Assert.Contains(ta.Courses, c => c.CourseId == 3 && c.Roles.Contains("teacher"));

        // Moodle hides it (UPT): the course's own text, next to her name; else none.
        foreach (var profile in lab.Profiles.AsArray())
        {
            profile!.AsObject().Remove("email");
        }

        lab.App.Moodle.Answers["core_course_get_courses_by_field"] = _ =>
        {
            var all = LabFixtures.Response("core_course_get_courses_by_field");
            all["courses"]![0]!["summary"] = "<p>Titular: Prof. dr. Teodora TESTESCU — teodora.testescu@example.invalid</p>";
            return all;
        };
        lab.App.Accounts.App.Services.GetRequiredService<CampusVirtualKept>().Forget(student.Id); // a course's text is kept for ten minutes
        var teacher = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/5"));
        var noEmail = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/6"));
        Assert.Equal(("teodora.testescu@example.invalid", (ChatEmailSource?)ChatEmailSource.CourseText), (teacher.Email, teacher.EmailSource));
        Assert.Equal((null, (ChatEmailSource?)null), (noEmail.Email, noEmail.EmailSource));
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/people/999")).StatusCode);
    }

    [PostgresFact]
    public async Task A_teachers_card_takes_the_address_of_their_staff_page_on_an_exact_unique_name_match()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        foreach (var profile in lab.Profiles.AsArray())
        {
            profile!.AsObject().Remove("email"); // Moodle hides them, as at UPT
        }

        StaffPagesFixture.Serve(lab.App.Moodle);
        await using (var scope = lab.App.Accounts.App.Services.CreateAsyncScope())
        {
            var refresher = scope.ServiceProvider.GetRequiredService<StaffDirectoryRefresher>();
            Assert.Equal(["cs", "aut"], await refresher.RefreshDueAsync(CancellationToken.None));
        }

        try
        {
            // "Teodora Testescu" on Campus Virtual is "Teodora TESTESCU" on cs.upt.ro, with one address.
            var teacher = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/5"));
            Assert.Equal(("teodora.testescu@cs.upt.ro", (ChatEmailSource?)ChatEmailSource.StaffPage), (teacher.Email, teacher.EmailSource));
            Assert.Equal([new ChatStaffPage(StaffPages.Cs.Name, "https://cs.upt.ro/people/profile/teodora-testescu")], teacher.StaffPages);

            // The TA is on both sites with two addresses: none, and the pages to look him up on.
            var ta = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/6"));
            Assert.Equal((null, (ChatEmailSource?)null), (ta.Email, ta.EmailSource));
            Assert.Equal(["https://cs.upt.ro/people/academic-staff", "https://www.aut.upt.ro/cadre_titulare.php"], ta.StaffPages.Select(p => p.Url));

            // A classmate is never looked up.
            var classmate = await lab.App.Read<ChatPersonDetail>(await lab.App.Get(student, "/me/campus-virtual/people/4"));
            Assert.Equal((null, 0), (classmate.Email, classmate.StaffPages.Count));
        }
        finally
        {
            await using var db = factory.CreateDbContext();
            await db.StaffDirectory.ExecuteDeleteAsync(); // the directory is shared by every test of this class
        }
    }

    [PostgresFact]
    public async Task Contacts_requests_and_blocking()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var contacts = await lab.App.Read<ChatPeople>(await lab.App.Get(student, "/me/campus-virtual/contacts"));
        Assert.Equal(["Șerban Testoiu", "Teodora Testescu"], contacts.People.Select(p => p.FullName));

        // A request to someone who isn't a contact; none to someone who is.
        await lab.App.Read<ChatPersonDetail>(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/contact-requests", new { userId = "4" }));
        Assert.Equal(("3", "4"), (lab.App.Moodle.CallsOf("core_message_create_contact_request").Single().Fields["userid"],
            lab.App.Moodle.CallsOf("core_message_create_contact_request").Single().Fields["requesteduserid"]));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/contact-requests", new { userId = "5" }))
            .StatusCode);

        // Answering: only a request the student received.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/contact-requests/4/accept")).StatusCode);
        lab.Requests = new JsonArray(new JsonObject
        {
            ["id"] = 4,
            ["fullname"] = "Șerban Testoiu",
            ["iscontact"] = false,
            ["isblocked"] = false,
            ["contactrequests"] = new JsonArray(new JsonObject { ["id"] = 1, ["userid"] = 4, ["requesteduserid"] = 3, ["timecreated"] = 1796650000 }),
        });
        var requests = await lab.App.Read<List<ChatContactRequest>>(await lab.App.Get(student, "/me/campus-virtual/contact-requests"));
        Assert.Equal(("4", true), (requests.Single().From.Id, requests.Single().At is not null));
        await lab.App.Read<ChatPersonDetail>(await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/contact-requests/4/accept"));
        var accepted = lab.App.Moodle.CallsOf("core_message_confirm_contact_request").Single().Fields;
        Assert.Equal(("4", "3"), (accepted["userid"], accepted["requesteduserid"]));

        await lab.App.Read<ChatPersonDetail>(await Send(lab.App, student, HttpMethod.Put, "/me/campus-virtual/people/4/block"));
        Assert.Equal(("3", "4"), (lab.App.Moodle.CallsOf("core_message_block_user").Single().Fields["userid"],
            lab.App.Moodle.CallsOf("core_message_block_user").Single().Fields["blockeduserid"]));

        // Teaching staff may message anyone (canmessageevenifblocked): Moodle would answer a block as done and change
        // nothing, so none is sent.
        var (status, type, _) = await CampusVirtualApp.ProblemOf(await Send(lab.App, student, HttpMethod.Put, "/me/campus-virtual/people/5/block"));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-cannot-block-staff"), (status, type));
        Assert.Single(lab.App.Moodle.CallsOf("core_message_block_user"));
    }

    [PostgresFact]
    public async Task Reading_a_conversation_brings_the_messages_badge_to_campus_virtuals_count_at_once()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var counts = new JsonObject { ["favourites"] = 0, ["types"] = new JsonObject { ["1"] = 2, ["2"] = 1, ["3"] = 0 } };
        lab.App.Moodle.Answers["core_message_get_unread_conversation_counts"] = _ => counts.DeepClone();
        await using (var scope = lab.App.Accounts.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(student.Id, PollChecks.Messages, CancellationToken.None);
        }

        Assert.Equal(3, (await lab.App.Read<CampusVirtualUnread>(await lab.App.Get(student, "/me/campus-virtual/unread"))).Messages);

        counts["types"]!["1"] = 1; // as Moodle counts right after one of the two is marked read (measured on the lab)
        Assert.Equal(HttpStatusCode.NoContent, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/conversations/7/read")).StatusCode);
        Assert.Equal(2, (await lab.App.Read<CampusVirtualUnread>(await lab.App.Get(student, "/me/campus-virtual/unread"))).Messages);
    }

    /// <summary>Campus Virtual counts an unread conversation the student starred as starred only, no longer by its kind (measured on
    /// the lab): the badge has it all the same.</summary>
    [PostgresFact]
    public async Task An_unread_starred_conversation_counts_on_the_messages_badge()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.App.Moodle.Answers["core_message_get_unread_conversation_counts"] = _ =>
            new JsonObject { ["favourites"] = 1, ["types"] = new JsonObject { ["1"] = 0, ["2"] = 1, ["3"] = 0 } };
        lab.App.Moodle.Answers["core_message_get_conversations"] = _ => new JsonObject { ["conversations"] = new JsonArray() }; // the counts alone say so
        await using (var scope = lab.App.Accounts.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(student.Id, PollChecks.Messages, CancellationToken.None);
        }

        Assert.Equal(2, (await lab.App.Read<CampusVirtualUnread>(await lab.App.Get(student, "/me/campus-virtual/unread"))).Messages);
    }

    [PostgresFact]
    public async Task The_courses_list_says_when_the_student_last_visited_each_course()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        await lab.App.Get(student, "/me/campus-virtual/courses/3/contents");

        Assert.Equal(HttpStatusCode.NoContent, (await Send(lab.App, student, HttpMethod.Post, "/me/campus-virtual/courses/3/visits")).StatusCode);
        var list = await lab.App.Read<CampusVirtualCourseList>(await lab.App.Get(student, "/me/campus-virtual/courses"));

        var courses = list.Groups.SelectMany(g => g.Courses).ToList();
        Assert.NotNull(courses.Single(c => c.Id == 3).LastVisitAt);
        Assert.Null(courses.Single(c => c.Id == 5).LastVisitAt);
    }
}
