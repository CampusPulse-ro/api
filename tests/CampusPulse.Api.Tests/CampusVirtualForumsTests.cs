using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.Timetable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The lab's forums, choices and group choice (C1, <c>Fixtures/Moodle</c>; fictional people and content).</summary>
public static class LabForums
{
    /// <summary>The lab's forum ids and the discussions fixture recorded for each.</summary>
    private static readonly Dictionary<string, string> DiscussionLabels = new()
    {
        ["13"] = "general",
        ["17"] = "qanda",
        ["8"] = "single",
        ["15"] = "eachuser",
        ["10"] = "blog",
        ["16"] = "groups",
        ["12"] = "graded",
        ["1"] = "news",
    };

    public static JsonObject Error(string code) => new() { ["exception"] = "moodle_exception", ["errorcode"] = code, ["message"] = "…" };

    /// <summary>The posts of the lab's discussions by id, as <c>mod_forum_get_discussion_posts</c> answers them.</summary>
    public static Dictionary<long, JsonNode> Posts() => new()
    {
        [15] = LabFixtures.Response("mod_forum_get_discussion_posts", "general: thread with attachment and replies"),
        [47] = LabFixtures.Response("mod_forum_get_discussion_posts", "the new discussion"),
        [24] = LabFixtures.Response("mod_forum_get_discussion_posts", "qanda before posting"),
    };

    /// <summary>The course groups a student is in, as Moodle lists them.</summary>
    public static JsonObject UserGroups(params (long Id, string Name, long Course)[] groups) => new()
    {
        ["groups"] = new JsonArray([.. groups.Select(g => new JsonObject { ["id"] = g.Id, ["name"] = g.Name, ["description"] = "", ["courseid"] = g.Course })]),
        ["warnings"] = new JsonArray(),
    };

    /// <summary>Makes <paramref name="moodle"/> answer the lab's forums and choices (on top of <see cref="LabFixtures.Use"/>);
    /// <paramref name="posts"/> and <paramref name="forums"/> may be changed by a test.</summary>
    public static void Use(FakeMoodle moodle, Dictionary<long, JsonNode> posts, JsonArray forums)
    {
        static HashSet<long> Ids(IReadOnlyDictionary<string, string> fields, string name) =>
            [.. fields.Where(f => f.Key.StartsWith(name + "[", StringComparison.Ordinal)).Select(f => long.Parse(f.Value))];

        moodle.Answers["mod_forum_get_forums_by_courses"] = fields =>
        {
            var courses = Ids(fields, "courseids");
            return new JsonArray([.. forums.Where(f => courses.Contains((long)f!["course"]!)).Select(f => f!.DeepClone())]);
        };
        moodle.Answers["mod_forum_get_forum_access_information"] = _ => LabFixtures.Response("mod_forum_get_forum_access_information");
        moodle.Answers["mod_forum_can_add_discussion"] = fields => fields["forumid"] == "13"
            ? LabFixtures.Response("mod_forum_can_add_discussion")
            : new JsonObject { ["status"] = false, ["canpindiscussions"] = false, ["cancreateattachment"] = false, ["warnings"] = new JsonArray() };
        moodle.Answers["mod_forum_get_forum_discussions"] = fields => DiscussionLabels.TryGetValue(fields["forumid"], out var label)
            ? LabFixtures.Response("mod_forum_get_forum_discussions", label)
            : new JsonObject { ["discussions"] = new JsonArray(), ["warnings"] = new JsonArray() };
        moodle.Answers["mod_forum_get_discussion_posts"] = fields =>
            posts.TryGetValue(long.Parse(fields["discussionid"]), out var answer) ? answer.DeepClone() : Error("invalidrecord");
        moodle.Answers["mod_forum_get_discussion_post"] = fields =>
        {
            var id = long.Parse(fields["postid"]);
            var post = posts.Values.SelectMany(p => p["posts"]!.AsArray()).FirstOrDefault(p => (long)p!["id"]! == id);
            return post is null ? Error("invalidrecord") : new JsonObject { ["post"] = post.DeepClone(), ["warnings"] = new JsonArray() };
        };
        moodle.Answers["mod_choice_get_choices_by_courses"] = fields =>
        {
            var all = LabFixtures.Response("mod_choice_get_choices_by_courses");
            var courses = Ids(fields, "courseids");
            var list = all["choices"]!.AsArray();
            foreach (var choice in list.Where(c => !courses.Contains((long)c!["course"]!)).ToList())
            {
                list.Remove(choice);
            }

            return all;
        };
        moodle.Answers["mod_choice_get_choice_options"] = fields => fields["choiceid"] switch
        {
            "4" => LabFixtures.Response("mod_choice_get_choice_options", "open"),
            "5" => LabFixtures.Response("mod_choice_get_choice_options", "answered"),
            _ => LabFixtures.Response("mod_choice_get_choice_options", "closed"),
        };
        moodle.Answers["mod_choice_get_choice_results"] = fields => fields["choiceid"] switch
        {
            "4" => LabFixtures.Response("mod_choice_get_choice_results", "open"),
            "5" => LabFixtures.Response("mod_choice_get_choice_results", "answered"),
            _ => LabFixtures.Response("mod_choice_get_choice_results", "closed"),
        };
        moodle.Answers["mod_choicegroup_get_choicegroup_options"] = _ => LabFixtures.Response("mod_choicegroup_get_choicegroup_options");
        moodle.Answers["core_group_get_course_user_groups"] = _ => UserGroups((1, "CTIEN4.1", 3));
    }

    /// <summary>The lab's C1 forums (<c>mod_forum_get_forums_by_courses</c>).</summary>
    public static JsonArray Forums() => LabFixtures.Response("mod_forum_get_forums_by_courses").AsArray();
}

/// <summary>Lab-slot names, timetable clashes, the composer's HTML, choice states and Moodle's choice refusals.</summary>
public sealed class CampusVirtualForumRulesTests
{
    [Theory]
    [InlineData("Tuesday 16:00-18:00", DayOfWeek.Tuesday, "16:00", "18:00")]
    [InlineData("[DSA] - Tuesday 18:00 - 20:00", DayOfWeek.Tuesday, "18:00", "20:00")]
    [InlineData("Optional A - Tuesday 16:00", DayOfWeek.Tuesday, "16:00", null)]
    [InlineData("Marți 16-18", DayOfWeek.Tuesday, "16:00", "18:00")]
    [InlineData("Grupa 2-3 Joi 8:30 – 10", DayOfWeek.Thursday, "08:30", "10:00")]
    [InlineData("Sâmbătă 9.00-11.00", DayOfWeek.Saturday, "09:00", "11:00")]
    [InlineData("Lab CTIEN4.1 Miercuri, 12:00 până la 14:00", DayOfWeek.Wednesday, "12:00", "14:00")]
    [InlineData("Vineri", DayOfWeek.Friday, null, null)]
    [InlineData("Thursday 25:00-26:00", DayOfWeek.Thursday, null, null)]
    public void A_slot_is_read_from_an_options_name(string text, DayOfWeek day, string? start, string? end)
    {
        var slot = ChoiceSlots.Parse(text);

        Assert.Equal(new CampusVirtualSlot(day, start is null ? null : TimeOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture),
            end is null ? null : TimeOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture)), slot);
    }

    [Theory]
    [InlineData("January 20")]
    [InlineData("Yes")]
    [InlineData("Satellite 16:00")]
    public void A_name_without_a_weekday_has_no_slot(string text) => Assert.Null(ChoiceSlots.Parse(text));

    [Fact]
    public void A_slot_clashes_only_with_other_courses_at_that_time()
    {
        var tuesday = new DateOnly(2026, 12, 8);
        OccurrenceResponse Class(DateOnly date, string start, string end, string subject, long course) => new(date, 11, TimeOnly.Parse(start,
            System.Globalization.CultureInfo.InvariantCulture), TimeOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture), Guid.NewGuid(),
            subject, null, $"https://cv.upt.ro/course/view.php?id={course}", [ActivityKind.Lab], "A204", null, null, null, false, null, null);
        List<OccurrenceResponse> timetable =
        [
            Class(tuesday, "17:00", "19:00", "Databases", 99),
            Class(tuesday.AddDays(7), "17:00", "19:00", "Databases", 99),
            Class(tuesday, "16:00", "18:00", "Distributed systems", 3),
            Class(tuesday, "18:00", "20:00", "Compilers", 98),
            Class(tuesday.AddDays(1), "16:00", "18:00", "Networks", 97),
        ];

        var clashes = ChoiceSlots.Clashes(ChoiceSlots.Parse("Tuesday 16:00-18:00"), timetable, 3);

        Assert.Equal([("Databases", new TimeOnly(17, 0))], clashes.Select(c => (c.Subject, c.StartsAt)));
        Assert.Empty(ChoiceSlots.Clashes(ChoiceSlots.Parse("Vineri"), timetable, 3));
        Assert.Equal(2, ChoiceSlots.Clashes(ChoiceSlots.Parse("Tuesday 17:30"), timetable, 3).Count); // no end: two hours
    }

    [Fact]
    public void The_composer_sends_its_own_simple_html_or_plain_text_as_paragraphs()
    {
        Assert.Equal("<p>Hello <b>there</b></p>", Forums.MessageHtml("<p>Hello <b>there</b><script>alert(1)</script><img src=x onerror=y></p>"));
        Assert.Equal("<p><a href=\"https://example.org\">site</a></p>", Forums.MessageHtml("<p><a href=\"https://example.org\" onclick=\"x\">site</a></p>"));
        Assert.Equal("<p><a>bad</a></p>", Forums.MessageHtml("<p><a href=\"javascript:alert(1)\">bad</a></p>"));
        Assert.Equal("<p>Line 1</p><p>a &lt; b</p>", Forums.MessageHtml("Line 1\n\na < b"));
        Assert.Equal("", Forums.MessageHtml("<p> </p><script>x</script>"));
        Assert.Equal("", Forums.MessageHtml("   \n "));
        Assert.Equal("<p>x &lt;y&gt; z</p>", Forums.MessageHtml("x <y> z")); // not a tag the composer makes: text, escaped
    }

    [Fact]
    public void An_excerpt_is_the_start_of_a_post_cut_at_a_word()
    {
        Assert.Equal("Exam on 20 January.", Forums.Excerpt("<p>Exam on <b>20 January</b>.</p>"));
        var long_ = Forums.Excerpt("<p>" + string.Join(' ', Enumerable.Repeat("word", 100)) + "</p>", 30);
        Assert.Equal("word word word word word word…", long_);
    }

    [Fact]
    public void A_choice_is_open_between_its_dates()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(CampusVirtualChoiceState.Open, CampusVirtualChoices.StateOf(null, null, now));
        Assert.Equal(CampusVirtualChoiceState.NotOpen, CampusVirtualChoices.StateOf(now.AddHours(1), null, now));
        Assert.Equal(CampusVirtualChoiceState.Closed, CampusVirtualChoices.StateOf(null, now.AddHours(-1), now));
        Assert.Equal(CampusVirtualChoiceState.Open, CampusVirtualChoices.StateOf(now.AddHours(-1), now.AddHours(1), now));
    }

    [Fact]
    public void Moodles_choice_refusals_become_problems()
    {
        Assert.Equal(new ChoiceRefusal(null, true, 10, null), ChoiceRefusal.Of(new MoodleErrorException("choicefull", null), [10]));
        Assert.Equal(new ChoiceRefusal(null, true, null, null), ChoiceRefusal.Of(new MoodleErrorException("choicegroupfull", null), [1, 2]));
        Assert.Equal(CampusVirtualNotEditable.Closed, ChoiceRefusal.Of(new MoodleErrorException("expired", null), [])!.Reason);
        Assert.Equal(CampusVirtualNotEditable.NotOpen, ChoiceRefusal.Of(new MoodleErrorException("notopenyet", null), [])!.Reason);
        Assert.Equal(CampusVirtualNotEditable.NotAllowed, ChoiceRefusal.Of(new MoodleErrorException("missingrequiredcapability", null), [])!.Reason);
        Assert.Null(ChoiceRefusal.Of(new MoodleErrorException("dmlwriteexception", null), []));
    }
}

/// <summary>The functions that take another user's id or any comment area go out only in their safe shape, and a write's
/// bare list is a refusal only when it lists warnings.</summary>
public sealed class MoodleClientForumGuardTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly MoodleSession Session = new(Guid.Parse("01938a4b-0000-7000-8000-000000000002"), Token);

    private static (MoodleClient Client, FakeMoodle Moodle) Make()
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        return (client, moodle);
    }

    [Fact]
    public async Task Functions_that_take_a_user_or_an_area_go_out_only_in_their_safe_shape()
    {
        var (client, moodle) = Make();
        moodle.Answers["mod_choicegroup_get_choicegroup_options"] = _ => new JsonObject { ["options"] = new JsonArray(), ["warnings"] = new JsonArray() };
        var none = CancellationToken.None;

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(Session, MoodleFunctions.ChoiceGroupOptions,
            new MoodleParams().Add("choicegroupid", 1), none)); // always with the user id the helper puts there
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(Session, MoodleFunctions.ActivityAllowedGroups,
            new MoodleParams().Add("cmid", 152).Add("userid", 4), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(Session, MoodleFunctions.Comments, new MoodleParams()
            .Add("contextlevel", "module").Add("instanceid", 5).Add("component", "mod_data").Add("area", "database_entry").Add("itemid", 1), none));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(Session, MoodleFunctions.AddComments, new MoodleParams()
            .Add("comments[0][contextlevel]", "module").Add("comments[0][instanceid]", 5).Add("comments[0][component]", "assignsubmission_comments")
            .Add("comments[0][area]", "submission_comments").Add("comments[0][itemid]", 1).Add("comments[0][content]", "a")
            .Add("comments[1][content]", "b"), none));
        Assert.Empty(moodle.Calls);

        await client.ReadChoiceGroupOptionsAsync(Session, 1, 3301, none);
        Assert.Equal("3301", Assert.Single(moodle.Calls).Fields["userid"]);
    }

    [Fact]
    public async Task A_bare_list_from_a_write_is_a_refusal_only_when_it_lists_warnings()
    {
        var (client, moodle) = Make();
        var area = new MoodleParams().Add("comments[0][contextlevel]", "module").Add("comments[0][instanceid]", 5)
            .Add("comments[0][component]", "assignsubmission_comments").Add("comments[0][area]", "submission_comments")
            .Add("comments[0][itemid]", 1).Add("comments[0][content]", "Thanks");
        moodle.Answers["core_comment_add_comments"] = _ => new JsonArray(new JsonObject { ["id"] = 7, ["content"] = "<p>Thanks</p>", ["userid"] = 3301 });
        moodle.Answers["core_comment_delete_comments"] = _ => new JsonArray(new JsonObject
        {
            ["item"] = "comment",
            ["itemid"] = 7,
            ["warningcode"] = "nopermissions",
            ["message"] = "You can't delete this comment.",
        });

        var added = await client.WriteAsync(Session, MoodleFunctions.AddComments, area, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<MoodleWriteRefusedException>(() =>
            client.WriteAsync(Session, MoodleFunctions.DeleteComments, new MoodleParams().AddList("comments", [7]), CancellationToken.None));

        Assert.Equal(7, added[0].GetProperty("id").GetInt32());
        Assert.Equal(["comment"], refused.Reasons);
    }
}

/// <summary>Forums and announcements against the lab's recorded answers.</summary>
public sealed class CampusVirtualForumApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private sealed class Lab : IDisposable
    {
        public Lab(PostgresAppFactory factory)
        {
            App = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
            LabFixtures.Use(App.Moodle);
            LabForums.Use(App.Moodle, Posts, Forums);
        }

        public CampusVirtualApp App { get; }

        public Dictionary<long, JsonNode> Posts { get; } = LabForums.Posts();

        public JsonArray Forums { get; } = LabForums.Forums();

        public long Now => App.Accounts.Clock.GetUtcNow().ToUnixTimeSeconds();

        public void Dispose() => App.Dispose();
    }

    private static JsonObject PostIn(JsonNode discussion, long postId) =>
        discussion["posts"]!.AsArray().Single(p => (long)p!["id"]! == postId)!.AsObject();

    [PostgresFact]
    public async Task A_forum_says_what_the_student_may_do_there()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var general = await lab.App.Read<CampusVirtualForum>(await lab.App.Get(student, "/me/campus-virtual/forums/149"));
        var news = await lab.App.Read<CampusVirtualForum>(await lab.App.Get(student, "/me/campus-virtual/forums/38"));

        Assert.Equal((13L, 3L, CampusVirtualForumKind.General, true, true, true, 1, false), (general.Id, general.CourseId, general.Kind,
            general.CanStartDiscussion, general.CanReply, general.CanAttach, general.MaxAttachments, general.Tracked));
        Assert.Equal(new CampusVirtualForumCompletion(0, 0, 1), general.Completion);
        Assert.Equal((CampusVirtualForumKind.News, false, (long?)512000, true), (news.Kind, news.CanStartDiscussion, news.MaxBytes, news.ByEmail));
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/forums/48")).StatusCode); // a resource
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/forums/99999")).StatusCode);
    }

    [PostgresFact]
    public async Task A_discussion_comes_oldest_first_with_its_files_proxied_and_opening_it_marks_it_read()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        // A reply posted a minute after the student connected, and the discussion changed then.
        PostIn(lab.Posts[15], 20)["timecreated"] = lab.Now + 60;
        var listed = LabFixtures.Response("mod_forum_get_forum_discussions", "general");
        var changed = listed["discussions"]!.AsArray().Single(d => (long)d!["discussion"]! == 15)!;
        (changed["timemodified"], changed["usermodified"]) = (lab.Now + 60, 6); // by the teaching assistant
        lab.App.Moodle.Answers["mod_forum_get_forum_discussions"] = _ => listed.DeepClone();
        lab.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(2));

        var page = await lab.App.Read<CampusVirtualDiscussionPage>(await lab.App.Get(student, "/me/campus-virtual/forums/149/discussions"));
        Assert.True(page.Discussions[0].Pinned);
        Assert.Equal([15L], page.Discussions.Where(d => d.IsNew).Select(d => d.Id));
        Assert.All(page.Discussions, d => Assert.Null(d.Unread)); // Moodle doesn't track this forum for the student

        var discussion = await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Get(student, "/me/campus-virtual/discussions/15"));
        Assert.Equal((149L, 3L, "Discussions", 1, true), (discussion.ForumCmid, discussion.CourseId, discussion.ForumName, discussion.NewCount,
            discussion.CanReply));
        Assert.Equal(discussion.Posts.Select(p => p.CreatedAt).Order(), discussion.Posts.Select(p => p.CreatedAt));
        var first = discussion.Posts[0];
        Assert.Equal((null, false, false), (first.ParentId, first.Own, first.AuthorIsStaff));
        Assert.Equal("diagram.png", Assert.Single(first.Attachments).Name);
        var reply = discussion.Posts.Single(p => p.Id == 20);
        Assert.True(reply.IsNew);
        Assert.Contains(discussion.Posts, p => p.Own && p.CanEdit && p.CanDelete);
        Assert.DoesNotContain("pluginfile.php", string.Concat(discussion.Posts.Select(p => p.Html)), StringComparison.Ordinal);
        // The attachment's bare /pluginfile.php address goes to the web-service one, for this student only.
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
        lab.App.Moodle.FileBytes["/webservice/pluginfile.php/176/mod_forum/attachment/19/diagram.png?forcedownload=1"] = (png, "image/png");
        var attachment = await lab.App.Get(student, $"/me/campus-virtual/files/{first.Attachments[0].FileId}");
        Assert.Equal(png, await attachment.Content.ReadAsByteArrayAsync());

        // Opened: nothing is new any more, in the discussion or the list.
        await using (var db = factory.CreateDbContext())
        {
            Assert.True(await db.CampusVirtualDiscussionReads.AnyAsync(r => r.UserId == student.Id && r.DiscussionId == 15));
        }

        lab.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        var again = await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Get(student, "/me/campus-virtual/discussions/15"));
        Assert.Equal(0, again.NewCount);
        page = await lab.App.Read<CampusVirtualDiscussionPage>(await lab.App.Get(student, "/me/campus-virtual/forums/149/discussions"));
        Assert.DoesNotContain(page.Discussions, d => d.IsNew);
    }

    [PostgresFact]
    public async Task Where_Moodle_tracks_read_posts_its_unread_state_is_used()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.Forums.Single(f => (long)f!["id"]! == 13)!["istracked"] = true;
        PostIn(lab.Posts[15], 20)["unread"] = true; // an old post, unread on Campus Virtual
        var listed = LabFixtures.Response("mod_forum_get_forum_discussions", "general");
        listed["discussions"]!.AsArray().Single(d => (long)d!["discussion"]! == 15)!["numunread"] = 1;
        lab.App.Moodle.Answers["mod_forum_get_forum_discussions"] = _ => listed.DeepClone();

        var page = await lab.App.Read<CampusVirtualDiscussionPage>(await lab.App.Get(student, "/me/campus-virtual/forums/149/discussions"));
        var discussion = await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Get(student, "/me/campus-virtual/discussions/15"));

        Assert.Equal((1, true), (page.Discussions.Single(d => d.Id == 15).Unread, page.Discussions.Single(d => d.Id == 15).IsNew));
        Assert.Equal([20L], discussion.Posts.Where(p => p.IsNew).Select(p => p.Id));
        Assert.True(discussion.Tracked);
    }

    [PostgresFact]
    public async Task A_qanda_discussion_says_the_student_must_post_to_see_the_replies()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var before = await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Get(student, "/me/campus-virtual/discussions/24"));
        lab.Posts[24] = LabFixtures.Response("mod_forum_get_discussion_posts", "qanda right after posting");
        var after = await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Get(student, "/me/campus-virtual/discussions/24"));

        Assert.Equal((CampusVirtualForumKind.QAndA, true), (before.Kind, before.MustPostToSeeReplies));
        Assert.False(after.MustPostToSeeReplies);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/discussions/999")).StatusCode);
    }

    private static MultipartFormDataContent Form(string? subject, string message, params (string Name, byte[] Bytes)[] files)
    {
        var form = new MultipartFormDataContent();
        if (subject is not null)
        {
            form.Add(new StringContent(subject, Encoding.UTF8), "subject");
        }

        form.Add(new StringContent(message, Encoding.UTF8), "message");
        if (files.Length > 0)
        {
            form.Add(new StringContent(System.Text.Json.JsonSerializer.Serialize(files.Select(f => new { name = f.Name, bytes = f.Bytes.Length })),
                Encoding.UTF8), "files");
            foreach (var (name, bytes) in files)
            {
                var part = new ByteArrayContent(bytes);
                part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(part, "file", name);
            }
        }

        return form;
    }

    private static Task<HttpResponseMessage> Post(CampusVirtualApp app, CampusVirtualApp.Student student, string path, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        return app.Accounts.Client.SendAsync(request);
    }

    [PostgresFact]
    public async Task A_new_discussion_is_checked_then_sent_with_its_attachment_and_read_again()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.App.Moodle.Answers["mod_forum_add_discussion"] = _ => LabFixtures.Response("mod_forum_add_discussion");
        var png = Enumerable.Range(0, 2048).Select(i => (byte)i).ToArray();

        // Over the forum's one attachment, a missing subject, nothing to say: 400, nothing uploaded or sent.
        var refused = await Post(lab.App, student, "/me/campus-virtual/forums/149/discussions", Form(null, " ", ("a.png", png), ("b.png", png)));
        var (status, type, body) = await CampusVirtualApp.ProblemOf(refused);
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        Assert.Equal(["subject", "empty", "tooMany"], body.GetProperty("inputProblems").EnumerateArray().Select(p => p.GetProperty("kind").GetString()));
        // The news forum takes no discussion from a student: 409.
        Assert.Equal(HttpStatusCode.Conflict, (await Post(lab.App, student, "/me/campus-virtual/forums/38/discussions", Form("Hi", "Hello"))).StatusCode);
        Assert.Empty(lab.App.Moodle.CallsOf("upload"));
        Assert.Empty(lab.App.Moodle.CallsOf("mod_forum_add_discussion"));

        var ok = await Post(lab.App, student, "/me/campus-virtual/forums/149/discussions",
            Form("Question about lab 2", "<p>See <b>this</b><script>alert(1)</script></p>", ("screenshot.png", png)));
        var discussion = await lab.App.Read<CampusVirtualDiscussion>(ok);

        var sent = Assert.Single(lab.App.Moodle.CallsOf("mod_forum_add_discussion")).Fields;
        var upload = Assert.Single(lab.App.Moodle.CallsOf("upload"));
        Assert.Equal(("13", "Question about lab 2", "<p>See <b>this</b></p>", "attachmentsid"),
            (sent["forumid"], sent["subject"], sent["message"], sent["options[0][name]"]));
        Assert.Equal(upload.Fields["itemid"], sent["options[0][value]"]);
        Assert.Equal(png, upload.Files.Single().Bytes);
        Assert.Equal(47, discussion.Id);
    }

    [PostgresFact]
    public async Task Replies_edits_and_deletions_go_only_where_the_post_allows_them()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.App.Moodle.Answers["mod_forum_add_discussion_post"] = _ => LabFixtures.Response("mod_forum_add_discussion_post");
        lab.App.Moodle.Answers["mod_forum_update_discussion_post"] = _ => new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        lab.App.Moodle.Answers["mod_forum_delete_post"] = _ => new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };

        var reply = await lab.App.Read<CampusVirtualDiscussion>(await Post(lab.App, student, "/me/campus-virtual/posts/19/replies", Form(null, "Thanks!")));
        var sent = Assert.Single(lab.App.Moodle.CallsOf("mod_forum_add_discussion_post")).Fields;
        // The subject Moodle suggests for a reply, in the student's language.
        Assert.Equal(("19", "<p>Thanks!</p>", (string?)PostIn(lab.Posts[15], 19)["replysubject"]), (sent["postid"], sent["message"], sent["subject"]));
        Assert.Equal(15, reply.Id);

        // Someone else's post: no edit, no delete (409, nothing sent).
        var edit = new HttpRequestMessage(HttpMethod.Patch, "/me/campus-virtual/posts/19") { Content = JsonContent.Create(new { message = "Mine now" }) };
        edit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        Assert.Equal(HttpStatusCode.Conflict, (await lab.App.Accounts.Client.SendAsync(edit)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await lab.App.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual/posts/19", bearer: student.AccessToken))
            .StatusCode);
        Assert.Empty(lab.App.Moodle.CallsOf("mod_forum_update_discussion_post"));
        Assert.Empty(lab.App.Moodle.CallsOf("mod_forum_delete_post"));

        // The student's own reply, within the editing time.
        var ownEdit = new HttpRequestMessage(HttpMethod.Patch, "/me/campus-virtual/posts/54") { Content = JsonContent.Create(new { message = "Edited" }) };
        ownEdit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        await lab.App.Read<CampusVirtualDiscussion>(await lab.App.Accounts.Client.SendAsync(ownEdit));
        var update = Assert.Single(lab.App.Moodle.CallsOf("mod_forum_update_discussion_post")).Fields;
        Assert.Equal(("54", "<p>Edited</p>"), (update["postid"], update["message"]));
        Assert.Equal((string?)PostIn(lab.Posts[15], 54)["subject"], update["subject"]);

        var deleted = await lab.App.Read<CampusVirtualPostDeleted>(
            await lab.App.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual/posts/54", bearer: student.AccessToken));
        Assert.Equal((false, 15L), (deleted.DiscussionDeleted, deleted.Discussion!.Id));
        // A discussion's first post takes the discussion with it.
        var first = await lab.App.Read<CampusVirtualPostDeleted>(
            await lab.App.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual/posts/83", bearer: student.AccessToken));
        Assert.Equal((true, (CampusVirtualDiscussion?)null), (first.DiscussionDeleted, first.Discussion));
    }

    [PostgresFact]
    public async Task Announcements_come_newest_first_across_courses_and_can_all_be_marked_read()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var news = LabFixtures.Response("mod_forum_get_forum_discussions", "news");
        news["discussions"]!.AsArray().Single(d => (long)d!["discussion"]! == 12)!["timemodified"] = lab.Now + 60; // a new reply
        lab.App.Moodle.Answers["mod_forum_get_forum_discussions"] = fields => fields["forumid"] == "1"
            ? news.DeepClone()
            : new JsonObject { ["discussions"] = new JsonArray(), ["warnings"] = new JsonArray() };

        var feed = await lab.App.Read<CampusVirtualAnnouncements>(await lab.App.Get(student, "/me/campus-virtual/announcements"));

        Assert.Equal([13L, 12L], feed.Items.Select(a => a.DiscussionId));
        Assert.Equal([false, true], feed.Items.Select(a => a.IsNew));
        Assert.Equal((38L, 3L, "Distributed systems and algorithms"), (feed.Items[0].ForumCmid, feed.Items[0].CourseId, feed.Items[0].CourseName));
        Assert.Equal([(3L, 1)], feed.Courses.Select(c => (c.CourseId, c.NewCount)));
        Assert.NotEmpty(feed.Items[0].Excerpt);
        // Ended courses (C5) aren't asked for.
        var asked = lab.App.Moodle.CallsOf("mod_forum_get_forums_by_courses").Last().Fields;
        Assert.DoesNotContain("7", asked.Where(f => f.Key.StartsWith("courseids[", StringComparison.Ordinal)).Select(f => f.Value));

        lab.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(2));
        var marked = await lab.App.Read<CampusVirtualAnnouncements>(
            await lab.App.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/announcements/read", bearer: student.AccessToken));
        Assert.All(marked.Items, a => Assert.False(a.IsNew));
        var again = await lab.App.Read<CampusVirtualAnnouncements>(await lab.App.Get(student, "/me/campus-virtual/announcements?course=3"));
        Assert.All(again.Items, a => Assert.False(a.IsNew));
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/announcements?course=999")).StatusCode);
    }

    [PostgresFact]
    public async Task A_course_header_names_its_news_forum_when_Moodle_lists_its_forums()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var course = await lab.App.Read<CampusVirtualCourseDetail>(await lab.App.Get(student, "/me/campus-virtual/courses/3"));
        lab.App.Moodle.Answers["mod_forum_get_forums_by_courses"] = _ => LabForums.Error("nopermissions");
        var withoutForums = await lab.App.Read<CampusVirtualCourseDetail>(await lab.App.Get(student, "/me/campus-virtual/courses/3"));

        Assert.Equal(38, course.NewsForumCmid);
        Assert.Null(withoutForums.NewsForumCmid); // the header still comes
    }
}

/// <summary>Choices, the group choice (lab slots) and sign-ups against the lab's recorded answers.</summary>
public sealed class CampusVirtualChoiceApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static CampusVirtualApp LabApp(PostgresAppFactory factory)
    {
        var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabFixtures.Use(app.Moodle);
        LabForums.Use(app.Moodle, LabForums.Posts(), LabForums.Forums());
        return app;
    }

    private static Task<HttpResponseMessage> Answer(CampusVirtualApp app, CampusVirtualApp.Student student, long cmid, params long[] optionIds) =>
        app.Accounts.Send(HttpMethod.Put, $"/me/campus-virtual/choices/{cmid}/answer", new { optionIds }, student.AccessToken);

    [PostgresFact]
    public async Task A_choice_lists_its_options_with_their_places_and_slots()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);

        var open = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/104"));
        var multiple = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/105"));
        var closed = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/106"));

        Assert.Equal((CampusVirtualChoiceKind.Choice, CampusVirtualChoiceState.Open, (bool?)false, (bool?)true, false, true, true),
            (open.Kind, open.State, open.AllowMultiple, open.AllowUpdate, open.Answered, open.CanAnswer, open.CanRemove == false));
        Assert.Equal([(10L, 2, 0, false), (11L, 2, 0, false), (12L, 1, 1, true)],
            open.Options.Select(o => (o.Id, o.Capacity ?? -1, o.Taken ?? -1, o.Full)));
        Assert.Equal(new CampusVirtualSlot(DayOfWeek.Tuesday, new TimeOnly(16, 0), new TimeOnly(18, 0)), open.Options[0].Slot);
        Assert.Equal(["January 20", "February 3"], multiple.Options.Where(o => o.Chosen).Select(o => o.Text));
        Assert.Equal((true, true), (multiple.AllowMultiple, multiple.CanRemove));
        Assert.Equal((CampusVirtualChoiceState.Closed, false, CampusVirtualNotEditable.Closed), (closed.State, closed.CanAnswer, closed.Reason));
        Assert.Equal(["Yes", "No"], closed.Options.Select(o => o.Text)); // a closed choice's options come from its results
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/choices/149")).StatusCode); // a forum
    }

    [PostgresFact]
    public async Task An_answer_is_checked_against_a_fresh_read_and_Moodles_refusals_come_back_as_problems()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        JsonNode chosen = LabFixtures.Response("mod_choice_get_choice_options", "open");
        app.Moodle.Answers["mod_choice_get_choice_options"] = fields => fields["choiceid"] == "4"
            ? chosen.DeepClone()
            : LabFixtures.Response("mod_choice_get_choice_options", fields["choiceid"] == "5" ? "answered" : "closed");
        app.Moodle.Answers["mod_choice_submit_choice_response"] = fields =>
        {
            foreach (var option in chosen["options"]!.AsArray())
            {
                option!["checked"] = (string)option["id"]!.ToString() == fields["responses[0]"];
            }

            return LabFixtures.Response("mod_choice_submit_choice_response", "open: pick");
        };
        app.Moodle.Answers["mod_choice_delete_choice_responses"] = _ =>
        {
            foreach (var option in chosen["options"]!.AsArray())
            {
                option!["checked"] = false;
            }

            return new JsonObject { ["status"] = true, ["warnings"] = new JsonArray() };
        };

        // Refused before anything is sent: a full option, two on a single-answer choice, an option it doesn't have, a closed choice.
        var full = await CampusVirtualApp.ProblemOf(await Answer(app, student, 104, 12));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-choice-full", 12), (full.Status, full.Type, full.Body.GetProperty("optionId").GetInt32()));
        var two = await CampusVirtualApp.ProblemOf(await Answer(app, student, 104, 10, 11));
        Assert.Equal("tooMany", two.Body.GetProperty("inputProblems")[0].GetProperty("kind").GetString());
        var other = await CampusVirtualApp.ProblemOf(await Answer(app, student, 104, 16));
        Assert.Equal("option", other.Body.GetProperty("inputProblems")[0].GetProperty("kind").GetString());
        var closed = await CampusVirtualApp.ProblemOf(await Answer(app, student, 106, 16));
        Assert.Equal((HttpStatusCode.Conflict, "closed"), (closed.Status, closed.Body.GetProperty("reason").GetString()));
        Assert.Empty(app.Moodle.CallsOf("mod_choice_submit_choice_response"));

        var answered = await app.Read<CampusVirtualChoice>(await Answer(app, student, 104, 10));
        Assert.Equal("10", Assert.Single(app.Moodle.CallsOf("mod_choice_submit_choice_response")).Fields["responses[0]"]);
        Assert.Equal([10L], answered.Options.Where(o => o.Chosen).Select(o => o.Id));

        // The last place taken meanwhile: Moodle's choicefull is 409 campus-virtual-choice-full.
        app.Moodle.Answers["mod_choice_submit_choice_response"] = _ =>
            LabFixtures.Response("mod_choice_submit_choice_response", "open: the full slot (limit 1, taken by student2)");
        var race = await CampusVirtualApp.ProblemOf(await Answer(app, student, 104, 11));
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-choice-full", 11), (race.Status, race.Type, race.Body.GetProperty("optionId").GetInt32()));

        var removed = await app.Read<CampusVirtualChoice>(await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual/choices/104/answer",
            bearer: student.AccessToken));
        Assert.Equal("4", Assert.Single(app.Moodle.CallsOf("mod_choice_delete_choice_responses")).Fields["choiceid"]);
        Assert.False(removed.Answered);
    }

    [PostgresFact]
    public async Task A_group_choice_reads_the_students_own_answer_and_joins_one_group()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        app.Moodle.Answers["mod_choicegroup_submit_choicegroup_response"] = _ =>
            LabFixtures.Response("mod_choicegroup_submit_choicegroup_response", "join a group");

        var choice = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/162"));

        Assert.Equal((CampusVirtualChoiceKind.Group, 1L, (bool?)null, (bool?)null, true), (choice.Kind, choice.Id, choice.AllowMultiple, choice.AllowUpdate,
            choice.CanAnswer));
        Assert.Equal([("Optional A - Tuesday 16:00", false, 5L), ("Optional B - Thursday 12:00", true, 6L)],
            choice.Options.Select(o => (o.Text, o.Full, o.GroupId ?? 0)));
        Assert.Equal(new CampusVirtualSlot(DayOfWeek.Thursday, new TimeOnly(12, 0), null), choice.Options[1].Slot);
        Assert.Equal("3", app.Moodle.CallsOf("mod_choicegroup_get_choicegroup_options").Last().Fields["userid"]); // the student's own

        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(app, student, 162, 1, 2)).StatusCode); // one group
        await app.Read<CampusVirtualChoice>(await Answer(app, student, 162, 1));
        var sent = Assert.Single(app.Moodle.CallsOf("mod_choicegroup_submit_choicegroup_response")).Fields;
        Assert.Equal(("1", "responses", "1"), (sent["choicegroupid"], sent["data[0][name]"], sent["data[0][value]"]));
    }

    /// <summary>Whether a group can be left later comes from the choice's view in the official app (api#176), read once for everyone;
    /// one that is final can't be changed once answered.</summary>
    [PostgresFact]
    public async Task A_group_choice_says_whether_the_group_can_be_changed()
    {
        foreach (var allowed in new[] { true, false })
        {
            using var app = LabApp(factory);
            var student = await app.ConnectedStudent(moodleUserId: 3);
            app.Moodle.Answers["tool_mobile_get_content"] = _ => new JsonObject
            {
                ["templates"] = new JsonArray(new JsonObject { ["id"] = "main", ["html"] = "<div></div>" }),
                ["otherdata"] = new JsonArray(new JsonObject { ["name"] = "allowupdate", ["value"] = allowed ? 1 : 0 }), // as the lab gives it
            };
            var choice = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/162"));
            Assert.Equal((allowed, true, false), (choice.AllowUpdate!.Value, choice.CanAnswer, choice.CanRemove));

            var joined = LabFixtures.Response("mod_choicegroup_get_choicegroup_options", null);
            joined["options"]![0]!["checked"] = true;
            app.Moodle.Answers["mod_choicegroup_get_choicegroup_options"] = _ => joined.DeepClone();
            choice = await app.Read<CampusVirtualChoice>(await app.Get(student, "/me/campus-virtual/choices/162"));
            Assert.Equal((true, allowed, allowed, allowed ? null : CampusVirtualNotEditable.Submitted), (choice.Answered, choice.CanAnswer, choice.CanRemove, choice.Reason));
            var asked = Assert.Single(app.Moodle.CallsOf("tool_mobile_get_content")).Fields;
            Assert.Equal(("mod_choicegroup", "mobile_course_view", "162"), (asked["component"], asked["method"], asked["args[0][value]"]));
        }
    }

    [PostgresFact]
    public async Task Signups_list_the_open_choices_and_group_choices_of_current_courses()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);

        var signups = await app.Read<CampusVirtualSignups>(await app.Get(student, "/me/campus-virtual/signups"));

        Assert.Equal([(162L, CampusVirtualChoiceKind.Group), (104L, CampusVirtualChoiceKind.Choice), (105L, CampusVirtualChoiceKind.Choice)],
            signups.Items.Select(s => (s.Cmid, s.Kind)));
        Assert.All(signups.Items, s => Assert.Equal((CampusVirtualChoiceState.Open, 3L), (s.State, s.CourseId)));
        Assert.Equal(["January 20", "February 3"], signups.Items.Single(s => s.Cmid == 105).Chosen);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/signups?course=999")).StatusCode);
    }

    private static async Task<CampusVirtualSignups> Signups(CampusVirtualApp app, CampusVirtualApp.Student student, string query = "") =>
        await app.Read<CampusVirtualSignups>(await app.Get(student, "/me/campus-virtual/signups" + query));

    /// <summary>What a student picked in a group choice is the group they are in. Which groups its options are is read once, for everybody (api#219).</summary>
    [PostgresFact]
    public async Task A_pick_is_the_students_group_and_the_options_are_read_once_for_everybody()
    {
        using var app = LabApp(factory);
        var groups = new Dictionary<string, (long, string, long)[]>
        {
            ["3"] = [(1, "CTIEN4.1", 3), (5, "Optional A - Tuesday 16:00", 3)],
            ["4"] = [(6, "Optional B - Thursday 12:00", 3), (2, "Elsewhere", 4)],
            ["5"] = [],
            ["6"] = [(9, "Optional C - Friday 8:00", 3)],
        };
        app.Moodle.Answers["core_group_get_course_user_groups"] = fields => LabForums.UserGroups(groups[fields["userid"]]);
        int Options() => app.Moodle.CallsOf("mod_choicegroup_get_choicegroup_options").Count();
        async Task<IReadOnlyList<string>> Picked(CampusVirtualApp.Student student) => (await Signups(app, student)).Items.Single(s => s.Cmid == 162).Chosen;

        Assert.Equal(["Optional A - Tuesday 16:00"], await Picked(await app.ConnectedStudent(moodleUserId: 3)));
        Assert.Equal(["Optional B - Thursday 12:00"], await Picked(await app.ConnectedStudent(moodleUserId: 4)));
        Assert.Empty(await Picked(await app.ConnectedStudent(moodleUserId: 5)));
        Assert.Equal(1, Options());

        // The teacher adds a third option, and someone picks it on Campus Virtual: a group we don't know is worth one more read.
        var more = LabFixtures.Response("mod_choicegroup_get_choicegroup_options");
        var third = more["options"]![0]!.DeepClone();
        (third["id"], third["groupid"], third["name"]) = (3, 9, "Optional C - Friday 8:00");
        more["options"]!.AsArray().Add(third);
        app.Moodle.Answers["mod_choicegroup_get_choicegroup_options"] = _ => more.DeepClone();
        var late = await app.ConnectedStudent(moodleUserId: 6);
        Assert.Equal(["Optional C - Friday 8:00"], await Picked(late));
        Assert.Equal(["Optional C - Friday 8:00"], await Picked(late));
        Assert.Equal(2, Options());

        // A group that is no option of any (a year's own group) isn't looked for again and again.
        groups["6"] = [(9, "Optional C - Friday 8:00", 3), (7, "CTIEN4.2", 3)];
        await Picked(late);
        await Picked(late);
        Assert.Equal(3, Options());
    }

    [PostgresFact]
    public async Task The_list_of_all_courses_is_kept_for_a_screen_that_opens()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var clock = app.Accounts.Clock;
        var choices = app.Moodle.Answers["mod_choice_get_choices_by_courses"];
        var (opens, closes) = (clock.GetUtcNow().AddMinutes(5), clock.GetUtcNow().AddMinutes(8));
        app.Moodle.Answers["mod_choice_get_choices_by_courses"] = fields =>
        {
            var all = choices(fields)!;
            var choice = all["choices"]!.AsArray().Single(c => (long)c!["coursemodule"]! == 105)!;
            (choice["timeopen"], choice["timeclose"]) = (opens.ToUnixTimeSeconds(), closes.ToUnixTimeSeconds());
            return all;
        };
        int Reads() => app.Moodle.CallsOf("mod_choice_get_choices_by_courses").Count();
        async Task<CampusVirtualChoiceState?> State(string query) => (await Signups(app, student, query)).Items.FirstOrDefault(s => s.Cmid == 105)?.State;

        Assert.Equal(CampusVirtualChoiceState.NotOpen, await State("?fresh=false")); // no copy yet
        var calls = app.Moodle.Calls.Count;
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(CampusVirtualChoiceState.Open, await State("?fresh=false")); // by the clock, without asking
        Assert.Equal(CampusVirtualChoiceState.Open, await State("?fresh=false&course=3"));
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(await State("?fresh=false"));
        Assert.Equal(calls, app.Moodle.Calls.Count);

        // Read now: without fresh=false, after ten minutes, and once the student has answered one here.
        Assert.Equal(CampusVirtualCourses.Truncated(clock.GetUtcNow()), (await Signups(app, student)).AsOf);
        Assert.Equal(2, Reads());
        clock.Advance(TimeSpan.FromMinutes(10));
        await Signups(app, student, "?fresh=false");
        Assert.Equal(3, Reads());
        app.Moodle.Answers["mod_choice_submit_choice_response"] = _ => LabFixtures.Response("mod_choice_submit_choice_response", "open: pick");
        Assert.Equal(HttpStatusCode.OK, (await Answer(app, student, 104, 10)).StatusCode);
        var before = Reads();
        await Signups(app, student, "?fresh=false");
        Assert.Equal(before + 1, Reads());
    }

    /// <summary>The student answers a sign-up while the list is being read: that read may be of before, so it isn't kept (api#264).</summary>
    [PostgresFact]
    public async Task A_list_read_while_the_student_changes_something_is_not_kept()
    {
        using var app = LabApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        app.Moodle.Answers["mod_choice_submit_choice_response"] = _ => LabFixtures.Response("mod_choice_submit_choice_response", "open: pick");
        int Reads() => app.Moodle.CallsOf(MoodleFunctions.ChoicesByCourses).Count();
        var (reached, go) = (new TaskCompletionSource(), new ManualResetEventSlim());
        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.CourseContents && !reached.Task.IsCompleted)
            {
                reached.SetResult(); // the choices are read, the group choices not yet
                go.Wait(TimeSpan.FromSeconds(30));
            }

            return null;
        };
        var reading = Task.Run(() => Signups(app, student, "?fresh=false"));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var answered = await Answer(app, student, 104, 10);
        go.Set();
        await reading;
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);

        var before = Reads();
        await Signups(app, student, "?fresh=false");
        Assert.Equal(before + 1, Reads());
        await Signups(app, student, "?fresh=false");
        Assert.Equal(before + 1, Reads()); // that one is kept
    }

    /// <summary>What one student's read brought says nothing to another: a sign-up hidden from them isn't in their list, and a group that Campus
    /// Virtual doesn't show them isn't their pick.</summary>
    [PostgresFact]
    public async Task What_is_hidden_from_a_student_doesnt_reach_them_through_someone_elses_read()
    {
        using var app = LabApp(factory);
        var contents = app.Moodle.Answers["core_course_get_contents"];
        var hidden = false;
        app.Moodle.Answers["core_course_get_contents"] = fields =>
        {
            var course = contents(fields)!;
            foreach (var module in (course as JsonArray ?? []).SelectMany(s => s!["modules"]!.AsArray()).Where(m => hidden && (long)m!["id"]! == 162))
            {
                module!["uservisible"] = false;
            }

            return course;
        };
        app.Moodle.Answers["core_group_get_course_user_groups"] = _ => LabForums.UserGroups((5, "Optional A - Tuesday 16:00", 3));
        Assert.Equal(["Optional A - Tuesday 16:00"], (await Signups(app, await app.ConnectedStudent(moodleUserId: 3))).Items.Single(s => s.Cmid == 162).Chosen);

        // In the same group, which Campus Virtual hides from them (its own visibility setting).
        app.Moodle.Answers["core_group_get_course_user_groups"] = _ => LabForums.UserGroups();
        Assert.Empty((await Signups(app, await app.ConnectedStudent(moodleUserId: 4))).Items.Single(s => s.Cmid == 162).Chosen);

        hidden = true;
        var third = await app.ConnectedStudent(moodleUserId: 5);
        Assert.DoesNotContain((await Signups(app, third)).Items, s => s.Cmid == 162);
        Assert.DoesNotContain((await Signups(app, third, "?fresh=false")).Items, s => s.Cmid == 162);
        Assert.Single(app.Moodle.CallsOf("mod_choicegroup_get_choicegroup_options"));
    }
}

/// <summary>Submission comments, the channel with the teacher.</summary>
public sealed class CampusVirtualCommentApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long Course = 7;

    [PostgresFact]
    public async Task Comments_come_oldest_first_and_a_student_adds_and_deletes_their_own()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true)]);
        var comments = new List<JsonObject>();
        JsonObject Comment(long id, long userId, string name, string text, bool delete) => new()
        {
            ["id"] = id,
            ["content"] = $"<div class=\"no-overflow\"><div class=\"text_to_html\">{text}</div></div>",
            ["format"] = 1,
            ["timecreated"] = 1796650000 + id,
            ["fullname"] = name,
            ["userid"] = userId,
            ["delete"] = delete,
        };
        comments.Add(Comment(1, 5, "Teodora Testescu", "See the feedback.", false));
        for (var i = 2; i <= 18; i++)
        {
            comments.Add(Comment(i, student.MoodleUserId, "Pop Ana", $"Note {i}", true));
        }

        app.Moodle.Answers["core_comment_get_comments"] = fields =>
        {
            Assert.Equal(("40", "40", "assignsubmission_comments", "submission_comments"),
                (fields["instanceid"], fields["itemid"], fields["component"], fields["area"]));
            var page = int.Parse(fields["page"]);
            var newestFirst = comments.OrderByDescending(c => (long)c["id"]!).Skip(page * 15).Take(15);
            return new JsonObject
            {
                ["comments"] = new JsonArray([.. newestFirst.Select(c => c.DeepClone())]),
                ["count"] = comments.Count,
                ["perpage"] = 15,
                ["canpost"] = true,
                ["warnings"] = new JsonArray(),
            };
        };
        app.Moodle.Answers["core_comment_add_comments"] = fields =>
        {
            var added = Comment(100, student.MoodleUserId, "Pop Ana", fields["comments[0][content]"], true);
            comments.Add(added);
            return new JsonArray(added.DeepClone());
        };
        app.Moodle.Answers["core_comment_delete_comments"] = fields =>
        {
            comments.RemoveAll(c => (string)c["id"]!.ToString() == fields["comments[0]"]);
            return new JsonArray();
        };
        var path = $"/me/campus-virtual/courses/{Course}/assignments/4/comments";

        var list = await app.Read<CampusVirtualComments>(await app.Get(student, path));
        Assert.Equal((true, true, 18), (list.Available, list.CanPost, list.Comments.Count)); // both pages
        Assert.Equal((1L, false, false), (list.Comments[0].Id, list.Comments[0].Own, list.Comments[0].CanDelete));
        Assert.Contains("See the feedback.", list.Comments[0].Html, StringComparison.Ordinal);

        // No dialog in the clients, but still checked: an empty comment is 400, nothing sent.
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Accounts.Send(HttpMethod.Post, path, new { text = "  " }, student.AccessToken)).StatusCode);
        Assert.Empty(app.Moodle.CallsOf("core_comment_add_comments"));
        var added = await app.Read<CampusVirtualComments>(await app.Accounts.Send(HttpMethod.Post, path, new { text = "When is the deadline?" },
            student.AccessToken));
        Assert.Equal("When is the deadline?", Assert.Single(app.Moodle.CallsOf("core_comment_add_comments")).Fields["comments[0][content]"]);
        Assert.Equal((100L, true), (added.Comments[^1].Id, added.Comments[^1].Own));

        // The teacher's comment isn't the student's to delete; an unknown one is 404; their own goes.
        Assert.Equal(HttpStatusCode.Conflict, (await app.Accounts.Send(HttpMethod.Delete, $"{path}/1", bearer: student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Accounts.Send(HttpMethod.Delete, $"{path}/999", bearer: student.AccessToken)).StatusCode);
        var after = await app.Read<CampusVirtualComments>(await app.Accounts.Send(HttpMethod.Delete, $"{path}/100", bearer: student.AccessToken));
        Assert.Equal("100", Assert.Single(app.Moodle.CallsOf("core_comment_delete_comments")).Fields["comments[0]"]);
        Assert.DoesNotContain(after.Comments, c => c.Id == 100);
    }

    [PostgresFact]
    public async Task Comments_on_an_assignment_never_opened_are_there_at_the_first_call()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true)]);
        app.Moodle.NeverOpened.Add(4);
        app.Moodle.Answers["core_comment_get_comments"] = fields => new JsonObject
        {
            ["comments"] = new JsonArray(),
            ["count"] = 0,
            ["perpage"] = 15,
            ["canpost"] = fields["itemid"] == "40",
            ["warnings"] = new JsonArray(),
        };

        var comments = await app.Read<CampusVirtualComments>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/4/comments"));

        Assert.Equal((true, true), (comments.Available, comments.CanPost));
        Assert.Equal(2, app.Moodle.CallsOf("mod_assign_get_submission_status").Count()); // the first made the submission
    }

    [PostgresFact]
    public async Task Without_canpost_a_comment_is_not_sent()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true)]);
        app.Moodle.Answers["core_comment_get_comments"] = _ => new JsonObject
        {
            ["comments"] = new JsonArray(),
            ["count"] = 0,
            ["perpage"] = 15,
            ["canpost"] = false,
            ["warnings"] = new JsonArray(),
        };

        var response = await app.Accounts.Send(HttpMethod.Post, $"/me/campus-virtual/courses/{Course}/assignments/4/comments", new { text = "Hi" },
            student.AccessToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(app.Moodle.CallsOf("core_comment_add_comments"));
    }
}
