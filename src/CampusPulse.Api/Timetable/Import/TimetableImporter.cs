using CampusPulse.Domain.Timetable;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Timetable.Import;

/// <summary>One workbook to import: its source id (what it contributes is kept under it), the file name it
/// has today (only reported), its contents' hash and what the parser read from it.</summary>
public sealed record ImportFile(string Source, string FileName, string Sha256, ParsedTimetable Parsed);

/// <summary>Exit codes of an import run.</summary>
public static class ImportExit
{
    public const int Done = 0;
    public const int Failed = 1;

    /// <summary>Students would lose something (or a listed sheet is missing): nothing was written; --force
    /// writes it anyway.</summary>
    public const int Refused = 2;
}

/// <summary>
/// Writes parsed workbooks to the database, all of a run in one transaction. A dry run does exactly the
/// same, then rolls back, so it checks everything a real run would. Per source (workbook):
/// <list type="bullet">
/// <item>slots and notes: deleted and written again (nothing a student owns points at them);</item>
/// <item>study groups and subjects: matched by what identifies them and kept; new ones added; those the
/// workbook no longer has are retired, never deleted, so a student's group and chosen subjects stay
/// (shown as no longer offered);</item>
/// <item>offered slots: kept while their day, times, room and weeks stay; changed or gone ones are deleted,
/// which clears the picks of them;</item>
/// <item>the semester's calendar, programmes and rooms: from the overrides, upserted.</item>
/// </list>
/// Before anything is kept, the run counts what students would lose: groups and chosen subjects no longer
/// offered, picks cleared, and groups with students that lose much of their week (a workbook saved without its merged cells or a
/// whole day still has its groups: <see cref="LostClasses"/>). Any of those, or a sheet the overrides list that the workbook lacks, refuses
/// the run unless forced. A source whose sheets an import under another source id already covered is
/// refused always (the workbooks would double). A source whose contents, overrides and parser version
/// match its last import is skipped unless forced.
/// </summary>
public sealed class TimetableImporter(CampusPulseDbContext db, TimeProvider time, TextWriter output)
{
    private sealed record Impact(int GroupsNoLongerOffered, int ChoicesNoLongerOffered, int PicksCleared, IReadOnlyList<string> GroupsLosingClasses)
    {
        public bool Any => GroupsNoLongerOffered > 0 || ChoicesNoLongerOffered > 0 || PicksCleared > 0 || GroupsLosingClasses.Count > 0;
    }

    public async Task<int> RunAsync(ImportOverrides overrides, string overridesSha256, IReadOnlyList<ImportFile> files,
        bool dryRun, bool force, CancellationToken cancellationToken)
    {
        if (files.Any(f => f.Parsed.Errors.Count > 0))
        {
            foreach (var error in files.SelectMany(f => f.Parsed.Errors))
            {
                output.WriteLine($"ERROR {error}");
            }

            output.WriteLine("Not imported: fix the errors above (they name a sheet whose grid can't be read).");
            return ImportExit.Failed;
        }

        if (await OverlapAsync(overrides, cancellationToken) is { } overlapping)
        {
            output.WriteLine($"ERROR {overlapping}");
            output.WriteLine("Not imported: correct the calendar in the overrides file (is it still the other semester's?). A date belongs to one semester.");
            return ImportExit.Failed;
        }

        var academicYear = overrides.Semester.AcademicYear;
        var semester = await db.Semesters.AsNoTracking()
            .SingleOrDefaultAsync(s => s.AcademicYear == academicYear && s.Number == overrides.Semester.Number, cancellationToken);
        var runs = semester is null
            ? []
            : await db.TimetableImportRuns.AsNoTracking().Where(r => r.SemesterId == semester.Id).ToListAsync(cancellationToken);
        var latest = runs.GroupBy(r => r.Source).Select(g => g.MaxBy(r => r.ImportedAt)!).ToList();

        var toImport = new List<ImportFile>();
        foreach (var file in files)
        {
            var overlap = latest.Where(r => r.Source != file.Source && r.Sheets.Intersect(file.Parsed.Sheets).Any()).ToList();
            if (overlap.Count > 0)
            {
                foreach (var run in overlap)
                {
                    output.WriteLine($"ERROR {file.FileName} (source {file.Source}): its sheets {string.Join(", ", run.Sheets.Intersect(file.Parsed.Sheets))} "
                        + $"were imported under source {run.Source} ({run.FileName}, {run.ImportedAt:yyyy-MM-dd}). Importing it as {file.Source} would "
                        + $"double every class: give it the id {run.Source} in the overrides' sources.");
                }

                return ImportExit.Failed;
            }

            var last = latest.SingleOrDefault(r => r.Source == file.Source);
            if (!force && last is not null && last.FileSha256 == file.Sha256 && last.OverridesSha256 == overridesSha256
                && last.ParserVersion == SheetParser.Version)
            {
                output.WriteLine($"{file.FileName} (source {file.Source}): already imported on {last.ImportedAt:yyyy-MM-dd HH:mm}Z with the "
                    + $"same file (sha256 {file.Sha256}), overrides and parser; skipped (--force imports it again)");
                continue;
            }

            toImport.Add(file);
        }

        if (toImport.Count == 0)
        {
            return ImportExit.Done;
        }

        foreach (var file in toImport)
        {
            var before = semester is null ? Snapshot.Empty : await SnapshotAsync(semester.Id, file.Source, cancellationToken);
            PrintDiff(before, file, output);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();
        var current = await EnsureSemesterAsync(overrides, now, cancellationToken);
        var programmes = await EnsureProgrammesAsync(overrides, toImport, now, cancellationToken);
        var rooms = await EnsureRoomsAsync(overrides, toImport, now, cancellationToken);
        // One list per run, so a second workbook sees the first one's new groups and subjects.
        var groups = await db.StudyGroups.Where(g => g.SemesterId == current.Id).ToListAsync(cancellationToken);
        var subjects = await db.Subjects.Where(s => s.SemesterId == current.Id).ToListAsync(cancellationToken);
        // The academic year's other semester: its students are this one's too, by their group's place (#187).
        var sisters = await db.StudyGroups.AsNoTracking()
            .Where(g => g.SemesterId != current.Id && db.Semesters.Any(s => s.Id == g.SemesterId && s.AcademicYear == academicYear))
            .ToListAsync(cancellationToken);

        var refused = false;
        foreach (var file in toImport)
        {
            var impact = await WriteFileAsync(current, programmes, rooms, groups, sisters, subjects, file, overridesSha256, now, cancellationToken);
            output.WriteLine($"-- {file.FileName} (source {file.Source}) for students: {impact.GroupsNoLongerOffered} whose study group is no "
                + $"longer offered, {impact.ChoicesNoLongerOffered} chosen subjects no longer offered (both kept, shown as such), "
                + $"{impact.PicksCleared} picked offered slots cleared (the offer changed or went), {impact.GroupsLosingClasses.Count} groups with "
                + "students that lose much of their week");
            foreach (var line in impact.GroupsLosingClasses)
            {
                output.WriteLine($"   ! {line}");
            }

            foreach (var missing in file.Parsed.MissingSheets)
            {
                output.WriteLine($"-- {file.FileName}: sheet \"{missing}\" (in sources.{file.Source}) isn't in the workbook: its groups and "
                    + "subjects would be no longer offered");
            }

            refused |= impact.Any || file.Parsed.MissingSheets.Count > 0;
        }

        await db.SaveChangesAsync(cancellationToken);
        await PrintStudentsAsync(current, groups, sisters, cancellationToken);

        // Rooms no class or offer uses any more (renamed, or read as their own rooms by a newer parser: #66) go, so
        // GET /rooms lists only rooms of some timetable. Nothing else refers to a room; one the overrides describe stays.
        var described = overrides.Rooms.Keys.Select(CellText.NormalizeRoom).ToList();
        var unused = await db.Rooms
            .Where(r => !described.Contains(r.Code) && !db.TimetableSlots.Any(s => s.RoomId == r.Id) && !db.OfferedSlots.Any(o => o.RoomId == r.Id))
            .OrderBy(r => r.Code)
            .Select(r => r.Code)
            .ToListAsync(cancellationToken);
        if (unused.Count > 0)
        {
            await db.Rooms.Where(r => unused.Contains(r.Code)).ExecuteDeleteAsync(cancellationToken);
            output.WriteLine($"-- rooms no class uses any more, removed: {string.Join(", ", unused)}");
        }
        if (refused && !force)
        {
            await transaction.RollbackAsync(cancellationToken);
            output.WriteLine($"{(dryRun ? "Dry run: this would be refused" : "Refused")}: students would lose what's counted above, or a "
                + "listed sheet is missing. Nothing was written. Check it, then run again with --force.");
            return ImportExit.Refused;
        }

        if (dryRun)
        {
            await transaction.RollbackAsync(cancellationToken);
            output.WriteLine("Dry run: everything was checked and rolled back; nothing was written.");
            return ImportExit.Done;
        }

        await transaction.CommitAsync(cancellationToken);
        output.WriteLine($"Imported {toImport.Count} workbook(s) into {current.AcademicYear} semester {current.Number}.");
        return ImportExit.Done;
    }

    /// <summary>How many students of the academic year's other semester have their group in this one (they see it on this semester's
    /// dates, whenever it is imported), and whose don't (they are asked to pick again).</summary>
    private async Task PrintStudentsAsync(Semester semester, List<StudyGroup> groups, List<StudyGroup> sisters, CancellationToken cancellationToken)
    {
        // Printed also when it is nobody: a line that isn't there tells nothing.
        var students = await StudentsByGroupAsync([.. sisters.Select(g => g.Id)], cancellationToken);
        var here = groups.Where(g => g.RetiredAt is null).Select(GroupPlace.Of).ToHashSet();
        var (with, without) = (sisters.Where(g => students.ContainsKey(g.Id) && here.Contains(GroupPlace.Of(g))).ToList(),
            sisters.Where(g => students.ContainsKey(g.Id) && !here.Contains(GroupPlace.Of(g))).ToList());
        var names = await db.Programmes.ToDictionaryAsync(p => p.Id, p => p.Code, cancellationToken);
        output.WriteLine($"-- students of {semester.AcademicYear}'s other semester: {with.Sum(g => students[g.Id])} have their group in semester "
            + $"{semester.Number}, {without.Sum(g => students[g.Id])} don't and will be asked to pick again"
            + (without.Count == 0 ? "" : ": " + string.Join(", ", without
                .Select(g => $"{names.GetValueOrDefault(g.ProgrammeId)} y{g.Year} {g.Series}{(g.Series.Length > 0 ? " " : "")}{g.Label} ({students[g.Id]})")
                .Order(StringComparer.Ordinal))));
    }

    /// <summary>The semester whose teaching weeks this calendar's overlap, in words; null when there is none. Every student of either would see
    /// the classes of both on the same days.</summary>
    private async Task<string?> OverlapAsync(ImportOverrides overrides, CancellationToken cancellationToken)
    {
        var (academicYear, number, weeks) = (overrides.Semester.AcademicYear, overrides.Semester.Number, overrides.Calendar.WeekStarts());
        var (first, last) = (weeks[0], weeks[^1].AddDays(6));
        var others = await db.Semesters.AsNoTracking().Where(s => !(s.AcademicYear == academicYear && s.Number == number) && s.Weeks.Any())
            .Select(s => new { s.AcademicYear, s.Number, First = s.Weeks.Min(w => w.StartsOn), Last = s.Weeks.Max(w => w.StartsOn) }).ToListAsync(cancellationToken);
        return others.FirstOrDefault(s => s.First <= last && first <= s.Last.AddDays(6)) is { } other
            ? $"semester {number} of {academicYear} ({first:yyyy-MM-dd} to {last:yyyy-MM-dd}) overlaps semester {other.Number} of {other.AcademicYear} "
                + $"({other.First:yyyy-MM-dd} to {other.Last.AddDays(6):yyyy-MM-dd})"
            : null;
    }

    private async Task<Semester> EnsureSemesterAsync(ImportOverrides overrides, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var academicYear = overrides.Semester.AcademicYear;
        var semester = await db.Semesters
            .SingleOrDefaultAsync(s => s.AcademicYear == academicYear && s.Number == overrides.Semester.Number, cancellationToken);
        if (semester is null)
        {
            semester = new Semester(academicYear, overrides.Semester.Number, now);
            db.Semesters.Add(semester);
        }
        else
        {
            // Replaced, not merged: the old rows go first (same keys); the semester was loaded without them.
            await db.Set<TeachingWeek>().Where(w => w.SemesterId == semester.Id).ExecuteDeleteAsync(cancellationToken);
            await db.Set<NonTeachingDay>().Where(d => d.SemesterId == semester.Id).ExecuteDeleteAsync(cancellationToken);
            await db.Set<SemesterBreak>().Where(b => b.SemesterId == semester.Id).ExecuteDeleteAsync(cancellationToken);
        }

        semester.SetCalendar(overrides.Calendar.WeekStarts(), overrides.Calendar.Days(), overrides.Calendar.BreakDates());
        return semester;
    }

    private async Task<Dictionary<string, Programme>> EnsureProgrammesAsync(ImportOverrides overrides, IReadOnlyList<ImportFile> files,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var codes = files.SelectMany(f => f.Parsed.Programmes).Concat(overrides.Programmes.Keys).Distinct().ToList();
        var programmes = await db.Programmes.Where(p => codes.Contains(p.Code)).ToDictionaryAsync(p => p.Code, cancellationToken);
        foreach (var code in codes)
        {
            if (!programmes.TryGetValue(code, out var programme))
            {
                programme = new Programme(code, overrides.Programmes.GetValueOrDefault(code) ?? code, now);
                db.Programmes.Add(programme);
                programmes[code] = programme;
            }
            else if (overrides.Programmes.TryGetValue(code, out var name))
            {
                programme.Rename(name);
            }
        }

        return programmes;
    }

    private async Task<Dictionary<string, Room>> EnsureRoomsAsync(ImportOverrides overrides, IReadOnlyList<ImportFile> files,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var described = overrides.Rooms.ToDictionary(r => CellText.NormalizeRoom(r.Key), r => r.Value);
        foreach (var (code, about) in described.Where(r => r.Value.Building is not null || r.Value.Floor is not null))
        {
            output.WriteLine($"-- warning: rooms.{code}: building and floor in the overrides aren't served; a room's location comes "
                + "from data/rooms/ in the API (README \"Room locations\")");
        }
        var codes = files.SelectMany(f => f.Parsed.Slots.Select(s => s.Room).Concat(f.Parsed.Offers.Select(o => o.Room)))
            .OfType<string>()
            .Concat(described.Keys)
            .Distinct()
            .ToList();
        var rooms = await db.Rooms.Where(r => codes.Contains(r.Code)).ToDictionaryAsync(r => r.Code, cancellationToken);
        foreach (var code in codes)
        {
            if (!rooms.TryGetValue(code, out var room))
            {
                room = new Room(code, now);
                db.Rooms.Add(room);
                rooms[code] = room;
            }

            if (described.TryGetValue(code, out var about))
            {
                room.Describe(about.Building, about.Floor, about.Capacity);
            }
        }

        return rooms;
    }

    private async Task<Impact> WriteFileAsync(Semester semester, Dictionary<string, Programme> programmes, Dictionary<string, Room> rooms,
        List<StudyGroup> groups, List<StudyGroup> sisters, List<Subject> subjects, ImportFile file, string overridesSha256, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var parsed = file.Parsed;

        // Study groups: by programme, year, series, group and subgroup. The source's others are retired.
        var groupIds = new Dictionary<GroupKey, Guid>();
        foreach (var key in parsed.Groups)
        {
            var programme = programmes[key.Programme];
            var group = groups.FirstOrDefault(g => g.ProgrammeId == programme.Id && g.Year == key.Year && g.Series == key.Series
                && g.Group == key.Group && g.Subgroup == key.Subgroup);
            if (group is null)
            {
                group = new StudyGroup(semester.Id, programme.Id, key.Year, key.Series, key.Group, key.Subgroup, file.Source, now);
                db.StudyGroups.Add(group);
                groups.Add(group);
            }
            else
            {
                group.Offer(file.Source);
            }

            groupIds[key] = group.Id;
        }

        var keptGroups = groupIds.Values.ToHashSet();
        var retiredGroups = groups.Where(g => g.Source == file.Source && g.RetiredAt is null && !keptGroups.Contains(g.Id)).ToList();
        foreach (var group in retiredGroups)
        {
            group.Retire(now);
        }

        var retiredPlaces = retiredGroups.Select(GroupPlace.Of).ToHashSet();
        var retiredGroupIds = retiredGroups.Concat(sisters.Where(g => retiredPlaces.Contains(GroupPlace.Of(g)))).Select(g => g.Id).ToList();
        var groupsNoLongerOffered = retiredGroupIds.Count == 0
            ? 0
            : await db.StudentSettings.Where(s => s.StudyGroupId != null && retiredGroupIds.Contains(s.StudyGroupId.Value)).Select(s => s.UserId)
                .Union(db.StudentSemesters.Where(s => s.StudyGroupId != null && retiredGroupIds.Contains(s.StudyGroupId.Value)).Select(s => s.UserId))
                .CountAsync(cancellationToken);

        // Subjects: by programme, year and name (ignoring case and diacritics). The source's others are retired.
        var subjectIds = new Dictionary<SubjectKey, Guid>();
        foreach (var (key, parsedSubject) in parsed.Subjects)
        {
            var programme = programmes[key.Programme];
            var subject = subjects.FirstOrDefault(s => s.ProgrammeId == programme.Id && s.Year == key.Year
                && CellText.NameKey(s.Name) == CellText.NameKey(key.Name));
            if (subject is null)
            {
                subject = new Subject(semester.Id, programme.Id, key.Year, key.Name, file.Source, now);
                db.Subjects.Add(subject);
                subjects.Add(subject);
            }

            subject.Update(parsedSubject.ShortName, parsedSubject.Choice, file.Source, parsedSubject.CampusVirtualCourseId);
            subjectIds[key] = subject.Id;
        }

        var keptSubjects = subjectIds.Values.ToHashSet();
        var retiredSubjects = subjects.Where(s => s.Source == file.Source && s.RetiredAt is null && !keptSubjects.Contains(s.Id)).ToList();
        foreach (var subject in retiredSubjects)
        {
            subject.Retire(now);
        }

        var retiredSubjectIds = retiredSubjects.Select(s => s.Id).ToList();
        var choicesNoLongerOffered = retiredSubjectIds.Count == 0
            ? 0
            : await db.StudentSubjects.CountAsync(c => retiredSubjectIds.Contains(c.SubjectId), cancellationToken);

        var classesBefore = (await db.TimetableSlots.AsNoTracking().Include(s => s.Groups).Where(s => s.SemesterId == semester.Id && s.Source == file.Source)
                .ToListAsync(cancellationToken))
            .SelectMany(s => s.Groups.Select(g => (g.StudyGroupId, s.Weekday, Weeks: s.Weeks.Weeks().Count))).ToLookup(c => c.StudyGroupId, c => (c.Weekday, c.Weeks));
        var classesAfter = parsed.Slots.SelectMany(s => s.Groups.Select(g => (Group: groupIds[g], s.Weekday, Weeks: s.Weeks.Weeks().Count)))
            .ToLookup(c => c.Group, c => (c.Weekday, c.Weeks));
        var losing = new List<string>();
        var suspects = groups.Where(g => keptGroups.Contains(g.Id)).Select(g => (Group: g, Lost: LostClasses(classesBefore[g.Id], classesAfter[g.Id])))
            .Where(g => g.Lost is not null).ToList();
        if (suspects.Count > 0)
        {
            var studentsIn = await StudentsByGroupAsync([.. suspects.Select(g => g.Group.Id), .. sisters.Select(g => g.Id)], cancellationToken);
            foreach (var (group, lost) in suspects)
            {
                var count = studentsIn.GetValueOrDefault(group.Id) + sisters.Where(g => GroupPlace.Of(g) == GroupPlace.Of(group)).Sum(g => studentsIn.GetValueOrDefault(g.Id));
                if (count > 0)
                {
                    losing.Add($"{parsed.Groups.First(k => groupIds[k] == group.Id)} ({count} {(count == 1 ? "student" : "students")}): {lost}");
                }
            }
        }

        // Slots: replaced. Their group links go with them (ON DELETE CASCADE).
        await db.TimetableSlots.Where(s => s.SemesterId == semester.Id && s.Source == file.Source).ExecuteDeleteAsync(cancellationToken);
        foreach (var parsedSlot in parsed.Slots)
        {
            var slot = new TimetableSlot(semester.Id, subjectIds[parsedSlot.Subject], parsedSlot.Kinds, parsedSlot.Weekday,
                parsedSlot.StartsAt, parsedSlot.EndsAt, parsedSlot.Weeks, file.Source, parsedSlot.SourceCell, parsedSlot.RawText, now);
            slot.Describe(parsedSlot.Room is null ? null : rooms[parsedSlot.Room].Id, parsedSlot.Teacher, parsedSlot.Note);
            foreach (var group in parsedSlot.Groups)
            {
                slot.AddGroup(groupIds[group]);
            }

            db.TimetableSlots.Add(slot);
        }

        // Offered slots: kept while day, times, room and weeks are the same (students' picks with them); then, among
        // the rest, one of the same kind at the same day, times and weeks in another room, when it is the only one: the
        // room was renamed or is read better now (#66), and the students' picks stay (each move is printed). The rest
        // of the source's subjects' offers (retired subjects' included) go, clearing their picks.
        var sourceSubjectIds = subjects.Where(s => s.Source == file.Source).Select(s => s.Id).ToList();
        var offers = await db.OfferedSlots.Where(o => sourceSubjectIds.Contains(o.SubjectId)).ToListAsync(cancellationToken);
        var keptOffers = new HashSet<Guid>();
        var matched = new OfferedSlot?[parsed.Offers.Count];
        for (var i = 0; i < parsed.Offers.Count; i++)
        {
            var parsedOffer = parsed.Offers[i];
            var subjectId = subjectIds[parsedOffer.Subject];
            var roomId = parsedOffer.Room is null ? (Guid?)null : rooms[parsedOffer.Room].Id;
            matched[i] = offers.FirstOrDefault(o => o.SubjectId == subjectId && !keptOffers.Contains(o.Id)
                && o.SameAs(parsedOffer.Weekday, parsedOffer.StartsAt, parsedOffer.EndsAt, roomId, parsedOffer.Weeks));
            if (matched[i] is { } offer)
            {
                keptOffers.Add(offer.Id);
            }
        }

        for (var i = 0; i < parsed.Offers.Count; i++)
        {
            var parsedOffer = parsed.Offers[i];
            var subjectId = subjectIds[parsedOffer.Subject];
            var roomId = parsedOffer.Room is null ? (Guid?)null : rooms[parsedOffer.Room].Id;
            var offer = matched[i];
            if (offer is null)
            {
                var moved = offers.Where(o => o.SubjectId == subjectId && !keptOffers.Contains(o.Id)
                    && o.SameTimeAs(parsedOffer.Kinds, parsedOffer.Weekday, parsedOffer.StartsAt, parsedOffer.EndsAt, parsedOffer.Weeks)).ToList();
                var rivals = parsed.Offers.Where((p, j) => matched[j] is null && j != i && subjectIds[p.Subject] == subjectId
                    && p.Kinds == parsedOffer.Kinds && p.Weekday == parsedOffer.Weekday && p.StartsAt == parsedOffer.StartsAt
                    && p.EndsAt == parsedOffer.EndsAt && p.Weeks == parsedOffer.Weeks);
                if (moved.Count == 1 && !rivals.Any())
                {
                    offer = moved[0];
                    var from = offer.RoomId is { } oldRoom
                        ? await db.Rooms.Where(r => r.Id == oldRoom).Select(r => r.Code).SingleOrDefaultAsync(cancellationToken)
                        : null;
                    output.WriteLine($"-- {file.FileName}: offer kept in another room (picks kept): {parsedOffer.Subject} {parsedOffer.Weekday} "
                        + $"{parsedOffer.StartsAt:HH\\:mm}-{parsedOffer.EndsAt:HH\\:mm}, {from ?? "no room"} → {parsedOffer.Room ?? "no room"}");
                    offer.MoveTo(roomId);
                }
            }

            if (offer is null)
            {
                offer = new OfferedSlot(subjectId, parsedOffer.Kinds, parsedOffer.Weekday, parsedOffer.StartsAt, parsedOffer.EndsAt, roomId,
                    parsedOffer.Weeks, parsedOffer.SourceCell, parsedOffer.RawText, now);
                db.OfferedSlots.Add(offer);
                offers.Add(offer);
            }
            else
            {
                offer.Refresh(parsedOffer.Kinds, parsedOffer.SourceCell, parsedOffer.RawText);
            }

            keptOffers.Add(offer.Id);
        }

        var droppedOffers = offers.Where(o => !keptOffers.Contains(o.Id)).ToList();
        var droppedOfferIds = droppedOffers.Select(o => o.Id).ToList();
        var picksCleared = droppedOfferIds.Count == 0
            ? 0
            : await db.StudentSubjects.Where(c => c.OfferedSlotId != null && droppedOfferIds.Contains(c.OfferedSlotId.Value)).ExecuteUpdateAsync(c => c
                .SetProperty(x => x.OfferedSlotId, (Guid?)null).SetProperty(x => x.TimeTakenAt, now), cancellationToken); // and asked again (StudyGroupNotices)
        db.OfferedSlots.RemoveRange(droppedOffers);

        // Notes: replaced.
        await db.TimetableNotes.Where(n => n.SemesterId == semester.Id && n.Source == file.Source).ExecuteDeleteAsync(cancellationToken);
        foreach (var note in parsed.Notes)
        {
            db.TimetableNotes.Add(new TimetableNote(semester.Id, programmes[note.Programme].Id, note.Year, note.Text, file.Source,
                note.SourceCell, now));
        }

        var summary = $"{parsed.Groups.Count} groups, {parsed.Subjects.Count} subjects, {parsed.Slots.Count} slots, "
            + $"{parsed.Offers.Count} offered slots, {parsed.Notes.Count} notes, {parsed.Warnings.Count} warnings; "
            + $"{retiredGroups.Count} groups and {retiredSubjects.Count} subjects no longer offered"
            + (parsed.CampusVirtualListed
                ? $"; {parsed.Subjects.Values.Count(s => s.CampusVirtualCourseId is null)} subjects without a Campus Virtual course"
                : "");
        db.TimetableImportRuns.Add(new TimetableImportRun(semester.Id, file.Source, file.FileName, parsed.Sheets, file.Sha256, overridesSha256,
            SheetParser.Version, summary, parsed.Warnings, now));
        output.WriteLine($"{file.FileName} (source {file.Source}): {summary}.");
        return new Impact(groupsNoLongerOffered, choicesNoLongerOffered, picksCleared, losing);
    }

    /// <summary>What a group loses when it is much of its week: more than a fifth of its classes in the semester, or every class on a
    /// day of the week without as many elsewhere. Null when it isn't (classes moved to other days, a few gone).</summary>
    public static string? LostClasses(IEnumerable<(DayOfWeek Weekday, int Weeks)> before, IEnumerable<(DayOfWeek Weekday, int Weeks)> after)
    {
        static Dictionary<DayOfWeek, int> ByDay(IEnumerable<(DayOfWeek Weekday, int Weeks)> classes) =>
            classes.GroupBy(c => c.Weekday).ToDictionary(d => d.Key, d => d.Sum(c => c.Weeks));
        var (was, now) = (ByDay(before), ByDay(after));
        var (total, left) = (was.Values.Sum(), now.Values.Sum());
        var days = was.Keys.Where(d => !now.ContainsKey(d)).Order().ToList();
        return left * 5 < total * 4 || (days.Count > 0 && left < total)
            ? $"{total} classes in the semester before, {left} after" + (days.Count > 0 ? $"; none left on {string.Join(", ", days)}" : "")
            : null;
    }

    private async Task<Dictionary<Guid, int>> StudentsByGroupAsync(List<Guid> groupIds, CancellationToken cancellationToken) =>
        await db.StudentSettings.Where(s => s.StudyGroupId != null && groupIds.Contains(s.StudyGroupId.Value)).GroupBy(s => s.StudyGroupId!.Value)
            .Select(g => new { Group = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Group, g => g.Count, cancellationToken);

    /// <summary>
    /// What importing the workbook would change, line by line: slots, offered slots, groups, subjects and
    /// notes that would be added (+) or removed (-), compared by what a student sees (subject, kind, day,
    /// time, room, weeks, teacher, groups). Then every warning.
    /// </summary>
    public static void PrintDiff(Snapshot before, ImportFile file, TextWriter output)
    {
        var parsed = file.Parsed;
        var after = new Snapshot(
            parsed.Slots.Select(SlotLine).ToList(),
            parsed.Offers.Select(OfferLine).ToList(),
            parsed.Groups.Select(g => g.ToString()).ToList(),
            parsed.Subjects.Values.Select(s => SubjectLine(s.Key, s.Choice, s.CampusVirtualCourseId)).ToList(),
            parsed.Notes.Select(n => $"{n.Programme} y{n.Year}: {n.Text}").ToList());

        output.WriteLine($"== {file.FileName} (source {file.Source}, sha256 {file.Sha256})");
        PrintSection(output, "study groups", before.Groups, after.Groups);
        PrintSection(output, "subjects", before.Subjects, after.Subjects);
        PrintSection(output, "slots", before.Slots, after.Slots);
        PrintSection(output, "offered slots", before.Offers, after.Offers);
        PrintSection(output, "notes", before.Notes, after.Notes);
        if (parsed.CampusVirtualListed)
        {
            var without = parsed.Subjects.Values.Where(s => s.CampusVirtualCourseId is null).Select(s => s.Key.ToString()).Order(StringComparer.Ordinal).ToList();
            output.WriteLine($"-- Campus Virtual: {parsed.Subjects.Count - without.Count} of {parsed.Subjects.Count} subjects have a course, {without.Count} have none");
            foreach (var subject in without)
            {
                output.WriteLine($"   ? {subject}");
            }
        }

        output.WriteLine($"-- {parsed.Warnings.Count} warning(s)");
        foreach (var warning in parsed.Warnings)
        {
            output.WriteLine($"   ! {warning}");
        }

        foreach (var error in parsed.Errors)
        {
            output.WriteLine($"   ERROR {error}");
        }
    }

    private static void PrintSection(TextWriter output, string title, IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var removed = Subtract(before, after);
        var added = Subtract(after, before);
        output.WriteLine($"-- {title}: {after.Count} after, +{added.Count} -{removed.Count}, {after.Count - added.Count} unchanged");
        foreach (var line in removed.Order(StringComparer.Ordinal))
        {
            output.WriteLine($"   - {line}");
        }

        foreach (var line in added.Order(StringComparer.Ordinal))
        {
            output.WriteLine($"   + {line}");
        }
    }

    /// <summary>The lines of <paramref name="a"/> not in <paramref name="b"/>, counting duplicates.</summary>
    private static List<string> Subtract(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var remaining = b.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var result = new List<string>();
        foreach (var line in a)
        {
            if (remaining.TryGetValue(line, out var count) && count > 0)
            {
                remaining[line] = count - 1;
            }
            else
            {
                result.Add(line);
            }
        }

        return result;
    }

    /// <summary>What a source contributed, as the lines the diff compares.</summary>
    public sealed record Snapshot(List<string> Slots, List<string> Offers, List<string> Groups, List<string> Subjects, List<string> Notes)
    {
        public static Snapshot Empty => new([], [], [], [], []);
    }

    /// <summary>Read without tracking: the write that follows deletes rows in bulk, and a tracked copy of
    /// one would make EF try to delete it again (cascading from a deleted offer).</summary>
    private async Task<Snapshot> SnapshotAsync(Guid semesterId, string source, CancellationToken cancellationToken)
    {
        var programmes = await db.Programmes.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Code, cancellationToken);
        var rooms = await db.Rooms.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Code, cancellationToken);
        var groups = await db.StudyGroups.AsNoTracking().Where(g => g.SemesterId == semesterId).ToDictionaryAsync(g => g.Id, cancellationToken);
        var subjects = await db.Subjects.AsNoTracking().Where(s => s.SemesterId == semesterId).ToDictionaryAsync(s => s.Id, cancellationToken);
        GroupKey Key(StudyGroup g) => new(programmes[g.ProgrammeId], g.Year, g.Series, g.Group, g.Subgroup);
        SubjectKey SubjectOf(Guid id) => new(programmes[subjects[id].ProgrammeId], subjects[id].Year, subjects[id].Name);

        var slots = await db.TimetableSlots.AsNoTracking().Include(s => s.Groups)
            .Where(s => s.SemesterId == semesterId && s.Source == source).ToListAsync(cancellationToken);
        var sourceSubjects = subjects.Values.Where(s => s.Source == source).Select(s => s.Id).ToList();
        var offers = await db.OfferedSlots.AsNoTracking().Where(o => sourceSubjects.Contains(o.SubjectId)).ToListAsync(cancellationToken);
        var notes = await db.TimetableNotes.AsNoTracking().Where(n => n.SemesterId == semesterId && n.Source == source).ToListAsync(cancellationToken);

        return new Snapshot(
            slots.Select(s => SlotLine(new ParsedSlot(SubjectOf(s.SubjectId), s.Kinds, s.Weekday, s.StartsAt, s.EndsAt, s.Weeks,
                s.RoomId is { } room ? rooms[room] : null, s.Teacher, s.Note, [.. s.Groups.Select(g => Key(groups[g.StudyGroupId]))],
                s.SourceCell, s.RawText))).ToList(),
            offers.Select(o => OfferLine(new ParsedOffer(SubjectOf(o.SubjectId), o.Kinds, o.Weekday, o.StartsAt, o.EndsAt, o.Weeks,
                o.RoomId is { } room ? rooms[room] : null, o.SourceCell, o.RawText))).ToList(),
            groups.Values.Where(g => g.Source == source && g.RetiredAt is null).Select(g => Key(g).ToString()).ToList(),
            subjects.Values.Where(s => s.Source == source && s.RetiredAt is null)
                .Select(s => SubjectLine(SubjectOf(s.Id), s.Choice, s.CampusVirtualCourseId)).ToList(),
            notes.Select(n => $"{programmes[n.ProgrammeId]} y{n.Year}: {n.Text}").ToList());
    }

    private static string SubjectLine(SubjectKey subject, SubjectChoice choice, int? campusVirtualCourseId) =>
        $"{subject} [{choice}]{(campusVirtualCourseId is { } id ? $" cv:{id}" : "")}";

    private static string SlotLine(ParsedSlot slot) =>
        $"{string.Join(" ", slot.Groups.Select(g => g.ToString()).Order(StringComparer.Ordinal))} | {slot.Weekday} "
        + $"{slot.StartsAt:HH\\:mm}-{slot.EndsAt:HH\\:mm} | {slot.Subject.Name} {slot.Kinds} | room {slot.Room ?? "-"} | "
        + $"weeks {slot.Weeks} | {slot.Teacher ?? "-"}{(slot.Note is null ? "" : " | note: " + slot.Note)}";

    private static string OfferLine(ParsedOffer offer) =>
        $"{offer.Subject} {offer.Kinds} | {offer.Weekday} {offer.StartsAt:HH\\:mm}-{offer.EndsAt:HH\\:mm} | "
        + $"room {offer.Room ?? "-"} | weeks {offer.Weeks}";
}
