using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>File names reach Moodle as PHP reads them: raw UTF-8 in <c>filename="…"</c>.</summary>
public sealed class MoodleUploadNameTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly MoodleSession Session = new(Guid.Parse("01938a4b-0000-7000-8000-000000000003"), Token);

    [Theory]
    [InlineData("notițe laborator.pdf", "notițe laborator.pdf")]
    [InlineData("Proiect șăîâț ȘĂÎÂȚ v2.docx", "Proiect șăîâț ȘĂÎÂȚ v2.docx")]
    [InlineData("report \"final\".pdf", "report final.pdf")]
    [InlineData("Lab 3 & 4's.pdf", "Lab 3  4s.pdf")]
    [InlineData("plain.c", "plain.c")]
    public async Task A_file_name_goes_to_Moodle_as_raw_utf8(string name, string stored)
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") }, Options.Create(new CampusVirtualOptions()),
            new Logger<MoodleClient>(LoggerFactory.Create(_ => { })));
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4 tiny");

        await client.UploadDraftFileAsync(Session, 600000001, name, "application/pdf", new MemoryStream(bytes), bytes.Length, CancellationToken.None);

        var file = Assert.Single(moodle.Drafts[600000001]);
        Assert.Equal(stored, file.FileName); // PHP keeps an RFC 2047 "=?utf-8?B?…?=" name as it is
        Assert.Equal(bytes, file.Bytes);
        var fields = Assert.Single(moodle.CallsOf("upload")).Fields;
        Assert.Equal(("draft", "600000001"), (fields["filearea"], fields["itemid"]));
    }
}

/// <summary>Hand-ins: kept files, and a save that finishes after the client goes.</summary>
public sealed class CampusVirtualHandInTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long Course = 7;

    [PostgresFact]
    public async Task A_save_keeps_the_files_it_names_copies_them_first_and_adds_the_new_ones()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 3)]);
        var notes = Encoding.UTF8.GetBytes("notes, version 1");
        var report = Encoding.UTF8.GetBytes("the report");

        var first = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("notițe laborator.pdf", notes)]));
        var kept = Assert.Single(first.Submission.Files);
        Assert.Equal("notițe laborator.pdf", kept.Name);
        Assert.NotNull(kept.FileId);
        // The proxy serves a submitted file to its student.
        Assert.Equal(notes, await (await app.Get(student, $"/me/campus-virtual/files/{kept.FileId}")).Content.ReadAsByteArrayAsync());

        var second = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Save(student, Course, 5, files: [("raport.pdf", report)], keep: [kept.FileId!.Value]));

        Assert.Equal(["notițe laborator.pdf", "raport.pdf"], second.Submission.Files.Select(f => f.Name));
        var save = app.Moodle.CallsOf("mod_assign_save_submission").Last().Fields;
        var area = app.Moodle.Drafts[long.Parse(save["plugindata[files_filemanager]"])];
        Assert.Equal(["notițe laborator.pdf", "raport.pdf"], area.Select(f => f.FileName)); // the kept one first
        Assert.Equal(notes, area[0].Bytes);
        Assert.Equal(report, area[1].Bytes);

        // Keeping only: the new set is that file alone.
        var onlyKept = await app.Read<CampusVirtualAssignmentDetail>(
            await app.Save(student, Course, 5, keep: [second.Submission.Files.Single(f => f.Name == "raport.pdf").FileId!.Value]));
        Assert.Equal(["raport.pdf"], onlyKept.Submission.Files.Select(f => f.Name));
    }

    [PostgresFact]
    public async Task Kept_files_are_checked_with_the_new_ones_before_anything_is_sent()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 2)]);
        var first = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("a.pdf", [1, 2, 3])]));
        var a = first.Submission.Files.Single().FileId!.Value;
        var saves = app.Moodle.CallsOf("mod_assign_save_submission").Count();
        var uploads = app.Moodle.CallsOf("upload").Count();

        async Task<IReadOnlyList<string>> KindsOf(HttpResponseMessage response)
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
            Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
            return [.. body.GetProperty("inputProblems").EnumerateArray().Select(p => p.GetProperty("kind").GetString()!)];
        }

        Assert.Equal(["unknownFile"], await KindsOf(await app.Save(student, Course, 5, keep: [Guid.NewGuid()])));
        Assert.Equal(["duplicate"], await KindsOf(await app.Save(student, Course, 5, files: [("A.pdf", [4])], keep: [a])));
        Assert.Equal(["tooMany"], await KindsOf(await app.Save(student, Course, 5, files: [("b.pdf", [4]), ("c.pdf", [5])], keep: [a])));
        Assert.Equal(saves, app.Moodle.CallsOf("mod_assign_save_submission").Count()); // none of those went out
        Assert.Equal(uploads, app.Moodle.CallsOf("upload").Count());

        // A save that would leave the submission empty (no file, no text) isn't sent: Moodle refuses one.
        Assert.Equal(["empty"], await KindsOf(await app.Save(student, Course, 5, keep: [])));
        Assert.Equal(saves, app.Moodle.CallsOf("mod_assign_save_submission").Count());
    }

    /// <summary>Names with characters Moodle drops (CampusPulse-ro/api#159): checked, sent and answered as Moodle keeps them, so a
    /// corrected file beside the kept one is said to be a duplicate instead of being left out.</summary>
    [PostgresFact]
    public async Task Names_are_checked_as_Moodle_keeps_them()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 3)]);

        var first = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("Lab 3 & 4's.pdf", [1])]));
        var stored = Assert.Single(first.Submission.Files);
        Assert.Equal("Lab 3  4s.pdf", stored.Name);

        var (status, type, body) = await CampusVirtualApp.ProblemOf(
            await app.Save(student, Course, 5, files: [("Lab 3 & 4's.pdf", [1, 2])], keep: [stored.FileId!.Value]));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input", "duplicate", "Lab 3  4s.pdf"), (status, type,
            body.GetProperty("inputProblems")[0].GetProperty("kind").GetString(), body.GetProperty("inputProblems")[0].GetProperty("name").GetString()));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-request"), await AccountsApp.Problem(await app.Save(student, Course, 5, files: [("&", [1])])));
    }

    /// <summary>A file Moodle leaves out in a 200 answer stops the save: nothing is handed in without it.</summary>
    [PostgresFact]
    public async Task A_file_Moodle_leaves_out_stops_the_save()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 3)]);
        app.Moodle.Override = call => call.Function == "upload" && call.Files.Single().FileName == "big.pdf"
            ? FakeMoodle.Json(new[] { new { filename = "big.pdf", errortype = "fileoversized", error = "The file is too large." } })
            : null;

        var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 5, files: [("a.pdf", [1]), ("big.pdf", [2])]));

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused", "The file is too large."),
            (status, type, body.GetProperty("reasons")[0].GetString()));
        Assert.False(body.TryGetProperty("changed", out _));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SaveSubmission));
    }

    /// <summary>The words of the text that goes out are counted before anything is sent, a stored one's too; and when Moodle
    /// refuses all the same, having replaced the files, the answer says to read again.</summary>
    [PostgresFact]
    public async Task A_refused_text_doesnt_replace_the_files_unnoticed()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", onlineText: true, wordLimit: 3, files: true, maxFiles: 3)]);
        app.Moodle.Submissions[5] = new FakeMoodle.Submission { Status = "draft", TextHtml = "<p>one two three four</p>", Files = [("old.pdf", 3)] };

        var (status, _, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 5, files: [("new.pdf", [1])]));
        Assert.Equal((HttpStatusCode.BadRequest, "tooManyWords", 4), (status, body.GetProperty("inputProblems")[0].GetProperty("kind").GetString(),
            body.GetProperty("inputProblems")[0].GetProperty("words").GetInt32()));
        Assert.Empty(app.Moodle.CallsOf("upload"));

        // The teacher lowers the limit between our read and the save.
        app.Moodle.Override = call =>
        {
            if (call.Function == MoodleFunctions.SaveSubmission)
            {
                app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", onlineText: true, wordLimit: 1, files: true, maxFiles: 3)]);
            }

            return null;
        };
        (status, var type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 5, text: "one two", files: [("new.pdf", [1])]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-write-refused", true), (status, type, body.GetProperty("changed").GetBoolean()));
        Assert.Equal(["new.pdf"], app.Moodle.Submissions[5].Files.Select(f => f.Name));
    }

    /// <summary>A group assignment's submission is the group's (CampusPulse-ro/api#161): what a teammate handed in, its files
    /// opened with the student's own access, its comments, and whose it is.</summary>
    [PostgresFact]
    public async Task A_group_assignment_shows_the_groups_submission()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Team project", onlineText: true, files: true, group: true)]);
        app.Moodle.Answers["core_group_get_activity_allowed_groups"] = _ => JsonNode.Parse("""
            { "groups": [{ "id": 3, "name": "Other" }, { "id": 4, "name": "Team &amp; Co" }], "canaccessallgroups": false, "warnings": [] }
            """)!;
        app.Moodle.Submissions[5] = new FakeMoodle.Submission
        {
            Status = "submitted",
            ModifiedAt = 1764200000,
            Group = (4, [3302, 3303]),
            Team = new FakeMoodle.Submission { Status = "draft", ModifiedAt = 1764300000, TextHtml = "<p>The teammate's text</p>", Files = [("teammate.txt", 23)] },
        };
        app.Moodle.FileBytes[FakeMoodle.SubmittedFilePath(5, "teammate.txt")] = (Encoding.UTF8.GetBytes("the teammate wrote this"), "text/plain");
        async Task<CampusVirtualAssignmentDetail> Read() =>
            await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/5"));

        var detail = await Read();

        Assert.Equal((CampusVirtualSubmissionStatus.Draft, "The teammate's text", DateTimeOffset.FromUnixTimeSeconds(1764300000)),
            (detail.Submission.Status, detail.Submission.Text, detail.Submission.ModifiedAt!.Value));
        var file = Assert.Single(detail.Submission.Files);
        Assert.Equal("the teammate wrote this", await (await app.Get(student, $"/me/campus-virtual/files/{file.FileId}")).Content.ReadAsStringAsync());
        Assert.Equal(new CampusVirtualSubmissionGroup("Team & Co", false, 2, true), detail.Submission.Group);
        Assert.Equal(CampusVirtualNotEditable.NeedsCampusVirtual, detail.Actions.Reason);

        // Comments hang off the group's submission; Moodle refuses the student's own record's.
        await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/5/comments");
        Assert.Equal("51", app.Moodle.CallsOf(MoodleFunctions.Comments).Last().Fields["itemid"]);

        // In no group or in several: everyone who is hands in together. An ordinary assignment has no group.
        app.Moodle.Submissions[5].Group = (null, []);
        app.Moodle.Submissions[5].Status = "draft";
        Assert.Equal(new CampusVirtualSubmissionGroup(null, true, 0, false), (await Read()).Submission.Group);
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", onlineText: true)]);
        app.Moodle.Submissions[5] = new FakeMoodle.Submission();
        Assert.Null((await Read()).Submission.Group);
    }

    [PostgresFact]
    public async Task Nothing_is_sent_for_a_group_assignment()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Team project", onlineText: true, files: true, group: true)]);
        app.Moodle.Submissions[5] = new FakeMoodle.Submission
        {
            Status = "draft",
            Team = new FakeMoodle.Submission { Status = "draft", TextHtml = "<p>The teammate's text</p>", Files = [("teammate.txt", 23)] },
        };

        var detail = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/5"));
        Assert.True(detail.Assignment.GroupWork);
        Assert.Equal(new CampusVirtualActions(false, false, CampusVirtualNotEditable.NeedsCampusVirtual), detail.Actions);

        async Task Refused(HttpResponseMessage response)
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
            Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed", "needsCampusVirtual"), (status, type, body.GetProperty("reason").GetString()));
        }

        await Refused(await app.Save(student, Course, 5, files: [("mine.pdf", [1])]));
        await Refused(await app.Save(student, Course, 5, text: "mine"));
        await Refused(await app.Accounts.Send(HttpMethod.Post, $"/me/campus-virtual/courses/{Course}/assignments/5/submission/submit-for-grading",
            new { acceptStatement = true }, student.AccessToken));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SaveSubmission));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SubmitForGrading));
        Assert.Empty(app.Moodle.CallsOf("upload"));
    }

    [PostgresFact]
    public async Task A_save_finishes_and_is_read_again_after_the_client_goes()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 3)]);
        using var gone = new CancellationTokenSource();
        // The phone freezes the app once the API has the body: the client gives up while Moodle saves.
        app.Moodle.Override = call =>
        {
            if (call.Function == "mod_assign_save_submission")
            {
                gone.Cancel();
            }

            return null;
        };
        var statusReads = app.Moodle.CallsOf("mod_assign_get_submission_status").Count();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            app.Save(student, Course, 5, files: [("raport final.pdf", Encoding.UTF8.GetBytes("pdf"))], cancellationToken: gone.Token));

        // The API went on: saved, read again, and the outcome logged with the client gone.
        var expected = $"Campus Virtual submission save for {student.Id}: done; client gone";
        var until = DateTime.UtcNow + Patience.Long;
        while (DateTime.UtcNow < until && !app.Logs.Entries.Any(e => e.Message == expected))
        {
            await Task.Delay(25);
        }

        Assert.Contains(app.Logs.Entries, e => e.Message == expected);
        Assert.Single(app.Moodle.CallsOf("mod_assign_save_submission"));
        Assert.True(app.Moodle.CallsOf("mod_assign_get_submission_status").Count() >= statusReads + 2); // before and after the save
        app.Moodle.Override = null;
        var now = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/5"));
        Assert.Equal(["raport final.pdf"], now.Submission.Files.Select(f => f.Name));
    }

    [PostgresFact]
    public async Task A_forum_attachment_keeps_its_utf8_name_and_the_post_is_logged()
    {
        using var app = new CampusVirtualApp(factory, baseUrl: LabFixtures.Site);
        LabFixtures.Use(app.Moodle);
        LabForums.Use(app.Moodle, LabForums.Posts(), LabForums.Forums());
        app.Moodle.Answers["mod_forum_add_discussion"] = _ => LabFixtures.Response("mod_forum_add_discussion");
        var student = await app.ConnectedStudent(moodleUserId: 3);
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
        var form = new MultipartFormDataContent
        {
            { new StringContent("Întrebare", Encoding.UTF8), "subject" },
            { new StringContent("Vezi diagrama.", Encoding.UTF8), "message" },
            { new StringContent("[{\"name\":\"diagramă nouă.png\",\"bytes\":4}]", Encoding.UTF8), "files" },
        };
        var part = new ByteArrayContent(png);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "file", "diagram.png");
        var request = new HttpRequestMessage(HttpMethod.Post, "/me/campus-virtual/forums/149/discussions") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);

        Assert.Equal(HttpStatusCode.OK, (await app.Accounts.Client.SendAsync(request)).StatusCode);

        Assert.Equal("diagramă nouă.png", Assert.Single(Assert.Single(app.Moodle.CallsOf("upload")).Files).FileName);
        Assert.Contains(app.Logs.Entries, e => e.Message == $"Campus Virtual forum post for {student.Id}: done; client connected");
    }
}
