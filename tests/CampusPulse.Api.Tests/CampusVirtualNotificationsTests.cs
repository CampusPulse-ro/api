using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Push;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The poller's schedule, how Campus Virtual's own notifications are told apart, and the acting-user pin.</summary>
public sealed class CampusVirtualPollingRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static CampusVirtualPollState State(TimeSpan? activeAgo, TimeSpan polledAgo) => new(Guid.NewGuid())
    {
        ActiveAt = activeAgo is { } active ? Now - active : null,
        MessagesAt = Now - polledAgo,
        PopupsAt = Now - polledAgo,
        AnnouncementsAt = Now - polledAgo,
        GradesAt = Now - polledAgo,
        CountsAt = Now - polledAgo,
        QuizzesAt = Now - polledAgo,
    };

    /// <summary>One of Campus Virtual's notifications, shaped as <c>message_popup_get_popup_notifications</c> answers.</summary>
    public static JsonObject Popup(long id, string component, string eventType, string? messageType, string subject = "Subject",
        string url = LabFixtures.Site + "/course/view.php?id=3", string urlName = "Distributed systems and algorithms", string? custom = null, long from = 5) => new()
        {
            ["id"] = id,
            ["useridfrom"] = from,
            ["useridto"] = 3,
            ["subject"] = subject,
            ["shortenedsubject"] = subject,
            ["text"] = $"<p>{subject}</p>",
            ["smallmessage"] = subject,
            ["contexturl"] = url,
            ["contexturlname"] = urlName,
            ["timecreated"] = Now.ToUnixTimeSeconds(),
            ["timeread"] = null,
            ["read"] = false,
            ["deleted"] = false,
            ["component"] = component,
            ["eventtype"] = eventType,
            ["customdata"] = custom ?? (messageType is null ? null : JsonSerializer.Serialize(new { messagetype = messageType, courseid = "3" })),
        };

    [Fact]
    public void A_student_using_the_app_is_polled_at_the_specs_rates_and_slower_when_idle()
    {
        var rates = new CampusVirtualPollerOptions();
        Assert.Equal(PollChecks.All, rates.Due(null, Now)); // never polled: everything (that first poll is the baseline)

        // Using the app (a request in the last 15 minutes): messages every minute, notifications every 2, announcements every 15.
        var using1 = TimeSpan.FromMinutes(1);
        Assert.Equal(PollChecks.None, rates.Due(State(using1, TimeSpan.FromSeconds(30)), Now));
        Assert.Equal(PollChecks.Messages, rates.Due(State(using1, TimeSpan.FromSeconds(60)), Now));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups, rates.Due(State(using1, TimeSpan.FromMinutes(2)), Now));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups | PollChecks.Announcements, rates.Due(State(using1, TimeSpan.FromMinutes(15)), Now));
        Assert.Equal(PollChecks.All & ~PollChecks.Counts & ~PollChecks.Quizzes, rates.Due(State(using1, TimeSpan.FromHours(1)), Now));

        // Idle: messages every 10 minutes, notifications every 15, announcements hourly, grades every 3 hours, counts every 6.
        Assert.Equal(PollChecks.None, rates.Due(State(TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(9)), Now));
        Assert.Equal(PollChecks.Messages, rates.Due(State(TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(10)), Now));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups, rates.Due(State(null, TimeSpan.FromMinutes(59)), Now));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups | PollChecks.Announcements, rates.Due(State(null, TimeSpan.FromHours(1)), Now));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups | PollChecks.Announcements, rates.Due(State(null, TimeSpan.FromMinutes(179)), Now));
        Assert.Equal(PollChecks.All & ~PollChecks.Counts & ~PollChecks.Quizzes, rates.Due(State(null, TimeSpan.FromHours(3)), Now));
        Assert.Equal(PollChecks.All, rates.Due(State(null, TimeSpan.FromHours(6)), Now));

        // A grading notification brings the grades check forward; a hand-in through CampusPulse, the counts.
        var graded = State(using1, TimeSpan.FromSeconds(10));
        (graded.GradesSoon, graded.CountsAt) = (true, null);
        Assert.Equal(PollChecks.Grades | PollChecks.Counts, rates.Due(graded, Now));
    }

    /// <summary>Who is polled first: the latest for how often they should be, not whoever was looked at longest ago
    /// (api#164).</summary>
    [Fact]
    public void A_student_using_the_app_isnt_behind_the_idle_ones()
    {
        var rates = new CampusVirtualPollerOptions();
        double Late(TimeSpan? active, TimeSpan last) => rates.Lateness(State(active, last), Now);

        Assert.Equal(1, Late(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(60)));
        Assert.Equal(1, Late(null, TimeSpan.FromMinutes(10)));
        Assert.True(Late(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)) > Late(null, TimeSpan.FromMinutes(15)));
        Assert.True(Late(null, TimeSpan.FromMinutes(30)) > Late(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
        Assert.Equal(double.MaxValue, rates.Lateness(null, Now)); // never polled
    }

    private static readonly NoticeCourse Dsa = new(3, "Distributed systems and algorithms", "S1-L-AC-CTIEN4-DSA");

    /// <summary>Campus Virtual's notifications as the lab's Moodle 5.2 stored them for a student in Romanian, and what we say instead.</summary>
    [Theory]
    [InlineData("mod_quiz", "quiz_open_soon", "Se deschide în Wednesday, 23 December 2026, 13:10: Lab test (opens in a few hours)", "Lab test (opens in a few hours)",
        "/mod/quiz/view.php?id=191", """{"quizid":"17","timeopen":"1798024205","overridetype":"none"}""",
        "Lab test (opens in a few hours) opens Wed 23 Dec, 13:10", "quiz:191", "cv:quiz-opens:191:")]
    [InlineData("mod_assign", "assign_due_soon", "Se trimte în Thursday, 24 December 2026, 23:43: Essay (document type group, images allowed)",
        "Essay (document type group, images allowed)", "/mod/assign/view.php?id=84&amp;action=view", """{"assignmentid":41,"duedate":1798148599}""",
        "Essay (document type group, images allowed) is due Thu 24 Dec, 23:43", "/mod/assign/view.php?id=84&action=view", "cv:due:84:")]
    [InlineData("mod_assign", "assign_overdue", "Depășit: Lab 3 (text and files, drafts, statement)", "Lab 3 (text and files, drafts, statement)",
        "/mod/assign/view.php?id=82&amp;action=view", """{"assignmentid":39,"duedate":1797889399,"cutoffdate":"0"}""",
        "Lab 3 (text and files, drafts, statement) was due Mon 21 Dec, 23:43 and wasn't handed in. Late work is accepted",
        "/mod/assign/view.php?id=82&action=view", "cv:due:82:")]
    [InlineData("mod_assign", "assign_overdue", "Depășit: Lab 3", "Lab 3", "/mod/assign/view.php?id=82", """{"assignmentid":39,"duedate":1797889399,"cutoffdate":"1798148599"}""",
        "Lab 3 was due Mon 21 Dec, 23:43 and wasn't handed in. Late work is accepted until Thu 24 Dec, 23:43", "/mod/assign/view.php?id=82", "cv:due:82:")]
    [InlineData("mod_assign", "assign_notification", "Răspunsul pentru sarcina Team project (group submission) a fost trimis.", "Team project (group submission)",
        "/mod/assign/view.php?id=92", """{"cmid":"92","instance":"49","messagetype":"submissionreceiptother","blindmarking":false,"courseid":"3"}""",
        "Team project (group submission) was handed in for you", "/mod/assign/view.php?id=92", null)]
    [InlineData("mod_forum", "posts", "S1-L-AC-CTIEN4-DSA: web280 text my07s0ao", "web280 text my07s0ao", "/mod/forum/discuss.php?d=61#p149",
        """{"cmid":"149","instance":"13","discussionid":"61","postid":"149","courseid":"3"}""", "New discussion: web280 text my07s0ao", "discussion:61", null)]
    [InlineData("mod_forum", "posts", "S1-L-AC-CTIEN4-DSA: Re: web280 text my07s0ao", "web280 text my07s0ao", "/mod/forum/discuss.php?d=61#p150",
        """{"cmid":"149","instance":"13","discussionid":"61","postid":"150","courseid":"3"}""", "New reply: web280 text my07s0ao", "discussion:61", null)]
    [InlineData("mod_quiz", "attempt_overdue", "Attempt now overdue: Lab test", "Lab test", "/mod/quiz/view.php?id=191", """{"cmid":"191","instance":"17","attemptid":"9"}""",
        "Lab test: your time is up and the attempt isn't handed in. Hand it in now, or it won't count", "quiz:191", null)]
    public void What_we_know_is_told_in_our_words_from_the_data(string component, string eventType, string subject, string name, string url, string custom,
        string line, string target, string? replaces)
    {
        var popup = CampusVirtualPopup.Of(JsonSerializer.SerializeToElement(Popup(900, component, eventType, null, subject, LabFixtures.Site + url, name, custom)));
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

        var notice = CampusVirtualNotices.Of(popup, Dsa, now)!;

        Assert.Equal((Dsa.Name, line, line, 3L), (notice.Title.En, notice.Body.En, notice.PushBody.En, notice.CourseId!.Value));
        Assert.Equal(target.StartsWith('/') ? LabFixtures.Site + target : target, notice.Target);
        Assert.Equal((replaces, replaces + "cv:900"), (notice.Replaces, notice.SourceKey));
        Assert.Equal(name, CampusVirtualNotices.Of(popup, null, now)!.Title.En); // a course the app doesn't list: the activity
    }

    [Fact]
    public void What_is_over_is_said_as_past_or_not_at_all_and_an_unknown_kind_stays_without_its_repeat()
    {
        static CampusVirtualPopup Read(string component, string eventType, string subject, string url, string name, string? custom) =>
            CampusVirtualPopup.Of(JsonSerializer.SerializeToElement(Popup(900, component, eventType, null, subject, LabFixtures.Site + url, name, custom)));
        var later = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        // Read late (the API was down): a quiz that opened meanwhile did; a due date that passed is told by "overdue", or not at all.
        Assert.Equal("Lab test opened Wed 23 Dec, 13:10", CampusVirtualNotices.Of(Read("mod_quiz", "quiz_open_soon", "x", "/mod/quiz/view.php?id=191", "Lab test",
            """{"quizid":"17","timeopen":"1798024205"}"""), Dsa, later)!.Body.En);
        Assert.Null(CampusVirtualNotices.Of(Read("mod_assign", "assign_due_soon", "x", "/mod/assign/view.php?id=84", "Essay", """{"duedate":1798148599}"""), Dsa, later));
        // The weekly digest names no assignment and no course; Moodle sends it seven days ahead.
        var digest = CampusVirtualNotices.Of(Read("mod_assign", "assign_due_digest", "Aveți sarcini de lucru care trebuie predate în 7 zile.", "", "", null), null, Now)!;
        Assert.Equal(("Due in a week", $"You have assignments due on {RomanianTime.Local(Now.AddDays(7)).ToString("ddd d MMM", System.Globalization.CultureInfo.GetCultureInfo("en-GB"))}"),
            (digest.Title.En, digest.Body.En));

        var welcome = CampusVirtualNotices.Of(Read("moodle", "enrolcoursewelcomemessage", "Bine ai venit la Web programming", "/user/view.php?id=3&amp;course=7",
            "Web programming", null), null, later)!;
        Assert.Equal(("Bine ai venit la Web programming", "", "cv:900", (string?)null), (welcome.Title.En, welcome.Body.En, welcome.SourceKey, welcome.Replaces));
        Assert.Equal("Programming", CampusVirtualNotices.Of(Read("mod_x", "y", "Something new", "/", "Programming", null), null, later)!.Body.En);
    }

    [Fact]
    public void Campus_virtuals_own_notifications_are_told_apart()
    {
        var recorded = LabFixtures.Element("message_popup_get_popup_notifications").GetProperty("notifications").EnumerateArray()
            .ToDictionary(n => n.GetProperty("id").GetInt64());
        Assert.Equal(PopupKind.OwnReceipt, CampusVirtualPopup.KindOf(recorded[632])); // "You submitted your answer to Lab 3", as the lab sends it
        Assert.Equal(PopupKind.Other, CampusVirtualPopup.KindOf(recorded[627])); // a course's welcome

        static JsonElement Of(JsonObject popup) => JsonSerializer.SerializeToElement(popup);
        Assert.Equal(PopupKind.Grading, CampusVirtualPopup.KindOf(Of(Popup(1, "mod_assign", "assign_notification", "feedbackavailable"))));
        Assert.Equal(PopupKind.Grading, CampusVirtualPopup.KindOf(Of(Popup(2, "mod_quiz", "attempt_grading_complete", null))));
        Assert.Equal(PopupKind.ForumPost, CampusVirtualPopup.KindOf(Of(Popup(3, "mod_forum", "posts", null))));
        Assert.Equal(PopupKind.HandedInForYou, CampusVirtualPopup.KindOf(Of(Popup(5, "mod_assign", "assign_notification", "submissionreceiptother"))));
        Assert.Equal(PopupKind.OwnReceipt, CampusVirtualPopup.KindOf(Of(Popup(6, "mod_assign", "assign_notification", "submissionreceiptother", from: 3)))); // handed in for the group
        var broken = Popup(4, "mod_assign", "assign_notification", null);
        broken["customdata"] = "{not json";
        Assert.Equal(PopupKind.Other, CampusVirtualPopup.KindOf(Of(broken)));
    }

    [Fact]
    public async Task Campus_virtuals_notifications_are_read_only_as_the_tokens_own_user()
    {
        const string token = "0123456789abcdef0123456789abcdef";
        var moodle = new FakeMoodle();
        moodle.Tokens[token] = (3301, "ana.pop", "Pop Ana");
        moodle.Answers["message_popup_get_popup_notifications"] = _ => new JsonObject { ["notifications"] = new JsonArray(), ["unreadcount"] = 0 };
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        var own = new MoodleSession(Guid.NewGuid(), token, 3301);
        MoodleParams To(long user) => new MoodleParams().Add("useridto", user).Add("newestfirst", true).Add("limit", 20).Add("offset", 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(own, MoodleFunctions.PopupNotifications, To(4), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadAsync(new MoodleSession(Guid.NewGuid(), token), MoodleFunctions.PopupNotifications, To(3301), CancellationToken.None));
        Assert.Empty(moodle.Calls);

        await client.ReadAsync(own, MoodleFunctions.PopupNotifications, To(3301), CancellationToken.None);
        Assert.Single(moodle.Calls);
    }
}

/// <summary>The poller against the lab's recorded answers (student1, Moodle id 3), the inbox, the push settings, the counts.</summary>
public sealed class CampusVirtualNotificationsApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private sealed class Lab : IDisposable
    {
        public Lab(PostgresAppFactory factory)
        {
            App = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
            LabFixtures.Use(App.Moodle);
            LabForums.Use(App.Moodle, LabForums.Posts(), LabForums.Forums());
            var moodle = App.Moodle;
            moodle.Answers["core_message_get_conversations"] = _ => Conversations.DeepClone();
            moodle.Answers["core_message_get_unread_conversation_counts"] = _ =>
            {
                // As Moodle counts them: conversations with unread messages, by type, a starred one as starred only.
                var unread = Conversations["conversations"]!.AsArray().Where(c => ((int?)c!["unreadcount"] ?? 0) > 0).ToLookup(c => (bool?)c!["isfavourite"] == true);
                int Of(int type) => unread[false].Count(c => (int)c!["type"]! == type);
                return new JsonObject { ["favourites"] = unread[true].Count(), ["types"] = new JsonObject { ["1"] = Of(1), ["2"] = Of(2), ["3"] = Of(3) } };
            };
            moodle.Answers["message_popup_get_popup_notifications"] = _ => Popups.DeepClone();
            var discussions = moodle.Answers["mod_forum_get_forum_discussions"];
            moodle.Answers["mod_forum_get_forum_discussions"] = fields => fields["forumid"] == "1" ? News.DeepClone() : discussions(fields);
            var grades = moodle.Answers["gradereport_user_get_grade_items"];
            moodle.Answers["gradereport_user_get_grade_items"] = fields => fields["courseid"] == "3" ? Grades.DeepClone() : grades(fields);
            moodle.Courses[3] = ("Distributed systems and algorithms",
            [
                FakeMoodle.Assignment(101, 201, 3, "Lab 1", onlineText: true),
                FakeMoodle.Assignment(102, 202, 3, "Lab 2", onlineText: true),
                FakeMoodle.Assignment(103, 203, 3, "Lab 3", onlineText: true),
            ]);
            moodle.Submissions[101] = new FakeMoodle.Submission { Status = "submitted", CanEdit = false, CanSubmit = false };
            moodle.Submissions[102] = new FakeMoodle.Submission { Status = "draft" };
            moodle.Answers[MoodleFunctions.CourseOverview] = fields => AssignmentOverviewTests.Overview(moodle, long.Parse(fields["courseid"],
                System.Globalization.CultureInfo.InvariantCulture));
        }

        public CampusVirtualApp App { get; }

        public JsonNode Conversations { get; } = LabFixtures.Response("core_message_get_conversations");

        public JsonNode Popups { get; } = LabFixtures.Response("message_popup_get_popup_notifications");

        public JsonNode News { get; } = LabFixtures.Response("mod_forum_get_forum_discussions", "news");

        public JsonNode Grades { get; } = LabFixtures.Response("gradereport_user_get_grade_items", "c1");

        public TestClock Clock => App.Accounts.Clock;

        public long Later(TimeSpan by) => (Clock.GetUtcNow() + by).ToUnixTimeSeconds();

        public async Task<PollChecks> Poll(Guid userId, PollChecks checks = PollChecks.All, CancellationToken cancellationToken = default)
        {
            await using var scope = App.Accounts.App.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CampusVirtualPolling>().PollAsync(userId, checks, cancellationToken);
        }

        /// <summary>The teacher grades homework 2 in course 3.</summary>
        public void Grade(double grade) =>
            Grades["usergrades"]![0]!["gradeitems"]!.AsArray().Single(i => (long)i!["id"]! == 45)!["graderaw"] = grade;

        public async Task<T> Db<T>(Func<CampusPulseDbContext, Task<T>> read)
        {
            await using var scope = App.Accounts.App.Services.CreateAsyncScope();
            return await read(scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>());
        }

        /// <summary>A new last message in a conversation, from <paramref name="from"/>.</summary>
        public void Message(long conversation, long id, long from, string html, bool muted = false)
        {
            var c = Conversations["conversations"]!.AsArray().Single(c => (long)c!["id"]! == conversation)!;
            c["messages"] = new JsonArray(new JsonObject
            {
                ["id"] = id,
                ["useridfrom"] = from,
                ["text"] = html,
                ["timecreated"] = Later(TimeSpan.FromSeconds(1)),
            });
            c["unreadcount"] = ((int?)c["unreadcount"] ?? 0) + 1;
            c["ismuted"] = muted;
        }

        /// <summary>Every conversation read.</summary>
        public void ReadAll()
        {
            foreach (var c in Conversations["conversations"]!.AsArray())
            {
                c!["unreadcount"] = null;
            }
        }

        /// <summary>One check of the messages, two minutes after the last: the calls it made, in order (counts, list), and the
        /// messages told so far.</summary>
        public async Task<(string Calls, IEnumerable<string?> Told, int Badge)> CheckMessages(CampusVirtualApp.Student student)
        {
            Clock.Advance(TimeSpan.FromMinutes(2));
            var before = App.Moodle.Calls.Count;
            Assert.Equal(PollChecks.Messages, await Poll(student.Id, PollChecks.Messages));
            var calls = App.Moodle.Calls.Skip(before).Select(c => c.Function switch
            {
                "core_message_get_unread_conversation_counts" => "counts",
                "core_message_get_conversations" => "list",
                var other => other,
            });
            return (string.Join(", ", calls), (await Inbox(App, student)).Items.Select(i => i.Target).Reverse().ToList(),
                (await App.Read<CampusVirtualUnread>(await App.Get(student, "/me/campus-virtual/unread"))).Messages);
        }

        public void Dispose() => App.Dispose();
    }

    private static async Task Register(CampusVirtualApp app, CampusVirtualApp.Student student, string token, params string[] channels) =>
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token, platform = "android", channels }, student.AccessToken)).IsSuccessStatusCode);

    private static async Task<NotificationPage> Inbox(CampusVirtualApp app, CampusVirtualApp.Student student, Guid? before = null) =>
        await app.Read<NotificationPage>(await app.Get(student, before is { } id ? $"/me/notifications?before={id}" : "/me/notifications"));

    private static JsonElement[] PushedMessages(CampusVirtualApp app) =>
        [.. app.Moodle.Expo.Sends.SelectMany(s => s.Body.EnumerateArray())];

    [PostgresFact]
    public async Task A_grade_that_is_not_a_number_is_told_in_moodles_words()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await Register(app, student, PushTesting.NewToken(), [.. PushChannels.All]);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        await lab.Poll(student.Id);

        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        var item = lab.Grades["usergrades"]![0]!["gradeitems"]!.AsArray().Single(i => (long)i!["id"]! == 45)!;
        (item["graderaw"], item["grademin"], item["grademax"]) = (2, 1, 2);
        (item["gradeformatted"], item["rangeformatted"]) = ("Admis", "Respins&ndash;Admis");
        await lab.Poll(student.Id, PollChecks.Grades);

        const string told = "Homework 2 (submitted, awaiting grading): Admis";
        Assert.Equal(told, Assert.Single((await Inbox(app, student)).Items).Body);
        Assert.Equal(told, Assert.Single(PushedMessages(app)).GetProperty("body").GetString());
    }

    /// <summary>8, then 4, then 8 again: three changes, three notices (api#251), also when Campus Virtual says no time of grading. The same grade
    /// hidden for a while is told once.</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_grade_corrected_back_is_told_again(bool dated)
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        await lab.Poll(student.Id);
        var item = lab.Grades["usergrades"]![0]!["gradeitems"]!.AsArray().Single(i => (long)i!["id"]! == 45)!;
        long? gradedAt = null;
        async Task<string[]> Told(double? grade, bool regraded = true)
        {
            lab.Clock.Advance(TimeSpan.FromMinutes(5));
            gradedAt = regraded && dated ? lab.Clock.GetUtcNow().ToUnixTimeSeconds() : gradedAt;
            (item["graderaw"], item["gradeformatted"], item["gradedategraded"]) = (grade, grade is null ? "-" : $"{grade:0},00", grade is null ? null : gradedAt);
            await lab.Poll(student.Id, PollChecks.Grades);
            return [.. (await Inbox(app, student)).Items.Reverse().Select(n => n.Body!.Split(": ")[^1])];
        }

        var first = await Told(8);
        Assert.Single(first);
        Assert.Equal(2, (await Told(4)).Length);
        var back = await Told(8);
        Assert.Equal((3, first[0]), (back.Length, back[^1]));
        if (dated)
        {
            Assert.Equal(3, (await Told(null, regraded: false)).Length);
            Assert.Equal(3, (await Told(8, regraded: false)).Length);
        }
    }

    /// <summary>Campus Virtual sends no "due soon" for an assignment with only a cut-off date, nor for one that counts as done without a hand-in
    /// (api#255): the poller tells them two days before, by day, once for each date, and only while not handed in. An ordinary one, on the
    /// timeline, is Campus Virtual's to tell.</summary>
    [PostgresFact]
    public async Task An_assignment_that_campus_virtual_keeps_quiet_about_is_told_when_it_is_due_soon()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        var today = RomanianTime.DateOf(lab.Clock.GetUtcNow());
        lab.Clock.Advance(RomanianTime.Instant(today.AddDays(1), new TimeOnly(3, 0)) - lab.Clock.GetUtcNow());
        var (closes, due) = (lab.Later(TimeSpan.FromHours(30)), lab.Later(TimeSpan.FromHours(40)));
        app.Moodle.Courses[3] = ("Distributed systems and algorithms",
        [
            FakeMoodle.Assignment(101, 201, 3, "Lab 1", onlineText: true, cutoff: closes), // handed in
            FakeMoodle.Assignment(102, 202, 3, "Lab 2", onlineText: true, cutoff: closes),
            FakeMoodle.Assignment(103, 203, 3, "Lab 3", onlineText: true, due: due), // done by looking at it
            FakeMoodle.Assignment(104, 204, 3, "Lab 4", onlineText: true, due: due), // on the timeline
            FakeMoodle.Assignment(105, 205, 3, "Lab 5", onlineText: true, cutoff: lab.Later(TimeSpan.FromHours(80))),
            FakeMoodle.Assignment(106, 206, 3, "Lab 6", due: due), // nothing to hand in
        ]);
        app.Moodle.Events = new JsonObject
        {
            ["events"] = new JsonArray(new JsonObject
            {
                ["id"] = 9,
                ["name"] = "Lab 4 is due",
                ["activityname"] = "Lab 4",
                ["modulename"] = "assign",
                ["instance"] = 204,
                ["eventtype"] = "due",
                ["timesort"] = due,
                ["url"] = "https://cv.test/mod/assign/view.php?id=204",
            }),
        };
        async Task<string[]> Told()
        {
            await lab.Poll(student.Id, PollChecks.Counts);
            return [.. (await Inbox(app, student)).Items.Select(n => $"{n.Body} {n.Target}").Order(StringComparer.Ordinal)];
        }

        var timelines = app.Moodle.CallsOf(MoodleFunctions.ActionEvents).Count();
        Assert.Empty(await Told()); // 3:00
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.Assignments));
        lab.Clock.Advance(TimeSpan.FromHours(6));
        var told = await Told();
        Assert.Equal(2, told.Length);
        Assert.StartsWith("Lab 2 closes ", told[0], StringComparison.Ordinal);
        Assert.EndsWith("/mod/assign/view.php?id=202", told[0], StringComparison.Ordinal);
        Assert.StartsWith("Lab 3 is due ", told[1], StringComparison.Ordinal);
        Assert.Equal((1, 1), (app.Moodle.CallsOf(MoodleFunctions.Assignments).Count(), app.Moodle.CallsOf(MoodleFunctions.ActionEvents).Count() - timelines));

        // Once; a new date takes the place of the old one; handed in, no more.
        lab.Clock.Advance(TimeSpan.FromHours(6));
        Assert.Equal(told, await Told());
        app.Moodle.Courses[3].Assignments[1]!["cutoffdate"] = lab.Later(TimeSpan.FromHours(20));
        app.Moodle.Courses[3].Assignments[2]!["duedate"] = lab.Later(TimeSpan.FromHours(20));
        app.Moodle.Submissions[103] = new FakeMoodle.Submission { Status = "submitted" };
        lab.Clock.Advance(TimeSpan.FromMinutes(11));
        var moved = await Told();
        Assert.Equal((2, told[1]), (moved.Length, moved[1]));
        Assert.NotEqual(told[0], moved[0]);
    }

    /// <summary>A new grade is told although the poll goes wrong at another course (api#177): one Moodle answers with an error is
    /// passed over, an unreachable Campus Virtual ends the check after what was found.</summary>
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_grade_is_told_when_another_courses_grades_cant_be_read(bool unreachable)
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await Register(app, student, PushTesting.NewToken(), [.. PushChannels.All]);
        var enrolled = app.Moodle.Answers[MoodleFunctions.UsersCourses]; // the graded course first, so that others come after it
        app.Moodle.Answers[MoodleFunctions.UsersCourses] = fields =>
            new JsonArray([.. enrolled(fields)!.AsArray().OrderByDescending(c => (long)c!["id"]! == 3).Select(c => c!.DeepClone())]);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        await lab.Poll(student.Id);
        const string gradeItems = "gradereport_user_get_grade_items";
        Assert.True(app.Moodle.CallsOf(gradeItems).Select(c => c.Fields["courseid"]).Distinct().Count() > 1);

        lab.Clock.Advance(TimeSpan.FromHours(7));
        lab.Grade(9.25);
        var told = app.Moodle.CallsOf(gradeItems).Count(c => c.Fields["courseid"] == "3");
        app.Moodle.Override = call => call.Function != gradeItems || call.Fields["courseid"] == "3" ? null
            : !unreachable ? FakeMoodle.Json(new { exception = "dml_exception", errorcode = "dmlreadexception", message = "x" })
            : app.Moodle.CallsOf(gradeItems).Count(c => c.Fields["courseid"] == "3") > told ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null;
        var done = await lab.Poll(student.Id, PollChecks.Grades | PollChecks.Counts);

        Assert.Equal(NotificationKind.Grade, Assert.Single((await Inbox(app, student)).Items).Kind);
        Assert.Single(PushedMessages(app));

        // What came after the grades is still kept, although the push cleared the context on the way.
        var state = await lab.Db(db => db.CampusVirtualPollStates.AsNoTracking().SingleAsync(s => s.UserId == student.Id));
        Assert.Equal((!unreachable, !unreachable), (done.HasFlag(PollChecks.Counts), state.CountsAt > lab.Clock.GetUtcNow().AddMinutes(-1)));
        Assert.True(state.GradesAt > lab.Clock.GetUtcNow().AddMinutes(-1));
        app.Moodle.Override = null;
        await lab.Poll(student.Id, PollChecks.Grades);
        Assert.Single((await Inbox(app, student)).Items); // once
    }

    /// <summary>The API stopping in the middle of a poll (a deploy) loses nothing it had found.</summary>
    [PostgresFact]
    public async Task A_poll_cut_off_tells_what_it_found()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        await lab.Poll(student.Id);

        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        lab.Message(9, 120, from: 4, "Ne vedem la 10?");
        using var stopping = new CancellationTokenSource();
        app.Moodle.Override = call =>
        {
            if (call.Function == "message_popup_get_popup_notifications")
            {
                stopping.Cancel();
            }

            return null;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lab.Poll(student.Id, PollChecks.Messages | PollChecks.Popups, stopping.Token));

        Assert.Equal(NotificationKind.Message, Assert.Single((await Inbox(app, student)).Items).Kind);
    }

    private static JsonNode Announce(Lab lab, long discussion, string subject)
    {
        var news = lab.News["discussions"]!.AsArray();
        var announcement = news[0]!.DeepClone();
        (announcement["id"], announcement["discussion"], announcement["name"], announcement["subject"]) = (discussion + 10, discussion, subject, subject);
        (announcement["created"], announcement["modified"], announcement["timemodified"]) = (lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero));
        news.Insert(0, announcement);
        return announcement;
    }

    /// <summary>The test's now, as the API keeps times (microseconds, as Postgres).</summary>
    private static DateTimeOffset Now(Lab lab) => CampusVirtualCourses.Truncated(lab.Clock.GetUtcNow());

    /// <summary>A screen that opens gets the announcements as the poller read them, with the time; what was read since isn't new
    /// (CampusPulse-ro/api#213).</summary>
    [PostgresFact]
    public async Task Announcements_open_from_the_pollers_copy()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        int Asked() => app.Moodle.CallsOf(MoodleFunctions.ForumDiscussions).Count();
        async Task<CampusVirtualAnnouncements> Feed(string query) => await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements" + query));

        // Just connected: no copy, so it is read; then that is the copy.
        var first = await Feed("?fresh=false");
        Assert.Equal(1, Asked());
        Assert.Equal(Now(lab), first.AsOf);
        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(first.AsOf, (await Feed("?fresh=false")).AsOf);
        Assert.Equal(1, Asked());

        // The poller's read is the copy from then on, for the whole feed and for one course; an installed app reads as ever.
        Announce(lab, 30, "Lab moved to B 012");
        await lab.Poll(student.Id, PollChecks.Announcements);
        var (polled, asked) = (Now(lab), Asked());
        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        foreach (var query in (string[])["?fresh=false", "?fresh=false&course=3"])
        {
            var feed = await Feed(query);
            Assert.Equal((30, true, polled), (feed.Items[0].DiscussionId, feed.Items[0].IsNew, feed.AsOf));
            Assert.Equal([(3L, 1)], feed.Courses.Select(c => (c.CourseId, c.NewCount)));
        }

        Assert.Equal(asked, Asked());
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, "/me/campus-virtual/announcements?fresh=false&course=999")).StatusCode);
        Assert.Equal(Now(lab), (await Feed("")).AsOf);
        Assert.Equal(asked + 1, Asked());

        // Marked read: also in the copy.
        Announce(lab, 31, "Room B 014 after all");
        await lab.Poll(student.Id, PollChecks.Announcements);
        Assert.True((await Feed("?fresh=false")).Items[0].IsNew);
        await app.Read<CampusVirtualAnnouncements>(await app.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/announcements/read", bearer: student.AccessToken));
        asked = Asked();
        var read = await Feed("?fresh=false");
        Assert.All(read.Items, i => Assert.False(i.IsNew));
        Assert.Equal((0, asked), (read.Courses[0].NewCount, Asked()));

        // Older than the poller would leave it: read again.
        lab.Clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Equal(Now(lab), (await Feed("?fresh=false")).AsOf);
        Assert.Equal(asked + 1, Asked());
    }

    /// <summary>Whether Campus Virtual has older announcements than the listed ones (api#257): a forum with more than its latest 20, for its own course and
    /// for all; and a feed cut at 50. The same from the copy.</summary>
    [PostgresTheory]
    [InlineData(new[] { 20, 5 }, false, false, false)]
    [InlineData(new[] { 21, 5 }, true, true, false)]
    [InlineData(new[] { 20, 20, 11 }, true, false, false)] // 51 in all: each course's are all there
    public async Task The_feed_says_whether_there_are_older_announcements(int[] counts, bool all, bool first, bool second)
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        long[] courses = [3, 4, 5];
        var forums = new JsonArray();
        foreach (var (count, i) in counts.Select((c, i) => (c, i)))
        {
            var forum = LabForums.Forums()[0]!.DeepClone();
            (forum["id"], forum["cmid"], forum["course"], forum["numdiscussions"]) = (courses[i] + 90, courses[i] + 190, courses[i], count);
            forums.Add(forum);
        }

        LabForums.Use(app.Moodle, LabForums.Posts(), forums);
        app.Moodle.Answers["mod_forum_get_forum_discussions"] = fields =>
        {
            var course = long.Parse(fields["forumid"]) - 90;
            return new JsonObject
            {
                ["discussions"] = new JsonArray([.. Enumerable.Range(1, Math.Min(20, counts[Array.IndexOf(courses, course)])).Select(n =>
                {
                    var discussion = lab.News["discussions"]![0]!.DeepClone();
                    discussion["discussion"] = course * 1000 + n;
                    return discussion;
                })]),
                ["warnings"] = new JsonArray(),
            };
        };
        var student = await app.ConnectedStudent(moodleUserId: 3);
        async Task<bool> Older(string query) =>
            (await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements" + query))).HasOlder;
        Assert.Equal((all, first, second), (await Older(""), await Older("?course=3"), await Older("?course=4")));
        Assert.Equal((all, first, second), (await Older("?fresh=false"), await Older("?fresh=false&course=3"), await Older("?fresh=false&course=4")));
    }

    /// <summary>An announcement opened on its own (from its notification, say) isn't new in the copy either.</summary>
    [PostgresFact]
    public async Task An_announcement_read_since_the_copy_is_not_new_in_it()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        async Task<CampusVirtualAnnouncements> Feed() => await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements?fresh=false"));
        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        lab.News["discussions"]!.AsArray().Single(d => (long)d!["discussion"]! == 13)!["timemodified"] = lab.Later(TimeSpan.Zero); // a new reply
        await lab.Poll(student.Id, PollChecks.Announcements);
        Assert.True((await Feed()).Items.Single(i => i.DiscussionId == 13).IsNew);

        app.Moodle.Answers["mod_forum_get_discussion_posts"] = _ => LabFixtures.Response("mod_forum_get_discussion_posts", "general: thread with attachment and replies");
        await app.Read<CampusVirtualDiscussion>(await app.Get(student, "/me/campus-virtual/discussions/13"));
        Assert.False((await Feed()).Items.Single(i => i.DiscussionId == 13).IsNew);
    }

    /// <summary>Told of by Campus Virtual's own notification, between two reads of the announcements: the feed the student opens from it
    /// has it, without reading the others again.</summary>
    [PostgresFact]
    public async Task An_announcement_told_of_is_in_the_copy()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await lab.Poll(student.Id);
        var copied = Now(lab);
        lab.Clock.Advance(TimeSpan.FromMinutes(2));
        Announce(lab, 30, "Lab moved to B 012");
        lab.Popups["notifications"]!.AsArray().Insert(0, CampusVirtualPollingRulesTests.Popup(703, "mod_forum", "posts", null, "S1-L-AC-CTIEN4-DSA: Lab moved to B 012",
            LabFixtures.Site + "/mod/forum/discuss.php?d=30#p40", "Lab moved to B 012", """{"cmid":"42","discussionid":"30","postid":"40","courseid":"3"}"""));
        await lab.Poll(student.Id, PollChecks.Popups);
        Assert.Equal("discussion:30", Assert.Single((await Inbox(app, student)).Items).Target);

        var asked = app.Moodle.CallsOf(MoodleFunctions.ForumDiscussions).Count();
        var feed = await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements?fresh=false"));
        Assert.Equal([30, 13, 12], feed.Items.Select(i => i.DiscussionId));
        Assert.Equal((copied, asked), (feed.AsOf, app.Moodle.CallsOf(MoodleFunctions.ForumDiscussions).Count()));
    }

    /// <summary>Forums without a discussion aren't asked; a course enrolled in since the copy is read, one left since isn't shown.</summary>
    [PostgresFact]
    public async Task The_copy_follows_the_students_courses_and_empty_forums_are_not_asked()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var forums = LabForums.Forums();
        foreach (var (course, id, count) in ((long, long, int)[])[(4, 91, 0), (5, 92, 1)])
        {
            var forum = forums[0]!.DeepClone();
            (forum["id"], forum["cmid"], forum["course"], forum["numdiscussions"]) = (id, id + 100, course, count);
            forums.Add(forum);
        }

        var ofCourse5 = new JsonObject { ["discussions"] = new JsonArray(lab.News["discussions"]![0]!.DeepClone()), ["warnings"] = new JsonArray() };
        ofCourse5["discussions"]![0]!["discussion"] = 77;
        LabForums.Use(app.Moodle, LabForums.Posts(), forums);
        app.Moodle.Answers["mod_forum_get_forum_discussions"] = fields => fields["forumid"] == "92" ? ofCourse5.DeepClone() : lab.News.DeepClone();
        var enrolled = app.Moodle.Answers[MoodleFunctions.UsersCourses];
        void In(params long[] courses) => app.Moodle.Answers[MoodleFunctions.UsersCourses] = fields =>
            new JsonArray([.. enrolled(fields)!.AsArray().Where(c => courses.Contains((long)c!["id"]!)).Select(c => c!.DeepClone())]);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        async Task<IEnumerable<long>> Feed() =>
            (await app.Read<CampusVirtualAnnouncements>(await app.Get(student, "/me/campus-virtual/announcements?fresh=false"))).Items.Select(i => i.DiscussionId).Order();

        In(3, 4);
        Assert.Equal([12, 13], await Feed());
        Assert.Equal(["1"], app.Moodle.CallsOf(MoodleFunctions.ForumDiscussions).Select(c => c.Fields["forumid"])); // not 91

        In(3, 4, 5);
        Assert.Equal([12, 13], await Feed()); // the course list as kept
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses")); // refreshed
        Assert.Equal([12, 13, 77], await Feed());

        In(4, 5);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        Assert.Equal([77], await Feed());
    }

    [PostgresFact]
    public async Task The_poller_tells_what_is_new_once_and_pushes_it_without_keeping_message_text()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var phone = PushTesting.NewToken();
        await Register(app, student, phone, [.. PushChannels.All]);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses")); // the app's home: the course rows

        // The first poll is the baseline: what was there before the student connected tells nothing.
        Assert.Equal(PollChecks.All, await lab.Poll(student.Id));
        Assert.Empty((await Inbox(app, student)).Items);
        Assert.Empty(app.Moodle.Expo.Sends);

        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        lab.Message(9, 120, from: 4, "<p>Ne vedem la 10?<br />\nÎn B 012</p>");
        var news = lab.News["discussions"]!.AsArray();
        var announcement = news[0]!.DeepClone();
        (announcement["id"], announcement["discussion"], announcement["name"], announcement["subject"]) = (40, 30, "Lab moved to B 012", "Lab moved to B 012");
        (announcement["created"], announcement["modified"], announcement["timemodified"]) = (lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero));
        (announcement["message"], announcement["attachment"], announcement["attachments"]) = ("<p>Wednesday's lab is in B 012.</p>", false, new JsonArray());
        news.Insert(0, announcement);
        var popups = lab.Popups["notifications"]!.AsArray();
        popups.Insert(0, CampusVirtualPollingRulesTests.Popup(700, "mod_forum", "posts", null, "S1-L-AC-CTIEN4-DSA: Re: Exam date announced",
            LabFixtures.Site + "/mod/forum/discuss.php?d=13#p51", "Exam date announced", """{"cmid":"42","discussionid":"13","postid":"51","courseid":"3"}"""));
        popups.Insert(0, CampusVirtualPollingRulesTests.Popup(701, "mod_assign", "assign_notification", "submissionreceipt", "Ați trimis răspunsul la Lab 1"));
        popups.Insert(0, CampusVirtualPollingRulesTests.Popup(702, "mod_assign", "assign_notification", "feedbackavailable", "Feedback for Homework 2",
            LabFixtures.Site + "/mod/assign/view.php?id=86", "Homework 2 (submitted, awaiting grading)", """{"cmid":"86","messagetype":"feedbackavailable","courseid":"3"}"""));
        popups.Insert(0, CampusVirtualPollingRulesTests.Popup(703, "mod_forum", "posts", null, "S1-L-AC-CTIEN4-DSA: Lab moved to B 012",
            LabFixtures.Site + "/mod/forum/discuss.php?d=30#p40", "Lab moved to B 012", """{"cmid":"42","discussionid":"30","postid":"40","courseid":"3"}"""));
        lab.Grade(9.25);

        // The announcement first: Campus Virtual's notification about it (703) then tells nothing more. Then only messages and
        // notifications are due, and the grading notification (702) brings the grades check forward on its own.
        Assert.Equal(PollChecks.Announcements, await lab.Poll(student.Id, PollChecks.Announcements));
        Assert.Equal(PollChecks.Messages | PollChecks.Popups | PollChecks.Grades, await lab.Poll(student.Id, PollChecks.Messages | PollChecks.Popups));

        var inbox = await Inbox(app, student);
        Assert.Equal(4, inbox.Unread);
        var byKind = inbox.Items.ToDictionary(i => i.Kind);
        Assert.Equal(4, byKind.Count);
        Assert.Equal(("Șerban Testoiu", "", "conversation:9"), (byKind[NotificationKind.Message].Title, byKind[NotificationKind.Message].Body,
            byKind[NotificationKind.Message].Target));
        Assert.Equal(("Distributed systems and algorithms", "Homework 2 (submitted, awaiting grading): 9.25 / 10", "grades:3", (long?)3),
            (byKind[NotificationKind.Grade].Title, byKind[NotificationKind.Grade].Body, byKind[NotificationKind.Grade].Target, byKind[NotificationKind.Grade].CourseId));
        Assert.Equal(("Distributed systems and algorithms", "New reply: Exam date announced", "discussion:13"),
            (byKind[NotificationKind.CampusVirtual].Title, byKind[NotificationKind.CampusVirtual].Body, byKind[NotificationKind.CampusVirtual].Target));
        Assert.Equal(("Lab moved to B 012", "discussion:30"), (byKind[NotificationKind.Announcement].Body, byKind[NotificationKind.Announcement].Target));

        // Every one reached the phone; the message's push carries its text, which CampusPulse doesn't keep.
        var pushed = PushedMessages(app);
        Assert.Equal(4, pushed.Length);
        Assert.All(pushed, p => Assert.Equal(phone, p.GetProperty("to").GetString()));
        Assert.Equal(["announcement", "campusVirtual", "grade", "message"], pushed.Select(p => p.GetProperty("data").GetProperty("kind").GetString()).Order());
        var message = pushed.Single(p => p.GetProperty("data").GetProperty("kind").GetString() == "message");
        Assert.Equal(("Șerban Testoiu", "Ne vedem la 10?\nÎn B 012", "high", "conversation:9"), (message.GetProperty("title").GetString(),
            message.GetProperty("body").GetString(), message.GetProperty("priority").GetString(), message.GetProperty("data").GetProperty("target").GetString()));
        Assert.Equal(byKind[NotificationKind.Message].Id.ToString("D"), message.GetProperty("data").GetProperty("notificationId").GetString());

        // Each kind on its own channel; only a message replaces the one shown before it, for its conversation.
        Assert.Equal([("announcement", "courses"), ("campusVirtual", "campus-virtual"), ("grade", "grades"), ("message", "messages")],
            pushed.Select(p => (p.GetProperty("data").GetProperty("kind").GetString()!, p.GetProperty("channelId").GetString()!)).Order());
        Assert.Equal(("conversation:9", "conversation:9"), (message.GetProperty("tag").GetString(), message.GetProperty("threadId").GetString()));
        Assert.All(pushed.Where(p => p.GetProperty("data").GetProperty("kind").GetString() != "message"), p => Assert.False(p.TryGetProperty("tag", out _)));
        Assert.False(await lab.Db(db => db.Notifications.AnyAsync(n => n.Title.Contains("Ne vedem") || n.Body.Contains("Ne vedem"))));

        // Nothing new: nothing told twice.
        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        await lab.Poll(student.Id);
        Assert.Equal(4, (await Inbox(app, student)).Items.Count);
        Assert.Equal(4, PushedMessages(app).Length);
    }

    /// <summary>One notice for each event, whichever is read first (api#195): an announcement, a deadline that is moved and then passed,
    /// something graded with a grade and with comments only.</summary>
    [PostgresFact]
    public async Task One_event_is_one_item_in_the_inbox()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await Register(app, student, PushTesting.NewToken(), [.. PushChannels.All]);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        await lab.Poll(student.Id);
        var popups = lab.Popups["notifications"]!.AsArray();
        long id = 800;
        void Popup(string component, string eventType, string subject, string url, string name, object custom) =>
            popups.Insert(0, CampusVirtualPollingRulesTests.Popup(id++, component, eventType, null, subject, LabFixtures.Site + url, name, JsonSerializer.Serialize(custom)));
        async Task Poll(PollChecks checks)
        {
            lab.Clock.Advance(TimeSpan.FromMinutes(1)); // the inbox is ordered by the instant
            await lab.Poll(student.Id, checks);
        }

        async Task<List<string>> Bodies() => [.. (await Inbox(app, student)).Items.Select(i => $"{i.Kind}: {i.Body}")];

        // An announcement whose notification is read before the announcements check comes to it: told as the announcement, once.
        lab.Clock.Advance(TimeSpan.FromMinutes(5));
        var news = lab.News["discussions"]!.AsArray();
        var announcement = news[0]!.DeepClone();
        (announcement["id"], announcement["discussion"], announcement["name"], announcement["subject"]) = (40, 30, "Lab moved", "Lab moved");
        (announcement["created"], announcement["modified"], announcement["timemodified"]) = (lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero), lab.Later(TimeSpan.Zero));
        news.Insert(0, announcement);
        Popup("mod_forum", "posts", "S1-L-AC-CTIEN4-DSA: Lab moved", "/mod/forum/discuss.php?d=30#p40", "Lab moved", new { cmid = "42", discussionid = "30", postid = "40", courseid = "3" });
        await Poll(PollChecks.Popups);
        await Poll(PollChecks.Announcements);
        Assert.Equal(["Announcement: Lab moved"], await Bodies());
        Assert.Single(PushedMessages(app));

        // A reply in it is another event.
        Popup("mod_forum", "posts", "S1-L-AC-CTIEN4-DSA: Re: Lab moved", "/mod/forum/discuss.php?d=30#p41", "Lab moved", new { cmid = "42", discussionid = "30", postid = "41", courseid = "3" });
        await Poll(PollChecks.Popups);
        Assert.Equal(["CampusVirtual: New reply: Lab moved", "Announcement: Lab moved"], await Bodies());

        // A deadline: due, moved, and passed, each in the place of the one before, on the phone too.
        const string lab1 = "Lab 1 report (online text, max 200 words)";
        var due = lab.Later(TimeSpan.FromHours(30));
        Popup("mod_assign", "assign_due_soon", "x", "/mod/assign/view.php?id=80&amp;action=view", lab1, new { assignmentid = 37, duedate = due });
        await Poll(PollChecks.Popups);
        Popup("mod_assign", "assign_due_soon", "x", "/mod/assign/view.php?id=80&amp;action=view", lab1, new { assignmentid = 37, duedate = due + 3600 });
        await Poll(PollChecks.Popups);
        Assert.Equal(3, (await Bodies()).Count);
        Assert.StartsWith($"CampusVirtual: {lab1} is due ", (await Bodies())[0], StringComparison.Ordinal);
        lab.Clock.Advance(TimeSpan.FromHours(32));
        Popup("mod_assign", "assign_overdue", "x", "/mod/assign/view.php?id=80&amp;action=view", lab1, new { assignmentid = 37, duedate = due + 3600, cutoffdate = "0" });
        await Poll(PollChecks.Popups);
        var bodies = await Bodies();
        Assert.Equal(3, bodies.Count);
        Assert.StartsWith($"CampusVirtual: {lab1} was due ", bodies[0], StringComparison.Ordinal);
        Assert.Single(PushedMessages(app).TakeLast(3).Select(p => p.GetProperty("tag").GetString()).Distinct());

        // Several found at once: the newest first, as they were sent.
        Popup("moodle", "enrolcoursewelcomemessage", "First", "/user/view.php?id=3", "", new { });
        Popup("moodle", "enrolcoursewelcomemessage", "Second", "/user/view.php?id=3", "", new { });
        Popup("moodle", "enrolcoursewelcomemessage", "Third", "/user/view.php?id=3", "", new { });
        await Poll(PollChecks.Popups);
        Assert.Equal(["Third", "Second", "First"], (await Inbox(app, student)).Items.Take(3).Select(i => i.Title));

        // Graded: the grade alone; with comments only, that there are some; and those of an activity whose grade was just told, nothing more.
        lab.Grade(9.25);
        Popup("mod_assign", "assign_notification", "x", "/mod/assign/view.php?id=86", "Homework 2", new { cmid = "86", messagetype = "feedbackavailable", courseid = "3" });
        Popup("mod_assign", "assign_notification", "x", "/mod/assign/view.php?id=81", "Lab 2 code", new { cmid = "81", messagetype = "feedbackavailable", courseid = "3" });
        await Poll(PollChecks.Popups);
        Popup("mod_assign", "assign_notification", "x", "/mod/assign/view.php?id=86", "Homework 2", new { cmid = "86", messagetype = "feedbackavailable", courseid = "3" });
        await Poll(PollChecks.Popups);
        Assert.Equal(["Grade: Homework 2 (submitted, awaiting grading): 9.25 / 10", "Grade: New feedback on Lab 2 code"], (await Bodies()).Take(2).Order()); // told by two checks at one instant of the test's clock
        Assert.Equal(8, (await Bodies()).Count);
    }

    [PostgresFact]
    public async Task Each_kind_reaches_the_phones_only_while_its_setting_is_on_and_muted_conversations_never_do()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await Register(app, student, PushTesting.NewToken());
        await lab.Poll(student.Id);

        Assert.Equal(new NotificationSettingsBody(true, true, true, true, true),
            await app.Read<NotificationSettingsBody>(await app.Get(student, "/me/notification-settings")));
        Assert.Equal(new NotificationSettingsBody(false, true, true, true, true), await app.Read<NotificationSettingsBody>(await app.Accounts.Send(HttpMethod.Put,
            "/me/notification-settings", new NotificationSettingsBody(false, true, true, true), student.AccessToken))); // reminders: as it was

        lab.Clock.Advance(TimeSpan.FromMinutes(2));
        lab.Message(9, 121, from: 4, "<p>Unul</p>");
        lab.Message(5, 122, from: 6, "<p>In the muted group</p>", muted: true);
        await lab.Poll(student.Id, PollChecks.Messages);

        var inbox = await Inbox(app, student);
        Assert.Equal(["conversation:9"], inbox.Items.Select(i => i.Target));
        Assert.Empty(app.Moodle.Expo.Sends); // messages are off
        var unread = await app.Read<CampusVirtualUnread>(await app.Get(student, "/me/campus-virtual/unread"));
        Assert.Equal((3, 1), (unread.Messages, unread.Notifications)); // conversations 7, 5 and 9 have unread messages

        await app.Accounts.Send(HttpMethod.Put, "/me/notification-settings", new NotificationSettingsBody(true, true, true, true), student.AccessToken);
        lab.Clock.Advance(TimeSpan.FromMinutes(2));
        lab.Message(9, 123, from: 4, "<p>Doi</p>");
        await lab.Poll(student.Id, PollChecks.Messages);
        Assert.Equal(["Doi"], PushedMessages(app).Select(p => p.GetProperty("body").GetString()));
    }

    /// <summary>The unread counts say when the conversations can't hold anything to tell (api#228): with nothing unread they
    /// aren't asked for, and the next message is told as before.</summary>
    [PostgresFact]
    public async Task With_nothing_unread_the_counts_alone_are_asked()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.ReadAll();

        for (var i = 0; i < 3; i++)
        {
            Check(("counts", [], 0), await lab.CheckMessages(student));
        }

        lab.Message(9, 121, from: 4, "<p>Unu</p>");
        Check(("counts, list", ["conversation:9"], 1), await lab.CheckMessages(student));
        lab.ReadAll();
        Check(("counts", ["conversation:9"], 0), await lab.CheckMessages(student));
        lab.Message(9, 122, from: 4, "<p>Doi</p>");
        Check(("counts, list", ["conversation:9", "conversation:9"], 1), await lab.CheckMessages(student));
    }

    private static void Check((string Calls, string[] Told, int Badge) expected, (string Calls, IEnumerable<string?> Told, int Badge) actual)
    {
        Assert.Equal((expected.Calls, expected.Badge), (actual.Calls, actual.Badge));
        Assert.Equal(expected.Told, actual.Told);
    }

    [PostgresFact]
    public async Task Only_a_muted_conversation_unread_is_on_the_badge_and_not_told()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.ReadAll();
        lab.Message(5, 121, from: 6, "<p>In the muted group</p>", muted: true);

        Check(("counts, list", [], 1), await lab.CheckMessages(student));
        lab.Message(9, 122, from: 4, "<p>Unu</p>");
        Check(("counts, list", ["conversation:9"], 2), await lab.CheckMessages(student));
    }

    /// <summary>A starred conversation is in the counts as starred only, by no kind.</summary>
    [PostgresFact]
    public async Task Only_a_starred_conversation_unread_is_told()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.ReadAll();
        Assert.True((bool)lab.Conversations["conversations"]!.AsArray().Single(c => (long)c!["id"]! == 8)!["isfavourite"]!);
        lab.Message(8, 121, from: 4, "<p>Unu</p>");

        Check(("counts, list", ["conversation:8"], 1), await lab.CheckMessages(student));
    }

    /// <summary>A message that arrives after the counts were answered: with nothing unread before it, the next check tells it; with
    /// something unread, this one does, and the badge has it. Once either way.</summary>
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_between_the_counts_and_the_conversations_is_told_once(bool unreadBefore)
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        lab.ReadAll();
        if (unreadBefore)
        {
            lab.Message(7, 121, from: 5, "<p>Mai demult</p>");
            Check(("counts, list", ["conversation:7"], 1), await lab.CheckMessages(student));
        }

        string[] before = unreadBefore ? ["conversation:7"] : [];
        var counts = lab.App.Moodle.Answers["core_message_get_unread_conversation_counts"];
        lab.App.Moodle.Answers["core_message_get_unread_conversation_counts"] = fields =>
        {
            var answer = counts(fields);
            lab.App.Moodle.Answers["core_message_get_unread_conversation_counts"] = counts;
            lab.Message(9, 122, from: 4, "<p>Unu</p>");
            return answer;
        };

        Check(unreadBefore ? ("counts, list", [.. before, "conversation:9"], 2) : ("counts", [], 0), await lab.CheckMessages(student));
        for (var i = 0; i < 2; i++)
        {
            Check(("counts, list", [.. before, "conversation:9"], unreadBefore ? 2 : 1), await lab.CheckMessages(student));
        }
    }

    [PostgresFact]
    public async Task Old_messages_left_unread_are_never_told_again()
    {
        using var lab = new Lab(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3); // conversations 7, 5 and 9 have unread messages from before
        for (var i = 0; i < 3; i++)
        {
            Check(("counts, list", [], 3), await lab.CheckMessages(student));
        }

        lab.Message(9, 121, from: 4, "<p>Unu</p>");
        for (var i = 0; i < 3; i++)
        {
            Check(("counts, list", ["conversation:9"], 3), await lab.CheckMessages(student));
        }
    }

    /// <summary>Android shows nothing on a channel the phone doesn't have: a push names one only when the phone's last
    /// registration listed it, so an app from before the channels keeps getting its pushes.</summary>
    [PostgresFact]
    public async Task A_push_names_its_channel_only_when_the_phone_has_it()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var (phone, oldApp) = (PushTesting.NewToken(), PushTesting.NewToken());
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = oldApp, platform = "android" }, student.AccessToken))
            .IsSuccessStatusCode);
        await lab.Poll(student.Id);

        async Task<Dictionary<string, string?>> ChannelsOf(long message, string text)
        {
            var before = PushedMessages(app).Length;
            lab.Clock.Advance(TimeSpan.FromMinutes(2));
            lab.Message(9, message, from: 4, $"<p>{text}</p>");
            await lab.Poll(student.Id, PollChecks.Messages);
            var pushed = PushedMessages(app)[before..];
            Assert.All(pushed, p => Assert.Equal((text, "conversation:9"), (p.GetProperty("body").GetString(), p.GetProperty("tag").GetString())));
            return pushed.ToDictionary(p => p.GetProperty("to").GetString()!, p => p.TryGetProperty("channelId", out var id) ? id.GetString() : null);
        }

        await Register(app, student, phone, "default", "messages", "from-a-newer-app");
        Assert.Equal(new() { [phone] = "messages", [oldApp] = null }, await ChannelsOf(121, "Unu"));

        // Other channels, but not this one.
        await Register(app, student, phone, "default", "grades");
        Assert.Equal(new() { [phone] = null, [oldApp] = null }, await ChannelsOf(122, "Doi"));

        // The older app, installed over the newer one, lists none.
        await Register(app, student, phone, "messages");
        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices", new { token = phone, platform = "android", channels = (string[]?)null },
            student.AccessToken)).IsSuccessStatusCode);
        Assert.Equal(new() { [phone] = null, [oldApp] = null }, await ChannelsOf(123, "Trei"));
    }

    [PostgresFact]
    public async Task The_inbox_pages_marks_read_and_belongs_to_its_student()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var other = await app.ConnectedStudent();
        await using (var scope = app.Accounts.App.Services.CreateAsyncScope())
        {
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            NewNotification Item(int i) => new(NotificationKind.CampusVirtual, $"cv:{i}", null, $"Item {i}", "", null, $"Item {i}", "");
            for (var i = 0; i < 55; i++)
            {
                lab.Clock.Advance(TimeSpan.FromSeconds(1));
                await notifier.AddAsync(student.Id, [Item(i)], CancellationToken.None);
            }

            await notifier.AddAsync(other.Id, [Item(1), Item(2)], CancellationToken.None);
            Assert.Empty(await notifier.AddAsync(student.Id, [Item(3)], CancellationToken.None)); // already there
        }

        var first = await Inbox(app, student);
        Assert.Equal((50, true, 55), (first.Items.Count, first.More, first.Unread));
        Assert.Equal("Item 54", first.Items[0].Title); // newest first
        var second = await Inbox(app, student, first.Items[^1].Id);
        Assert.Equal((5, false), (second.Items.Count, second.More));
        Assert.Equal(55, first.Items.Concat(second.Items).Select(i => i.Id).Distinct().Count());

        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Post, "/me/notifications/read",
            new { ids = new[] { first.Items[0].Id, first.Items[1].Id } }, student.AccessToken)).StatusCode);
        Assert.Equal(53, (await Inbox(app, student)).Unread);
        Assert.True((await Inbox(app, student)).Items[0].Read);

        // Another student's ids mark nothing of theirs.
        await app.Accounts.Send(HttpMethod.Post, "/me/notifications/read", new { ids = (await Inbox(app, other)).Items.Select(i => i.Id) }, student.AccessToken);
        Assert.Equal(2, (await Inbox(app, other)).Unread);

        Assert.Equal(HttpStatusCode.BadRequest, (await app.Accounts.Send(HttpMethod.Post, "/me/notifications/read", new { ids = Array.Empty<Guid>() },
            student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Post, "/me/notifications/read", new { all = true },
            student.AccessToken)).StatusCode);
        Assert.Equal((0, 2), ((await Inbox(app, student)).Unread, (await Inbox(app, other)).Unread));
    }

    [PostgresFact]
    public async Task The_courses_list_counts_assignments_handed_in_and_a_hand_in_through_campuspulse_counts_again()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var before = await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        Assert.All(before.Groups.SelectMany(g => g.Courses), c => Assert.Null(c.Counts)); // not counted yet

        await lab.Poll(student.Id);
        var list = await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        var dsa = list.Groups.SelectMany(g => g.Courses).Single(c => c.Id == 3).Counts!;
        // Lab 1 handed in, Lab 2 a draft, Lab 3 not started; the lab's DSA grade report has no quizzes.
        Assert.Equal((3, 1, 0, 0), (dsa.Assignments, dsa.HandedIn, dsa.Quizzes, dsa.Attempted));
        Assert.True((lab.Clock.GetUtcNow() - dsa.CountedAt!.Value).Duration() < TimeSpan.FromMilliseconds(1));
        Assert.NotNull(await lab.Db(db => db.CampusVirtualPollStates.Where(s => s.UserId == student.Id).Select(s => s.CountsAt).SingleAsync()));

        Assert.Equal(HttpStatusCode.OK, (await app.Save(student, 3, 102, text: "<p>Raportul</p>")).StatusCode);
        Assert.Null(await lab.Db(db => db.CampusVirtualPollStates.Where(s => s.UserId == student.Id).Select(s => s.CountsAt).SingleAsync()));
        Assert.True(new CampusVirtualPollerOptions().Due(await lab.Db(db => db.CampusVirtualPollStates.SingleAsync(s => s.UserId == student.Id)),
            lab.Clock.GetUtcNow()).HasFlag(PollChecks.Counts));
    }

    /// <summary>A hand-in, or a new course, asks for the counts and the grades again while a poll is reading them: the poll doesn't write over that
    /// (api#264).</summary>
    [PostgresFact]
    public async Task What_a_request_asks_for_during_a_poll_is_done_at_the_next_one()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        async Task<PollChecks> Due() => new CampusVirtualPollerOptions().Due(await lab.Db(db => db.CampusVirtualPollStates.SingleAsync(s => s.UserId == student.Id)),
            lab.Clock.GetUtcNow()) & (PollChecks.Grades | PollChecks.Counts);
        await lab.Poll(student.Id);
        Assert.Equal(PollChecks.None, await Due());

        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.CourseOverview)
            {
                using var db = factory.CreateDbContext();
                db.CampusVirtualPollStates.Where(s => s.UserId == student.Id).ExecuteUpdate(u => u.SetProperty(s => s.CountsAt, (DateTimeOffset?)null));
            }

            return null;
        };
        lab.Clock.Advance(TimeSpan.FromHours(7));
        await lab.Poll(student.Id);
        Assert.Equal(PollChecks.Counts, await Due());
        app.Moodle.Override = null;
        await lab.Poll(student.Id, PollChecks.Counts);
        Assert.Equal(PollChecks.None, await Due());
    }

    [PostgresFact]
    public async Task The_poller_makes_no_rows_of_its_own_so_it_never_races_the_students_requests()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);

        // The student's request made the poll state first (TouchAsync): the poll uses it, and keeps its activity.
        Assert.Empty((await Inbox(app, student)).Items);
        var active = await lab.Db(db => db.CampusVirtualPollStates.Where(s => s.UserId == student.Id).Select(s => s.ActiveAt).SingleAsync());
        Assert.NotNull(active);
        Assert.Equal(PollChecks.All, await lab.Poll(student.Id));
        Assert.Equal(active, await lab.Db(db => db.CampusVirtualPollStates.Where(s => s.UserId == student.Id).Select(s => s.ActiveAt).SingleAsync()));

        // Courses the list never kept are left alone (the list makes their rows): no grades read, nothing counted, no row.
        Assert.Empty(app.Moodle.CallsOf("gradereport_user_get_grade_items"));
        Assert.Empty(app.Moodle.CallsOf("mod_assign_get_submission_status"));
        Assert.False(await lab.Db(db => db.CampusVirtualCourses.AnyAsync(c => c.UserId == student.Id)));

        // Listing them makes the rows and brings both checks forward to the next tick.
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        var state = await lab.Db(db => db.CampusVirtualPollStates.SingleAsync(s => s.UserId == student.Id));
        Assert.Equal(PollChecks.Grades | PollChecks.Counts, new CampusVirtualPollerOptions().Due(state, lab.Clock.GetUtcNow()) & (PollChecks.Grades | PollChecks.Counts));
        await lab.Poll(student.Id, PollChecks.Grades | PollChecks.Counts);
        Assert.NotEmpty(app.Moodle.CallsOf("gradereport_user_get_grade_items"));
        Assert.NotEmpty(app.Moodle.CallsOf(MoodleFunctions.CourseOverview));
        Assert.Empty(app.Moodle.CallsOf("mod_assign_get_submission_status")); // it would log "feedback viewed" (api#112)
    }

    /// <summary>A whole poll, every check due, the courses kept: nothing it calls records anything on Campus Virtual for
    /// the student, and nothing is a write (CampusPulse-ro/api#112).</summary>
    [PostgresFact]
    public async Task A_poll_never_makes_a_read_with_a_side_effect_or_a_write()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        await app.Read<CampusVirtualCourseList>(await app.Get(student, "/me/campus-virtual/courses"));
        var before = app.Moodle.Calls.Count;

        Assert.Equal(PollChecks.All, await lab.Poll(student.Id));
        var polled = app.Moodle.Calls.Skip(before).Select(c => c.Function).ToList();
        Assert.Contains(MoodleFunctions.CourseOverview, polled);
        Assert.Contains("gradereport_user_get_grade_items", polled);
        Assert.DoesNotContain(polled, f => MoodleFunctions.SideEffectReads.ContainsKey(f) || MoodleFunctions.Write.Contains(f));
    }

    [PostgresFact]
    public async Task A_refused_token_stops_the_poll_and_asks_the_student_to_reconnect()
    {
        using var lab = new Lab(factory);
        var app = lab.App;
        var student = await app.ConnectedStudent(moodleUserId: 3);
        app.Moodle.Tokens.Remove(student.MoodleToken);

        Assert.Equal(PollChecks.None, await lab.Poll(student.Id));
        var status = await app.Read<JsonElement>(await app.Get(student, "/me/campus-virtual"));
        Assert.Equal("reconnect", status.GetProperty("status").GetString());
        Assert.Equal(PollChecks.None, await lab.Poll(student.Id)); // and it isn't polled again
    }
}
