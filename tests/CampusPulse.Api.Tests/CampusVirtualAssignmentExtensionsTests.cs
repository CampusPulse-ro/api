using System.Net;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Tests;

/// <summary>The lists' <c>extensionDue</c>, remembered from the student's own reads of each assignment (CampusPulse-ro/api#122):
/// no call of their own, dropped when the assignment's dates change, a read without one, or disconnecting.</summary>
public sealed class CampusVirtualAssignmentExtensionsTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static readonly DateTimeOffset Due = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds());
    private static readonly DateTimeOffset Extension = Due.AddDays(5);

    private static CampusVirtualApp App(PostgresAppFactory factory, out FakeMoodle moodle)
    {
        var app = new CampusVirtualApp(factory);
        moodle = app.Moodle;
        Course(moodle, Due);
        moodle.Submissions[101] = new FakeMoodle.Submission { ExtensionDue = Extension.ToUnixTimeSeconds() };
        moodle.Events = Events(Due);
        return app;
    }

    /// <summary>Course 3 with Lab 1 (assignment 101, cmid 201) due at <paramref name="due"/> and Lab 2, no extension.</summary>
    private static void Course(FakeMoodle moodle, DateTimeOffset due) => moodle.Courses[3] = ("Distributed systems and algorithms",
    [
        FakeMoodle.Assignment(101, 201, 3, "Lab 1", onlineText: true, due: due.ToUnixTimeSeconds()),
        FakeMoodle.Assignment(102, 202, 3, "Lab 2", onlineText: true, due: due.ToUnixTimeSeconds()),
    ]);

    /// <summary>The calendar's due events for both, overdue, as Moodle lists them: its own due date, never the extension.</summary>
    private static JsonNode Events(DateTimeOffset due)
    {
        JsonObject Event(long id, long cmid, string name) => new()
        {
            ["id"] = id,
            ["name"] = $"{name} is due",
            ["activityname"] = name,
            ["modulename"] = "assign",
            ["instance"] = cmid,
            ["eventtype"] = "due",
            ["timestart"] = due.ToUnixTimeSeconds(),
            ["timesort"] = due.ToUnixTimeSeconds(),
            ["overdue"] = true,
            ["url"] = $"https://cv.test/mod/assign/view.php?id={cmid}",
        };
        return new JsonObject { ["events"] = new JsonArray(Event(1, 201, "Lab 1"), Event(2, 202, "Lab 2")), ["firstid"] = 1, ["lastid"] = 2 };
    }

    private static async Task<(DateTimeOffset? Lab1, DateTimeOffset? Lab2)> Lists(CampusVirtualApp app, CampusVirtualApp.Student student,
        bool deadlines = false)
    {
        if (deadlines)
        {
            var events = await app.Read<List<CampusVirtualDeadline>>(await app.Get(student,
                $"/me/campus-virtual/deadlines?from={Uri.EscapeDataString(Due.AddDays(-1).ToString("O"))}"));
            return (events.Single(e => e.Cmid == 201).ExtensionDue, events.Single(e => e.Cmid == 202).ExtensionDue);
        }

        var list = await app.Read<List<CampusVirtualAssignment>>(await app.Get(student, "/me/campus-virtual/assignments"));
        return (list.Single(a => a.Id == 101).ExtensionDue, list.Single(a => a.Id == 102).ExtensionDue);
    }

    private async Task<int> Remembered(Guid userId)
    {
        await using var db = factory.CreateDbContext();
        return await db.CampusVirtualAssignmentExtensions.CountAsync(e => e.UserId == userId);
    }

    [PostgresFact]
    public async Task The_students_own_read_remembers_the_extension_for_both_lists_with_no_call_of_their_own()
    {
        using var app = App(factory, out var moodle);
        var student = await app.ConnectedStudent();
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), await Lists(app, student)); // unknown until it is opened
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), await Lists(app, student, deadlines: true));

        var detail = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, "/me/campus-virtual/courses/3/assignments/101"));
        Assert.Equal((Extension, Extension), (detail.Assignment.ExtensionDue!.Value, detail.Submission.ExtensionDueAt!.Value));
        var statusReads = moodle.CallsOf(MoodleFunctions.SubmissionStatus).Count();

        Assert.Equal(((DateTimeOffset?)Extension, (DateTimeOffset?)null), await Lists(app, student));
        Assert.Equal(((DateTimeOffset?)Extension, (DateTimeOffset?)null), await Lists(app, student, deadlines: true));
        Assert.Equal(statusReads, moodle.CallsOf(MoodleFunctions.SubmissionStatus).Count()); // the lists read no assignment's status
    }

    [PostgresFact]
    public async Task A_read_without_one_or_a_changed_date_drops_it_and_disconnecting_removes_it()
    {
        using var app = App(factory, out var moodle);
        var student = await app.ConnectedStudent();
        await app.Get(student, "/me/campus-virtual/courses/3/assignments/101");
        Assert.Equal(1, await Remembered(student.Id));

        // The teacher took it back: the next read says none.
        moodle.Submissions[101].ExtensionDue = null;
        await app.Get(student, "/me/campus-virtual/courses/3/assignments/101");
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), await Lists(app, student));
        Assert.Equal(0, await Remembered(student.Id));

        // Granted again, then the assignment's due date moved: it may no longer hold, so the list drops it.
        moodle.Submissions[101].ExtensionDue = Extension.ToUnixTimeSeconds();
        await app.Get(student, "/me/campus-virtual/courses/3/assignments/101");
        Course(moodle, Due.AddDays(1));
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), await Lists(app, student));
        Assert.Equal(0, await Remembered(student.Id));

        // A calendar event with another due date than the one it was read for drops it too.
        Course(moodle, Due);
        await app.Get(student, "/me/campus-virtual/courses/3/assignments/101");
        moodle.Events = Events(Due.AddHours(3));
        var events = await app.Read<List<CampusVirtualDeadline>>(await app.Get(student,
            $"/me/campus-virtual/deadlines?from={Uri.EscapeDataString(Due.AddDays(-1).ToString("O"))}"));
        Assert.Null(events.Single(e => e.Cmid == 201).ExtensionDue);
        Assert.Equal(0, await Remembered(student.Id));

        // Disconnecting removes what is left.
        moodle.Events = Events(Due);
        await app.Get(student, "/me/campus-virtual/courses/3/assignments/101");
        Assert.Equal(1, await Remembered(student.Id));
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: student.AccessToken)).StatusCode);
        Assert.Equal(0, await Remembered(student.Id));
    }
}
