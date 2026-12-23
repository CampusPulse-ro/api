using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CampusPulse.Api.Push;
using CampusPulse.Api.Timetable;
using CampusPulse.Api.Timetable.Import;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Timetable;
using CampusPulse.Domain.Users;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>The import against a real, migrated Postgres. Each test imports into its own academic year,
/// so they don't see each other's rows (programmes and rooms are shared, as in production). Every name in
/// the workbooks is invented.</summary>
public sealed class TimetableImportTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    /// <summary>The overrides for another academic year: its first semester begins on the Monday from 28 September on, with its break and
    /// day off as many days later; with <paramref name="firstWeek"/>, only the first week moves.</summary>
    private static string OverridesFor(string academicYear, string? firstWeek = null, string? renameSource = null)
    {
        var yaml = TimetableParserTests.Overrides.Replace("academicYear: \"2030-2031\"", $"academicYear: \"{academicYear}\"");
        var monday = new DateOnly(int.Parse(academicYear[..4], System.Globalization.CultureInfo.InvariantCulture), 9, 28);
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        var later = monday.DayNumber - new DateOnly(2030, 9, 30).DayNumber;
        foreach (var date in firstWeek is null ? (string[])["2030-09-30", "2030-12-02", "2030-12-23", "2031-01-05"] : ["2030-09-30"])
        {
            yaml = yaml.Replace($"\"{date}\"", $"\"{firstWeek ?? DateOnly.Parse(date, null).AddDays(later).ToString("yyyy-MM-dd", null)}\"");
        }

        return renameSource is null ? yaml : yaml.Replace("orar: { sheets:", $"{renameSource}: {{ sheets:");
    }

    private static ImportFile File(ImportOverrides overrides, TimetableWorkbook workbook, string fileName = "orar.xlsx")
    {
        var bytes = workbook.Bytes();
        using var stream = new MemoryStream(bytes);
        var sheets = SheetGrid.Load(stream);
        var source = overrides.SourceOf([.. sheets.Select(s => s.Name)], out var problem) ?? throw new InvalidOperationException(problem);
        return new ImportFile(source, fileName, ImportTimetableCommand.Sha256(bytes), new SheetParser(overrides).Parse(source, fileName, sheets));
    }

    private async Task<(int Exit, string Output)> Import(string overridesYaml, IReadOnlyList<(TimetableWorkbook Workbook, string Name)> workbooks,
        bool dryRun = false, bool force = false, string overridesSha = "overrides-1")
    {
        var overrides = ImportOverrides.Parse(overridesYaml);
        var output = new StringWriter();
        await using var db = factory.CreateDbContext();
        var exit = await new TimetableImporter(db, TimeProvider.System, output)
            .RunAsync(overrides, overridesSha.PadRight(64, '0')[..64], [.. workbooks.Select(w => File(overrides, w.Workbook, w.Name))],
                dryRun, force, CancellationToken.None);
        return (exit, output.ToString());
    }

    private Task<(int Exit, string Output)> Import(string academicYear, TimetableWorkbook workbook, string fileName = "orar.xlsx",
        bool dryRun = false, bool force = false, string overridesSha = "overrides-1") =>
        Import(OverridesFor(academicYear), [(workbook, fileName)], dryRun, force, overridesSha);

    private async Task<(Guid Semester, int Groups, int Offered, int Subjects, int Slots, int Offers, int Notes, int Runs)> Counts(string academicYear)
    {
        await using var db = factory.CreateDbContext();
        var semester = await db.Semesters.SingleAsync(s => s.AcademicYear == academicYear);
        var subjectIds = await db.Subjects.Where(s => s.SemesterId == semester.Id).Select(s => s.Id).ToListAsync();
        return (semester.Id,
            await db.StudyGroups.CountAsync(g => g.SemesterId == semester.Id),
            await db.StudyGroups.CountAsync(g => g.SemesterId == semester.Id && g.RetiredAt == null),
            subjectIds.Count,
            await db.TimetableSlots.CountAsync(s => s.SemesterId == semester.Id),
            await db.OfferedSlots.CountAsync(o => subjectIds.Contains(o.SubjectId)),
            await db.TimetableNotes.CountAsync(n => n.SemesterId == semester.Id),
            await db.TimetableImportRuns.CountAsync(r => r.SemesterId == semester.Id));
    }

    /// <summary>A student (by oid) in a group, with a subject and maybe an offered slot picked.</summary>
    private async Task<(Guid UserId, string Oid)> Student(Guid? groupId, Guid? subjectId = null, Guid? offerId = null)
    {
        await using var db = factory.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var user = User.FromUpt(oid, $"{oid}@student.example", "Ana", now);
        db.Users.Add(user);
        var settings = new StudentSettings(user.Id, now);
        settings.SetStudyGroup(groupId, now);
        db.StudentSettings.Add(settings);
        if (subjectId is { } subject)
        {
            var pick = new StudentSubject(user.Id, subject, now);
            pick.Pick(offerId, now);
            db.StudentSubjects.Add(pick);
        }

        await db.SaveChangesAsync();
        return (user.Id, oid);
    }

    [PostgresFact]
    public async Task An_import_writes_the_workbook_and_the_same_workbook_again_is_skipped()
    {
        using var workbook = TimetableParserTests.Workbook();
        var parsed = File(ImportOverrides.Parse(OverridesFor("2031-2032")), workbook).Parsed;

        var (exit, output) = await Import("2031-2032", workbook);

        Assert.Equal(ImportExit.Done, exit);
        var counts = await Counts("2031-2032");
        Assert.Equal((parsed.Groups.Count, parsed.Subjects.Count, parsed.Slots.Count, parsed.Offers.Count, parsed.Notes.Count, 1),
            (counts.Groups, counts.Subjects, counts.Slots, counts.Offers, counts.Notes, counts.Runs));
        Assert.Contains("Imported 1 workbook(s) into 2031-2032 semester 1.", output);

        await using (var db = factory.CreateDbContext())
        {
            var semester = await db.Semesters.Include(s => s.Weeks).Include(s => s.NonTeachingDays).Include(s => s.Breaks)
                .SingleAsync(s => s.Id == counts.Semester);
            Assert.Equal((14, new DateOnly(2032, 1, 5)), (semester.WeekCount, semester.Weeks.Single(w => w.Number == 13).StartsOn));
            Assert.Equal(new CalendarName("Zi libera", "Day off"), Assert.Single(semester.NonTeachingDays).Reason);
            var winter = Assert.Single(semester.Breaks);
            Assert.Equal((new DateOnly(2031, 12, 22), new DateOnly(2032, 1, 4), new CalendarName("Vacanta de iarna", "Winter break")),
                (winter.From, winter.To, winter.Name));
            var run = await db.TimetableImportRuns.SingleAsync(r => r.SemesterId == counts.Semester);
            Assert.Equal(("orar", "orar.xlsx", SheetParser.Version), (run.Source, run.FileName, run.ParserVersion));
            Assert.Equal(["An 1", "An 2", "An 3", "An 1 MDATA"], run.Sheets);
            var course = await db.TimetableSlots.Include(s => s.Groups).SingleAsync(s => s.SemesterId == counts.Semester && s.SourceCell == "An 1!C5:H5");
            Assert.Equal((6, "A. Testescu", "1-10"), (course.Groups.Count, course.Teacher, course.Weeks.ToString()));
        }

        var again = await Import("2031-2032", workbook);

        Assert.Contains("already imported", again.Output);
        Assert.Equal(counts, await Counts("2031-2032"));
    }

    [PostgresFact]
    public async Task Subjects_get_their_Campus_Virtual_course_and_a_changed_mapping_updates_it()
    {
        using var workbook = TimetableParserTests.Workbook();
        var yaml = OverridesFor("2042-2043") + "\n" + TimetableParserTests.CampusVirtualSection;

        var (exit, output) = await Import(yaml, [(workbook, "orar.xlsx")]);

        Assert.Equal(ImportExit.Done, exit);
        var subjects = File(ImportOverrides.Parse(yaml), workbook).Parsed.Subjects.Count;
        Assert.Contains($"; {subjects - 2} subjects without a Campus Virtual course.", output);
        Assert.Equal(4101, await CourseOf("2042-2043", "Geometria fractalilor"));
        Assert.Equal(4102, await CourseOf("2042-2043", "Pedagogia jocului"));
        Assert.Null(await CourseOf("2042-2043", "Logica senzorilor virtuali"));

        // A corrected mapping: the overrides changed, so the same workbook is imported again.
        var (again, againOutput) = await Import(yaml.Replace("id: 4101", "id: 4201"), [(workbook, "orar.xlsx")], overridesSha: "overrides-2");

        Assert.Equal(ImportExit.Done, again);
        Assert.Contains("   - ALFA y1 Geometria fractalilor [Fixed] cv:4101", againOutput);
        Assert.Contains("   + ALFA y1 Geometria fractalilor [Fixed] cv:4201", againOutput);
        Assert.Equal(4201, await CourseOf("2042-2043", "Geometria fractalilor"));
    }

    [PostgresFact]
    public async Task A_removed_entry_or_a_hand_entry_without_an_id_clears_the_course()
    {
        using var workbook = TimetableParserTests.Workbook();
        var yaml = OverridesFor("2043-2044") + "\n" + TimetableParserTests.CampusVirtualSection;
        Assert.Equal(ImportExit.Done, (await Import(yaml, [(workbook, "orar.xlsx")])).Exit);
        Assert.Equal((4101, 4102), (await CourseOf("2043-2044", "Geometria fractalilor"), await CourseOf("2043-2044", "Pedagogia jocului")));

        const string Geometry = "        \"GEOMETRIA fractalilor\": { id: 4101, shortname: \"S1-X-FAC-ALFA1-GF\" }\n";
        const string Pedagogy = "\"Pedagogia jocului\": { id: 4102, shortname: \"S1-X-FAC-PJ\" }";
        Assert.Contains(Geometry, yaml);
        Assert.Contains(Pedagogy, yaml);
        var changed = yaml.Replace(Geometry, "").Replace(Pedagogy, "\"Pedagogia jocului\": { hand: true }");

        Assert.Equal(ImportExit.Done, (await Import(changed, [(workbook, "orar.xlsx")], overridesSha: "overrides-2")).Exit);
        Assert.Null(await CourseOf("2043-2044", "Geometria fractalilor"));
        Assert.Null(await CourseOf("2043-2044", "Pedagogia jocului"));
    }

    private async Task<int?> CourseOf(string academicYear, string subject)
    {
        await using var db = factory.CreateDbContext();
        var semester = await db.Semesters.SingleAsync(s => s.AcademicYear == academicYear);
        return await db.Subjects.Where(s => s.SemesterId == semester.Id && s.Name == subject).Select(s => s.CampusVirtualCourseId).SingleAsync();
    }

    [PostgresFact]
    public async Task A_renamed_file_replaces_what_it_brought_instead_of_doubling_it()
    {
        using var first = TimetableParserTests.Workbook();
        await Import("2032-2033", first);
        var counts = await Counts("2032-2033");

        // The same workbook, downloaded again under another name.
        Assert.Equal(ImportExit.Done, (await Import("2032-2033", first, fileName: "Orar (1).xlsx", force: true)).Exit);
        var again = await Counts("2032-2033");
        Assert.Equal((counts.Groups, counts.Subjects, counts.Slots, counts.Offers, counts.Notes),
            (again.Groups, again.Subjects, again.Slots, again.Offers, again.Notes));

        // A newer version under a third name: its classes, not both.
        using var second = TimetableParserTests.Workbook(facultativeTimes: "Luni 16-18 Q202");
        Assert.Equal(ImportExit.Done, (await Import("2032-2033", second, fileName: "orar_v2.xlsx")).Exit);
        var newer = await Counts("2032-2033");
        Assert.Equal((counts.Slots, counts.Offers), (newer.Slots, newer.Offers));
    }

    [PostgresFact]
    public async Task A_source_id_that_changed_for_sheets_already_imported_is_refused()
    {
        using var workbook = TimetableParserTests.Workbook();
        await Import("2033-2034", workbook);
        var counts = await Counts("2033-2034");

        var (exit, output) = await Import(OverridesFor("2033-2034", renameSource: "orar-nou"), [(workbook, "orar.xlsx")]);

        Assert.Equal(ImportExit.Failed, exit);
        Assert.Contains("were imported under source orar", output);
        Assert.Equal(counts, await Counts("2033-2034"));
    }

    [PostgresFact]
    public async Task Changed_overrides_or_force_import_the_same_workbook_again()
    {
        using var workbook = TimetableParserTests.Workbook();
        await Import("2034-2035", workbook);

        Assert.DoesNotContain("already imported", (await Import("2034-2035", workbook, overridesSha: "overrides-2")).Output);
        Assert.DoesNotContain("already imported", (await Import("2034-2035", workbook, overridesSha: "overrides-2", force: true)).Output);

        Assert.Equal(3, (await Counts("2034-2035")).Runs);
    }

    /// <summary>How old the classes are, not how fresh the answer is (api#246): the date of the group's own workbook.</summary>
    [PostgresFact]
    public async Task The_timetable_says_when_the_groups_workbook_was_last_loaded()
    {
        const string year = "2047-2048";
        using var workbook = TimetableParserTests.Workbook();
        await Import(year, workbook);
        var (semester, _, _, _, _, _, _, _) = await Counts(year);
        var group = (await GroupOf(semester, "ALFA", 1, "X", "1.1")).Id;
        var (ana, nobody) = (await Student(group), await Student(null));
        async Task<DateTimeOffset> LastRun()
        {
            await using var db = factory.CreateDbContext();
            return await db.TimetableImportRuns.Where(r => r.SemesterId == semester).MaxAsync(r => r.ImportedAt);
        }

        var client = factory.CreateClient();
        var first = await LastRun();
        Assert.Equal(first, (await Get<TimetableResponse>(client, "/me/timetable?from=2047-10-07&to=2047-10-13", ana.Oid)).ImportedAt);
        Assert.Equal(first, (await Get<TimetableResponse>(client, $"/timetable/groups/{group}?from=2047-10-07&to=2047-10-13", ana.Oid)).ImportedAt);
        Assert.Null((await Get<TimetableResponse>(client, "/me/timetable", nobody.Oid)).ImportedAt);

        // The same workbook again changes nothing, and so isn't loaded; loaded anew, it is as of then.
        await Import(year, workbook);
        Assert.Equal(first, (await Get<TimetableResponse>(factory.CreateClient(), "/me/timetable?from=2047-10-07&to=2047-10-13", ana.Oid)).ImportedAt);
        await Import(year, workbook, force: true);
        var second = await LastRun();
        Assert.True(second > first);
        using var restarted = At("2047-10-08T10:00");
        Assert.Equal(second, (await Get<TimetableResponse>(restarted.CreateClient(), "/me/timetable?from=2047-10-07&to=2047-10-13", ana.Oid)).ImportedAt);
    }

    [PostgresFact]
    public async Task A_dry_run_prints_the_changes_checks_everything_and_writes_nothing()
    {
        using var workbook = TimetableParserTests.Workbook();

        var (exit, output) = await Import("2035-2036", workbook, dryRun: true);

        Assert.Equal(ImportExit.Done, exit);
        Assert.Contains("   + ALFA y1 X 1.2 | Wednesday 08:00-10:00 | Logica senzorilor virtuali Lab | room R426 | weeks 1-14 | -", output);
        Assert.Contains("Dry run: everything was checked and rolled back; nothing was written.", output);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.Semesters.AnyAsync(s => s.AcademicYear == "2035-2036"));
    }

    [PostgresFact]
    public async Task A_missing_sheet_is_refused_and_with_force_its_groups_and_subjects_are_retired_not_deleted()
    {
        using (var full = TimetableParserTests.Workbook())
        {
            await Import("2036-2037", full);
        }

        var before = await Counts("2036-2037");
        using var thinner = TimetableParserTests.Workbook(withAn2: false);

        var refused = await Import("2036-2037", thinner);

        Assert.Equal(ImportExit.Refused, refused.Exit);
        Assert.Contains("sheet \"An 2\" (in sources.orar) isn't in the workbook", refused.Output);
        Assert.Contains("Refused: ", refused.Output);
        Assert.Equal(before, await Counts("2036-2037"));

        var dry = await Import("2036-2037", thinner, dryRun: true);
        Assert.Equal((ImportExit.Refused, true), (dry.Exit, dry.Output.Contains("Dry run: this would be refused", StringComparison.Ordinal)));

        Assert.Equal(ImportExit.Done, (await Import("2036-2037", thinner, force: true)).Exit);
        var after = await Counts("2036-2037");
        Assert.Equal(before.Groups, after.Groups);              // nothing deleted
        Assert.Equal(before.Offered - 2, after.Offered);        // the An 2 groups (1.1, 1.2) are no longer offered
        await using var db = factory.CreateDbContext();
        Assert.All(await db.Subjects.Where(s => s.SemesterId == before.Semester && s.Name == "Programare Kotlin").ToListAsync(),
            s => Assert.NotNull(s.RetiredAt));
    }

    [PostgresFact]
    public async Task A_renamed_subject_and_a_vanished_group_with_students_are_counted_refused_and_with_force_kept_as_no_longer_offered()
    {
        using (var first = TimetableParserTests.Workbook())
        {
            await Import("2037-2038", first);
        }

        var semesterId = (await Counts("2037-2038")).Semester;
        Guid groupX, groupY, facultative, facultativeOffer, kotlin;
        await using (var db = factory.CreateDbContext())
        {
            var groups = await db.StudyGroups.Where(g => g.SemesterId == semesterId).ToListAsync();
            groupX = groups.Single(g => g.Series == "X" && g.Label == "1.2").Id;
            groupY = groups.Single(g => g.Series == "Y" && g.Label == "1.1").Id;
            var subjects = await db.Subjects.Where(s => s.SemesterId == semesterId).ToListAsync();
            facultative = subjects.Single(s => s.Name == "Pedagogia jocului").Id;
            kotlin = subjects.Single(s => s.Name == "Programare Kotlin").Id;
            facultativeOffer = (await db.OfferedSlots.SingleAsync(o => o.SubjectId == facultative)).Id;
        }

        var inX = await Student(groupX, facultative, facultativeOffer);
        var inY = await Student(groupY);

        // The next file: series Y is gone, and the facultative subject is renamed.
        using var second = TimetableParserTests.Workbook(withSeries2: false, facultativeName: "Pedagogia jocului aplicata");
        var refused = await Import("2037-2038", second);

        Assert.Equal(ImportExit.Refused, refused.Exit);
        Assert.Contains("for students: 1 whose study group is no longer offered, 1 chosen subjects no longer offered (both kept, shown as such), "
            + "1 picked offered slots cleared", refused.Output);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(facultativeOffer, (await db.StudentSubjects.SingleAsync(s => s.UserId == inX.UserId)).OfferedSlotId);
        }

        Assert.Equal(ImportExit.Done, (await Import("2037-2038", second, force: true)).Exit);

        await using (var db = factory.CreateDbContext())
        {
            // Retired, not deleted: the student keeps both, the pick of the offer that went is cleared.
            Assert.NotNull((await db.StudyGroups.SingleAsync(g => g.Id == groupY)).RetiredAt);
            Assert.Equal(groupY, (await db.StudentSettings.SingleAsync(s => s.UserId == inY.UserId)).StudyGroupId);
            Assert.NotNull((await db.Subjects.SingleAsync(s => s.Id == facultative)).RetiredAt);
            var choice = await db.StudentSubjects.SingleAsync(s => s.UserId == inX.UserId);
            Assert.Equal((facultative, (Guid?)null), (choice.SubjectId, choice.OfferedSlotId));
            Assert.True(await db.Subjects.AnyAsync(s => s.SemesterId == semesterId && s.Name == "Pedagogia jocului aplicata" && s.RetiredAt == null));
            Assert.Null((await db.Subjects.SingleAsync(s => s.Id == kotlin)).RetiredAt);
        }

        var client = factory.CreateClient();
        var settings = await Get<StudentSettingsResponse>(client, "/me/settings", inY.Oid);
        Assert.Equal((groupY, true), (settings.StudyGroup?.Id, settings.NoLongerOffered));
        var chosen = Assert.Single(await Get<List<StudentSubjectResponse>>(client, "/me/subjects", inX.Oid));
        Assert.Equal((facultative, true, (Guid?)null), (chosen.SubjectId, chosen.NoLongerOffered, chosen.OfferedSlotId));

        // Back in a later file: offered again, with the student still in it.
        using var third = TimetableParserTests.Workbook();
        Assert.Equal(ImportExit.Done, (await Import("2037-2038", third, force: true)).Exit);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Null((await db.StudyGroups.SingleAsync(g => g.Id == groupY)).RetiredAt);
        }
    }

    /// <summary>An offer whose room is now read differently (renamed, or a room written with its building, #66) is the
    /// same offer: the students' picks stay, nothing is refused, and the room nothing uses any more goes.</summary>
    [PostgresFact]
    public async Task An_offer_in_another_room_keeps_its_picks_and_the_unused_room_goes()
    {
        using (var first = TimetableParserTests.Workbook(facultativeTimes: "Luni 14-16 Q271"))
        {
            await Import("2039-2040", first);
        }

        var semesterId = (await Counts("2039-2040")).Semester;
        Guid group, facultative, offer;
        await using (var db = factory.CreateDbContext())
        {
            group = (await db.StudyGroups.Where(g => g.SemesterId == semesterId).ToListAsync()).Single(g => g.Series == "X" && g.Label == "1.2").Id;
            facultative = (await db.Subjects.SingleAsync(s => s.SemesterId == semesterId && s.Name == "Pedagogia jocului")).Id;
            offer = (await db.OfferedSlots.SingleAsync(o => o.SubjectId == facultative)).Id;
        }

        var student = await Student(group, facultative, offer);
        using var second = TimetableParserTests.Workbook(facultativeTimes: "Luni 14-16 Q272");
        var result = await Import("2039-2040", second);

        Assert.Equal(ImportExit.Done, result.Exit);
        Assert.Contains("0 picked offered slots cleared", result.Output);
        Assert.Contains("rooms no class uses any more, removed: Q271", result.Output);
        Assert.Contains("offer kept in another room (picks kept): ", result.Output);
        Assert.Contains("Pedagogia jocului Monday 14:00-16:00, Q271 → Q272", result.Output);
        await using (var db = factory.CreateDbContext())
        {
            var kept = await db.OfferedSlots.SingleAsync(o => o.SubjectId == facultative);
            Assert.Equal(offer, kept.Id);
            Assert.Equal((await db.Rooms.SingleAsync(r => r.Code == "Q272")).Id, kept.RoomId);
            Assert.Equal(offer, (await db.StudentSubjects.SingleAsync(s => s.UserId == student.UserId)).OfferedSlotId);
            Assert.False(await db.Rooms.AnyAsync(r => r.Code == "Q271"));
        }
    }

    /// <summary>The faculty moves an offered class: the pick goes with the old time, and the student is asked for a new one (api#247), with
    /// a notice of its own, once each time. Who had no time picked isn't told that it changed.</summary>
    [PostgresFact]
    public async Task A_class_time_that_an_import_took_away_is_asked_for_again()
    {
        const string year = "2048-2049";
        const string subjectName = "Pedagogia jocului";
        TimetableWorkbook At(string times) => TimetableParserTests.Workbook(facultativeTimes: times);
        using (var first = At("Luni 14-16 Q271"))
        {
            await Import(OverridesFor(year, firstWeek: "2048-10-05"), [(first, "orar.xlsx")]);
        }

        var semester = (await Counts(year)).Semester;
        Guid group, subject;
        async Task<Guid> Offer()
        {
            await using var db = factory.CreateDbContext();
            return (await db.OfferedSlots.SingleAsync(o => o.SubjectId == subject)).Id;
        }

        await using (var db = factory.CreateDbContext())
        {
            group = (await db.StudyGroups.Where(g => g.SemesterId == semester).ToListAsync()).Single(g => g.Series == "X" && g.Label == "1.2").Id;
            subject = (await db.Subjects.SingleAsync(s => s.SemesterId == semester && s.Name == subjectName)).Id;
        }

        var (ana, noTime) = (await Student(group, subject, await Offer()), await Student(group, subject));
        const string week = "/me/timetable?from=2048-11-02&to=2048-11-08";
        async Task<(int Classes, string[] Again, bool Subject)> Seen((Guid UserId, string Oid) student)
        {
            using var app = this.At("2048-11-02T10:00");
            var client = app.CreateClient();
            var timetable = await Get<TimetableResponse>(client, week, student.Oid);
            return (timetable.Occurrences.Count(o => o.Subject == subjectName), [.. timetable.PickTimeAgain.Select(s => s.Name)],
                Assert.Single(await Get<List<StudentSubjectResponse>>(client, "/me/subjects", student.Oid)).PickTimeAgain);
        }

        async Task TellTimes(string moment)
        {
            using var app = this.At(moment);
            await app.Services.GetRequiredService<StudyGroupNotices>().TellTimesAsync(CancellationToken.None);
        }

        async Task Move(string times, bool force)
        {
            using var next = At(times);
            Assert.Equal(force ? ImportExit.Done : ImportExit.Refused, (await Import(OverridesFor(year, firstWeek: "2048-10-05"), [(next, "orar.xlsx")], force: force)).Exit);
        }

        Assert.Equal((1, 0, false), (await Seen(ana)) is var before ? (before.Classes, before.Again.Length, before.Subject) : default);

        // Refused: nothing is taken, nobody is asked.
        await Move("Marti 14-16 Q271", force: false);
        await TellTimes("2048-11-02T10:00");
        Assert.Empty(await Told(ana.UserId));
        Assert.Equal((1, 0), (await Seen(ana)) is var still ? (still.Classes, still.Again.Length) : default);

        await Move("Marti 14-16 Q271", force: true);
        var seen = await Seen(ana);
        Assert.Equal((0, subjectName, true), (seen.Classes, Assert.Single(seen.Again), seen.Subject));
        var other = await Seen(noTime);
        Assert.Equal((0, 0, false), (other.Classes, other.Again.Length, other.Subject));
        await TellTimes("2048-11-02T07:59"); // at night
        Assert.Empty(await Told(ana.UserId));
        await TellTimes("2048-11-02T08:00");
        await TellTimes("2048-11-02T12:00");
        var notice = Assert.Single(await Told(ana.UserId));
        Assert.Equal((subjectName, "Your class time changed. Pick a new one.", "subjects"), (notice.Title, notice.Body, notice.Target));
        Assert.Empty(await Told(noTime.UserId));

        // Picked anew: settled. Moved once more: asked once more. Chosen without a time: settled too.
        using (var app = this.At("2048-11-02T13:00"))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, (await Send(app.CreateClient(), HttpMethod.Put, $"/me/subjects/{subject}", ana.Oid, new { offeredSlotId = await Offer() })).StatusCode);
        }

        Assert.Equal((1, 0, false), (await Seen(ana)) is var picked ? (picked.Classes, picked.Again.Length, picked.Subject) : default);
        await Move("Miercuri 14-16 Q271", force: true);
        await TellTimes("2048-11-03T09:00");
        Assert.Equal(2, (await Told(ana.UserId)).Count);
        using (var app = this.At("2048-11-03T10:00"))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, (await Send(app.CreateClient(), HttpMethod.Put, $"/me/subjects/{subject}", ana.Oid, new { offeredSlotId = (Guid?)null })).StatusCode);
        }

        Assert.Equal((0, 0, false), (await Seen(ana)) is var without ? (without.Classes, without.Again.Length, without.Subject) : default);
        await TellTimes("2048-11-04T09:00");
        Assert.Equal(2, (await Told(ana.UserId)).Count);
    }

    /// <summary>A workbook that lost a whole day still has its groups, so nothing else notices: refused, with the groups that have
    /// students and what they lose; forced, it's written.</summary>
    [PostgresFact]
    public async Task A_workbook_that_lost_a_day_is_refused_for_the_groups_with_students()
    {
        using (var first = TimetableParserTests.Workbook())
        {
            Assert.Equal(ImportExit.Done, (await Import("2043-2044", first)).Exit);
        }

        var semesterId = (await Counts("2043-2044")).Semester;
        using var second = TimetableParserTests.Workbook(withThursday: false);
        var nobody = await Import("2043-2044", second, dryRun: true);
        Assert.Contains("0 groups with students that lose much of their week", nobody.Output);

        await using (var db = factory.CreateDbContext())
        {
            await Student((await db.StudyGroups.Where(g => g.SemesterId == semesterId).ToListAsync()).Single(g => g.Series == "X" && g.Label == "1.2").Id);
        }

        var slots = (await Counts("2043-2044")).Slots;
        var refused = await Import("2043-2044", second);
        Assert.Equal(ImportExit.Refused, refused.Exit);
        Assert.Contains("1 groups with students that lose much of their week", refused.Output);
        Assert.Contains("ALFA y1 X 1.2 (1 student): ", refused.Output);
        Assert.Contains("; none left on Thursday", refused.Output);
        Assert.DoesNotContain("ALFA y1 X 1.1 (", refused.Output);
        Assert.Equal(slots, (await Counts("2043-2044")).Slots);

        Assert.Equal(ImportExit.Done, (await Import("2043-2044", second, force: true)).Exit);
        Assert.True((await Counts("2043-2044")).Slots < slots);
    }

    [Theory]
    [InlineData("Mon14 Tue14 Wed14", "Mon14 Tue14 Wed14", null)]
    [InlineData("Mon14 Mon14 Mon14 Tue14 Tue14", "Mon14 Mon14 Tue14 Tue14", null)] // a fifth gone, no more
    [InlineData("Mon14 Mon14 Mon14 Tue14 Tue14", "Mon14 Mon14 Tue14 Tue10", "70 classes in the semester before, 52 after")]
    [InlineData("Mon14 Tue14 Wed14", "Mon14 Mon14 Tue14", null)] // moved to another day
    [InlineData("Mon14 Mon14 Mon14 Mon14 Mon14 Tue7", "Mon14 Mon14 Mon14 Mon14 Mon14", "77 classes in the semester before, 70 after; none left on Tuesday")]
    [InlineData("Mon14", "", "14 classes in the semester before, 0 after; none left on Monday")]
    [InlineData("", "Mon14", null)]
    public void Losing_much_of_the_week_is_a_fifth_of_it_or_a_whole_day(string before, string after, string? lost)
    {
        static IEnumerable<(DayOfWeek, int)> Classes(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(c => (Enum.GetValues<DayOfWeek>().Single(d => $"{d}".StartsWith(c[..3], StringComparison.Ordinal)), int.Parse(c[3..], null)));
        Assert.Equal(lost, TimetableImporter.LostClasses(Classes(before), Classes(after)));
    }

    [PostgresFact]
    public async Task Two_workbooks_in_one_run_share_their_groups_and_subjects()
    {
        TimetableWorkbook Omega(string sheet)
        {
            var workbook = new TimetableWorkbook();
            workbook.Sheet(sheet).Activity(0, 8, "C", "Seminar comun (s) N. Fictivu\nsala Q101", lastColumn: "D");
            return workbook;
        }

        using var a = Omega("Omega 4");
        using var b = Omega("Omega 4 bis");

        var (exit, output) = await Import(OverridesFor("2038-2039"), [(a, "omega.xlsx"), (b, "omega-bis.xlsx")]);

        Assert.True(exit == ImportExit.Done, output);
        var counts = await Counts("2038-2039");
        Assert.Equal((1, 1, 2), (counts.Groups, counts.Subjects, counts.Slots));
    }

    [PostgresFact]
    public async Task A_group_of_an_older_semester_is_flagged_after_a_new_semester_is_imported()
    {
        using (var older = TimetableParserTests.Workbook())
        {
            await Import(OverridesFor("2040-2041", firstWeek: "2040-10-01"), [(older, "orar.xlsx")]);
        }

        using (var newer = TimetableParserTests.Workbook())
        {
            await Import(OverridesFor("2041-2042", firstWeek: "2041-09-30"), [(newer, "orar.xlsx")]);
        }

        Guid oldGroup;
        await using (var db = factory.CreateDbContext())
        {
            var semester = await db.Semesters.SingleAsync(s => s.AcademicYear == "2040-2041");
            oldGroup = (await db.StudyGroups.FirstAsync(g => g.SemesterId == semester.Id)).Id;
        }

        var student = await Student(oldGroup);
        var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(new DateTimeOffset(2041, 10, 8, 9, 0, 0, TimeSpan.Zero)));
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.TimeProvider = TimeProvider.System);
        }));

        var settings = await Get<StudentSettingsResponse>(app.CreateClient(), "/me/settings", student.Oid);

        Assert.Equal((oldGroup, true, false), (settings.StudyGroup?.Id, settings.FromAnotherSemester, settings.NoLongerOffered));
    }

    private const string TwoSemesters = "2060-2061";

    /// <summary>The app at a moment of the academic year (Romanian winter time).</summary>
    private WebApplicationFactory<Program> At(string moment, StubPushHandler? expo = null) => factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(DateTimeOffset.Parse(moment + "+02:00", null).ToUniversalTime()));
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.TimeProvider = TimeProvider.System);
        if (expo is not null)
        {
            services.AddHttpClient<IPushSender, ExpoPushSender>().ConfigurePrimaryHttpMessageHandler(() => expo);
        }
    }));

    /// <summary>Semester 1 (4 October to 9 January) and then semester 2 (from 28 February) of one academic year; semester 2 has no
    /// series Y. Ana is in a group both have (series X, 1.1), Bogdan in one only semester 1 has (series Y, 1.1).</summary>
    private async Task<(Semester First, Semester Second, (Guid UserId, string Oid) Ana, (Guid UserId, string Oid) Bogdan, string Output)> ImportBoth()
    {
        await using var db = factory.CreateDbContext();
        async Task<Semester?> SemesterOf(int number) => await db.Semesters.AsNoTracking().SingleOrDefaultAsync(s => s.AcademicYear == TwoSemesters && s.Number == number);
        if (await SemesterOf(1) is null)
        {
            using var first = TimetableParserTests.Workbook();
            Assert.Equal(ImportExit.Done, (await Import(OverridesFor(TwoSemesters, firstWeek: "2060-10-04"), [(first, "orar.xlsx")])).Exit);
        }

        var s1 = (await SemesterOf(1))!;
        async Task<Guid> Group(string series) =>
            (await db.StudyGroups.SingleAsync(g => g.SemesterId == s1.Id && g.Series == series && g.Year == 1 && g.Group == 1 && g.Subgroup == 1)).Id;
        var (ana, bogdan) = (await Student(await Group("X")), await Student(await Group("Y")));

        using var second = TimetableParserTests.Workbook(withSeries2: false);
        var overrides = OverridesFor(TwoSemesters, firstWeek: "2061-02-28").Replace("number: 1 }", "number: 2 }");
        if (await SemesterOf(2) is null)
        {
            // What Sebastian reads before the real run: the same list, and nothing written.
            var dry = await Import(overrides, [(second, "orar.xlsx")], dryRun: true);
            Assert.Equal(ImportExit.Done, dry.Exit);
            Assert.Contains("will be asked to pick again: ALFA y1 Y 1.1 (1)", dry.Output);
            Assert.Null(await SemesterOf(2));
        }

        var (exit, output) = await Import(overrides, [(second, "orar.xlsx")], force: true);
        Assert.True(exit == ImportExit.Done, output);
        return (s1, (await SemesterOf(2))!, ana, bogdan, output);
    }

    private static string Week(string monday) => $"/me/timetable?from={monday}&to={DateOnly.Parse(monday, null).AddDays(6):yyyy-MM-dd}";

    /// <summary>Semester 2 imported in the exam session (or in the middle of semester 1): each date has its own semester's classes, a
    /// student whose group is there keeps it, and one whose group isn't is asked, never given another (api#187).</summary>
    [PostgresFact]
    public async Task Importing_the_next_semester_moves_nobody_and_shows_each_date_its_own_semester()
    {
        var (first, second, ana, bogdan, output) = await ImportBoth();
        Assert.Contains("have their group in semester 2, ", output);
        Assert.Contains("will be asked to pick again: ALFA y1 Y 1.1 (", output);

        foreach (var (moment, current) in new[] { ("2060-11-03T09:00", first), ("2061-01-25T09:00", second) }) // in semester 1, in the exam session
        {
            using var app = At(moment);
            var client = app.CreateClient();
            var (anas, bogdans) = (await Get<TimetableResponse>(client, Week("2060-11-01"), ana.Oid), await Get<TimetableResponse>(client, Week("2060-11-01"), bogdan.Oid));
            Assert.NotEmpty(anas.Occurrences);
            Assert.NotEmpty(bogdans.Occurrences);
            Assert.Equal((false, false), (anas.PickGroupAgain, bogdans.PickGroupAgain));

            (anas, bogdans) = (await Get<TimetableResponse>(client, Week("2061-02-28"), ana.Oid), await Get<TimetableResponse>(client, Week("2061-02-28"), bogdan.Oid));
            Assert.NotEmpty(anas.Occurrences);
            Assert.Empty(bogdans.Occurrences);
            Assert.Equal((false, true), (anas.PickGroupAgain, bogdans.PickGroupAgain));

            var (hers, his) = (await Get<StudentSettingsResponse>(client, "/me/settings", ana.Oid), await Get<StudentSettingsResponse>(client, "/me/settings", bogdan.Oid));
            Assert.Equal(("X", "1.1", false, false), (hers.StudyGroup!.Series, hers.StudyGroup.Label, hers.FromAnotherSemester, hers.NoLongerOffered));
            Assert.Equal(("Y", "1.1", current == second, false), (his.StudyGroup!.Series, his.StudyGroup.Label, his.FromAnotherSemester, his.NoLongerOffered));
            await using var db = factory.CreateDbContext();
            Assert.Equal(current.Id, (await db.StudyGroups.SingleAsync(g => g.Id == hers.StudyGroup.Id)).SemesterId); // whose choices the app shows
        }
    }

    /// <summary>A calendar left over from another semester would give every student two semesters' classes on the same days: refused, also with
    /// --force, and nothing is written.</summary>
    [PostgresFact]
    public async Task A_calendar_that_overlaps_another_semester_is_refused()
    {
        using var workbook = TimetableParserTests.Workbook();
        Assert.Equal(ImportExit.Done, (await Import(OverridesFor("2080-2081", firstWeek: "2080-12-30"), [(workbook, "orar.xlsx")])).Exit);

        var late = OverridesFor("2080-2081", firstWeek: "2081-04-07").Replace("number: 1 }", "number: 2 }"); // semester 1 ends on 6 April
        var early = OverridesFor("2080-2081", firstWeek: "2081-03-31").Replace("number: 1 }", "number: 2 }");
        var (exit, output) = await Import(early, [(workbook, "orar.xlsx")], force: true);
        Assert.Equal(ImportExit.Failed, exit);
        Assert.Contains("ERROR semester 2 of 2080-2081 (2081-03-31 to 2081-07-06) overlaps semester 1 of 2080-2081 (2080-12-30 to 2081-04-06)", output);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.Semesters.AnyAsync(s => s.AcademicYear == "2080-2081" && s.Number == 2));

        Assert.Equal(ImportExit.Done, (await Import(late, [(workbook, "orar.xlsx")])).Exit);
        Assert.Equal(ImportExit.Done, (await Import(late, [(workbook, "orar.xlsx")], force: true)).Exit); // its own calendar is no other's
    }

    /// <summary>In a new academic year everyone picks again, and gets the likely group offered: theirs, a year of study up; never one
    /// chosen for them.</summary>
    [PostgresFact]
    public async Task A_new_academic_year_suggests_the_same_group_a_year_up()
    {
        using (var workbook = TimetableParserTests.Workbook())
        {
            Assert.Equal(ImportExit.Done, (await Import(OverridesFor("2070-2071", firstWeek: "2070-10-06"), [(workbook, "orar.xlsx")])).Exit);
        }

        using (var workbook = TimetableParserTests.Workbook())
        {
            // The second year, in another series this time.
            var yaml = OverridesFor("2071-2072", firstWeek: "2071-10-05").Replace("programme: ROB", "programme: ALFA, series: Z");
            Assert.Equal(ImportExit.Done, (await Import(yaml, [(workbook, "orar.xlsx")])).Exit);
        }

        await using var db = factory.CreateDbContext();
        var first = await db.Semesters.SingleAsync(s => s.AcademicYear == "2070-2071");
        var groups = await db.StudyGroups.Where(g => g.SemesterId == first.Id && g.Year == 1 && g.Series == "X").ToListAsync();
        var (ana, bogdan) = (await Student(groups.Single(g => g.Label == "1.2").Id), await Student(groups.Single(g => g.Label == "3.1").Id));
        using var app = At("2071-10-01T09:00");
        var client = app.CreateClient();

        var hers = await Get<StudentSettingsResponse>(client, "/me/settings", ana.Oid);
        Assert.Equal((1, "1.2", true), (hers.StudyGroup!.Year, hers.StudyGroup.Label, hers.FromAnotherSemester)); // still her own
        Assert.Equal(("ALFA", 2, "Z", "1.2"), (hers.SuggestedGroup!.ProgrammeCode, hers.SuggestedGroup.Year, hers.SuggestedGroup.Series, hers.SuggestedGroup.Label));
        Assert.Null((await Get<StudentSettingsResponse>(client, "/me/settings", bogdan.Oid)).SuggestedGroup); // no 3.1 in the second year
        Assert.Empty((await Get<TimetableResponse>(client, Week("2071-10-05"), ana.Oid)).Occurrences);

        using var before = At("2070-11-03T09:00");
        Assert.Null((await Get<StudentSettingsResponse>(before.CreateClient(), "/me/settings", ana.Oid)).SuggestedGroup);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string oid, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestAuth.Token(oid: oid));
        return await client.SendAsync(request);
    }

    private static IEnumerable<string> Classes(TimetableResponse week) => week.Occurrences.Select(o => JsonSerializer.Serialize(o, Json));

    private async Task<StudyGroup> GroupOf(Guid semesterId, string programme, int year, string series, string label)
    {
        await using var db = factory.CreateDbContext();
        var programmeId = (await db.Programmes.SingleAsync(p => p.Code == programme)).Id;
        return (await db.StudyGroups.Where(g => g.SemesterId == semesterId && g.ProgrammeId == programmeId && g.Year == year && g.Series == series).ToListAsync())
            .OrderBy(g => g.Label, StringComparer.Ordinal).First(g => label.Length == 0 || g.Label == label);
    }

    private async Task<List<Notification>> Told(Guid userId)
    {
        await using var db = factory.CreateDbContext();
        return await db.Notifications.AsNoTracking().Where(n => n.UserId == userId).ToListAsync();
    }

    private async Task Tell(string moment)
    {
        using var app = At(moment);
        await app.Services.GetRequiredService<StudyGroupNotices>().TellAsync(CancellationToken.None);
    }

    /// <summary>The student who has to pick again is asked once, by day, from two weeks before the semester to four weeks into it.</summary>
    [PostgresFact]
    public async Task A_student_whose_group_isnt_in_the_new_semester_is_asked_once()
    {
        var (_, second, ana, bogdan, _) = await ImportBoth();
        await Tell("2060-11-03T09:00"); // semester 1
        await Tell("2061-02-13T21:59"); // more than two weeks before
        await Tell("2061-02-14T07:59"); // at night
        Assert.Empty(await Told(bogdan.UserId));
        await Tell("2061-02-14T08:00");
        await Tell("2061-03-01T12:00");

        var notice = Assert.Single(await Told(bogdan.UserId));
        Assert.Equal(("Pick your group for semester 2", "group"), (notice.Title, notice.Target));
        Assert.StartsWith($"group:{second.Id:N}:", notice.SourceKey, StringComparison.Ordinal);
        Assert.StartsWith("Your group (Programul Alfa, year 1, series Y, 1.1) isn't in the new timetable.", notice.Body, StringComparison.Ordinal);
        Assert.Empty(await Told(ana.UserId)); // hers is there, and her year's only choice is a facultative subject

        // Who comes to the app later than the semester's first weeks sees it there.
        var late = await Student((await GroupOf((await FirstOf(TwoSemesters)).Id, "ALFA", 1, "Y", "1.1")).Id);
        await Tell("2061-03-29T09:00");
        Assert.Empty(await Told(late.UserId));
        await Tell("2061-03-28T09:00");
        Assert.Single(await Told(late.UserId));
    }

    private async Task<Semester> FirstOf(string academicYear)
    {
        await using var db = factory.CreateDbContext();
        return await db.Semesters.AsNoTracking().SingleAsync(s => s.AcademicYear == academicYear && s.Number == 1);
    }

    /// <summary>Whoever keeps their group still has the semester's optional subjects and lab times to choose, which are missing from their weeks
    /// until then: they are told once, and an answer, also "none", ends it (api#187).</summary>
    [PostgresFact]
    public async Task Each_semesters_optional_subjects_and_lab_times_are_asked_for_until_answered()
    {
        var (first, second, _, _, _) = await ImportBoth();
        await using var db = factory.CreateDbContext();
        var robotics = await GroupOf(first.Id, "ROB", 3, "", "");
        async Task<Subject> Optional(Semester semester) =>
            await db.Subjects.SingleAsync(s => s.SemesterId == semester.Id && s.Name == "Vizualizare stiintifica" && s.Year == 3 && s.ProgrammeId == robotics.ProgrammeId);
        var (chosen, next) = (await Optional(first), await Optional(second));
        var (cora, dan) = (await Student(robotics.Id, chosen.Id), await Student(robotics.Id, chosen.Id));
        var eva = await Student((await GroupOf(first.Id, "MDATA", 1, "", "")).Id); // a master's student: lab times to pick

        using (var app = At("2060-11-03T09:00"))
        {
            // In semester 1 she has chosen; semester 2 is imported, and can be settled already.
            var client = app.CreateClient();
            var settings = await Get<StudentSettingsResponse>(client, "/me/settings", cora.Oid);
            Assert.Equal((false, first.Id), (settings.ChooseSubjects, settings.SemesterId));
            Assert.Equal((second.Id, 2, new DateOnly(2061, 2, 28), false, true), (settings.NextSemester!.SemesterId, settings.NextSemester.Number, settings.NextSemester.StartsOn,
                settings.NextSemester.PickGroupAgain, settings.NextSemester.ChooseSubjects));
            var (now, then) = (await Get<TimetableResponse>(client, Week("2060-11-01"), cora.Oid), await Get<TimetableResponse>(client, Week("2061-02-28"), cora.Oid));
            Assert.Equal((false, first.Id, true, second.Id), (now.ChooseSubjects, now.SemesterId, then.ChooseSubjects, then.SemesterId));
            Assert.DoesNotContain(then.Occurrences, o => o.SubjectId == next.Id);

            // Dan chooses ahead: semester 1 stays as it was.
            Assert.Equal(System.Net.HttpStatusCode.OK, (await Send(client, HttpMethod.Put, $"/me/subjects/{next.Id}", dan.Oid, new { offeredSlotId = (Guid?)null })).StatusCode);
            Assert.False((await Get<StudentSettingsResponse>(client, "/me/settings", dan.Oid)).NextSemester!.ChooseSubjects);
            Assert.Equal(Classes(now), Classes(await Get<TimetableResponse>(client, Week("2060-11-01"), dan.Oid)));
        }

        await Tell("2061-02-14T08:00");
        await Tell("2061-03-01T12:00");
        var notice = Assert.Single(await Told(cora.UserId));
        Assert.Equal(("Choose your subjects for semester 2", "subjects", $"subjects:{second.Id:N}"), (notice.Title, notice.Target, notice.SourceKey));
        Assert.Single(await Told(eva.UserId));
        Assert.Empty(await Told(dan.UserId));

        using var later = At("2061-03-01T12:00");
        var inSemester2 = later.CreateClient();
        Assert.True((await Get<StudentSettingsResponse>(inSemester2, "/me/settings", cora.Oid)).ChooseSubjects);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Send(inSemester2, HttpMethod.Put, $"/me/semesters/{Guid.NewGuid()}/subjects-answered", cora.Oid)).StatusCode);
        for (var time = 0; time < 2; time++)
        {
            // She takes none this semester.
            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await Send(inSemester2, HttpMethod.Put, $"/me/semesters/{second.Id}/subjects-answered", cora.Oid)).StatusCode);
        }

        Assert.False((await Get<StudentSettingsResponse>(inSemester2, "/me/settings", cora.Oid)).ChooseSubjects);
        Assert.False((await Get<TimetableResponse>(inSemester2, Week("2061-02-28"), cora.Oid)).ChooseSubjects);

        // Choosing one and dropping it again is an answer too.
        await Send(inSemester2, HttpMethod.Delete, $"/me/subjects/{next.Id}", dan.Oid);
        Assert.False((await Get<StudentSettingsResponse>(inSemester2, "/me/settings", dan.Oid)).ChooseSubjects);
    }

    /// <summary>Facultative subjects are nothing to ask everyone for, but whoever took one is asked about the next semester's.</summary>
    [PostgresFact]
    public async Task A_facultative_subject_is_asked_for_again_only_of_those_who_took_one()
    {
        var (first, second, ana, _, _) = await ImportBoth(); // her year has only a facultative subject to choose
        await using var db = factory.CreateDbContext();
        var group = await GroupOf(first.Id, "ALFA", 1, "X", "1.2");
        var pedagogy = await db.Subjects.SingleAsync(s => s.SemesterId == first.Id && s.ProgrammeId == group.ProgrammeId && s.Year == 1 && s.Name == "Pedagogia jocului");
        var ines = await Student(group.Id, pedagogy.Id);

        using var app = At("2060-11-03T09:00");
        var client = app.CreateClient();
        var (hers, others) = (await Get<StudentSettingsResponse>(client, "/me/settings", ines.Oid), await Get<StudentSettingsResponse>(client, "/me/settings", ana.Oid));
        Assert.Equal((second.Id, true), (hers.NextSemester!.SemesterId, hers.NextSemester.ChooseSubjects));
        Assert.Equal((false, false), (others.ChooseSubjects, others.NextSemester!.ChooseSubjects));
    }

    /// <summary>A student who has just picked their group is on their way through the subjects step: not told in between.</summary>
    [PostgresFact]
    public async Task Someone_who_has_just_picked_a_group_isnt_asked_for_subjects_yet()
    {
        var (_, second, _, _, _) = await ImportBoth();
        var fay = await Student(null);
        using (var app = At("2061-02-20T10:00"))
        {
            var response = await Send(app.CreateClient(), HttpMethod.Put, "/me/settings", fay.Oid, new { studyGroupId = (await GroupOf(second.Id, "ROB", 3, "", "")).Id });
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        }

        await Tell("2061-02-21T09:59");
        Assert.Empty(await Told(fay.UserId));
        await Tell("2061-02-21T10:00");
        Assert.Single(await Told(fay.UserId));
    }

    /// <summary>A group for semester 2 picked in semester 1 is for semester 2 alone.</summary>
    [PostgresFact]
    public async Task A_group_can_be_picked_ahead_without_touching_this_semester()
    {
        var (first, second, _, _, _) = await ImportBoth();
        var gil = await Student((await GroupOf(first.Id, "ALFA", 1, "Y", "1.1")).Id);
        using (var app = At("2060-11-03T09:00"))
        {
            var client = app.CreateClient();
            var before = await Get<TimetableResponse>(client, Week("2060-11-01"), gil.Oid);
            var next = (await Get<StudentSettingsResponse>(client, "/me/settings", gil.Oid)).NextSemester!;
            Assert.Equal((true, null, null), (next.PickGroupAgain, next.StudyGroup, next.SuggestedGroup)); // X 1.1 was there beside his: other people
            Assert.True((await Get<TimetableResponse>(client, Week("2061-02-28"), gil.Oid)).PickGroupAgain);

            var offered = await Get<List<ProgrammeResponse>>(client, $"/timetable/programmes?semesterId={second.Id}", gil.Oid);
            var pick = offered.Single(p => p.Code == "ALFA").Years.Single(y => y.Year == 1).Groups.Single(g => g.Label == "1.2");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Send(client, HttpMethod.Get, $"/timetable/programmes?semesterId={Guid.NewGuid()}", gil.Oid)).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await Send(client, HttpMethod.Put, "/me/settings", gil.Oid, new { studyGroupId = pick.Id })).StatusCode);

            var settings = await Get<StudentSettingsResponse>(client, "/me/settings", gil.Oid);
            Assert.Equal(("Y", "1.1", false, false), (settings.StudyGroup!.Series, settings.StudyGroup.Label, settings.FromAnotherSemester, settings.NoLongerOffered));
            Assert.Equal((pick, false), (settings.NextSemester!.StudyGroup, settings.NextSemester.PickGroupAgain));
            Assert.Equal(Classes(before), Classes(await Get<TimetableResponse>(client, Week("2060-11-01"), gil.Oid)));
            var then = await Get<TimetableResponse>(client, Week("2061-02-28"), gil.Oid);
            Assert.Equal((pick, false), (then.StudyGroup, then.PickGroupAgain));
            Assert.NotEmpty(then.Occurrences);

            // Another group for this semester: the one picked for the next stays.
            await Send(client, HttpMethod.Put, "/me/settings", gil.Oid, new { studyGroupId = (await GroupOf(first.Id, "ALFA", 1, "Y", "1.2")).Id });
            settings = await Get<StudentSettingsResponse>(client, "/me/settings", gil.Oid);
            Assert.Equal(("Y", "1.2", pick), (settings.StudyGroup!.Series, settings.StudyGroup.Label, settings.NextSemester!.StudyGroup));
        }

        await Tell("2061-02-14T08:00");
        Assert.Empty(await Told(gil.UserId));

        using var later = At("2061-03-01T12:00");
        var inSemester2 = later.CreateClient();
        Assert.Equal(("X", "1.2", false), ((await Get<StudentSettingsResponse>(inSemester2, "/me/settings", gil.Oid)) is var now
            ? (now.StudyGroup!.Series, now.StudyGroup.Label, now.FromAnotherSemester) : default));

        // Another one now counts, not the one picked ahead; and none clears both.
        var other = await GroupOf(second.Id, "ALFA", 1, "X", "2.1");
        await Send(inSemester2, HttpMethod.Put, "/me/settings", gil.Oid, new { studyGroupId = other.Id });
        Assert.Equal(other.Id, (await Get<StudentSettingsResponse>(inSemester2, "/me/settings", gil.Oid)).StudyGroup!.Id);
        await Send(inSemester2, HttpMethod.Put, "/me/settings", gil.Oid, new { studyGroupId = (Guid?)null });
        Assert.Null((await Get<StudentSettingsResponse>(inSemester2, "/me/settings", gil.Oid)).StudyGroup);
    }

    /// <summary>In one academic year a group is offered instead of the student's only when it is new: the same number in another series is other
    /// people. A programme whose workbook isn't imported yet asks nobody.</summary>
    [PostgresFact]
    public async Task A_renamed_series_is_suggested_and_a_programme_not_imported_yet_asks_nobody()
    {
        const string year = "2064-2065";
        using (var workbook = TimetableParserTests.Workbook())
        {
            Assert.Equal(ImportExit.Done, (await Import(OverridesFor(year, firstWeek: "2064-10-06"), [(workbook, "orar.xlsx")])).Exit);
        }

        var first = await FirstOf(year);
        var (hana, ion) = (await Student((await GroupOf(first.Id, "ALFA", 1, "Y", "1.1")).Id), await Student((await GroupOf(first.Id, "ROB", 3, "", "")).Id));
        using (var workbook = TimetableParserTests.Workbook())
        {
            var yaml = OverridesFor(year, firstWeek: "2065-02-23").Replace("number: 1 }", "number: 2 }").Replace("programme: ALFA, series: Y", "programme: ALFA, series: W")
                .Replace("programme: ROB", "programme: OMEGA, series: R");
            Assert.Equal(ImportExit.Done, (await Import(yaml, [(workbook, "orar.xlsx")])).Exit);
        }

        using var app = At("2065-02-12T09:00");
        var hers = await Get<StudentSettingsResponse>(app.CreateClient(), "/me/settings", hana.Oid);
        Assert.Equal((true, "W", "1.1"), (hers.FromAnotherSemester, hers.SuggestedGroup!.Series, hers.SuggestedGroup.Label));
        await Tell("2065-02-12T09:00");
        Assert.Single(await Told(hana.UserId));
        Assert.Empty(await Told(ion.UserId));
    }

    /// <summary>In a new academic year everyone picks again but those who have finished; a programme of one year (a common first year) goes on in
    /// others.</summary>
    [PostgresFact]
    public async Task Graduates_arent_asked()
    {
        using (var workbook = TimetableParserTests.Workbook())
        {
            Assert.Equal(ImportExit.Done, (await Import(OverridesFor("2066-2067", firstWeek: "2066-10-04"), [(workbook, "orar.xlsx")])).Exit);
        }

        var first = await FirstOf("2066-2067");
        var (last, second, common) = (await Student((await GroupOf(first.Id, "ROB", 3, "", "")).Id), await Student((await GroupOf(first.Id, "ROB", 2, "", "")).Id),
            await Student((await GroupOf(first.Id, "ALFA", 1, "X", "1.1")).Id));
        using (var workbook = TimetableParserTests.Workbook())
        {
            Assert.Equal(ImportExit.Done, (await Import(OverridesFor("2067-2068", firstWeek: "2067-10-03"), [(workbook, "orar.xlsx")])).Exit);
        }

        await Tell("2067-09-26T09:00");
        Assert.Equal((0, 1, 1), ((await Told(last.UserId)).Count, (await Told(second.UserId)).Count, (await Told(common.UserId)).Count));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static async Task<T> Get<T>(HttpClient client, string path, string oid)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestAuth.Token(oid: oid));
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"GET {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }
}
