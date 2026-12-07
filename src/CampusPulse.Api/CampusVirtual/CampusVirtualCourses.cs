using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Timetable;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Campus Virtual says the student has no access to the course (any more: UPT unenrols past years). Whether
/// CampusPulse kept it (<see cref="HistoryAvailable"/>: <c>GET /me/campus-virtual/history/{courseId}</c>).</summary>
public sealed class CampusVirtualNoAccessException(bool historyAvailable) : Exception("No access to the course on Campus Virtual.")
{
    public bool HistoryAvailable { get; } = historyAvailable;
}

/// <summary>An activity or course module that doesn't exist for the student (or is hidden from them).</summary>
public sealed class CampusVirtualNotFoundException() : Exception("Not on Campus Virtual for this student.");

/// <summary>What CampusPulse keeps of a course's structure: the contents as last built, and when each item was first seen
/// and last changed.</summary>
public sealed record CampusVirtualStructureSnapshot(CampusVirtualContents Contents, IReadOnlyDictionary<long, CampusVirtualItemSeen> Seen);

/// <summary>When a grade was last seen to change.</summary>
public sealed record CampusVirtualGradeSeen(double? Grade, string Feedback, DateTimeOffset ChangedAt);

/// <summary>What CampusPulse keeps of a student's grades in a course.</summary>
public sealed record CampusVirtualGradesSnapshot(CampusVirtualGrades Grades, IReadOnlyDictionary<long, CampusVirtualGradeSeen> Seen);

/// <summary>
/// The courses part of Campus Virtual through the API (CampusPulse-ro/api#86): the courses list grouped by study year and
/// semester, a course's header and staff, its contents with the course and lab parts, its grades, an activity, search over
/// what CampusPulse kept, and history. Each read refreshes what CampusPulse keeps of the course
/// (<see cref="CampusVirtualCourse"/>), which becomes history when access ends; a course that stops answering keeps its
/// last good copy, never overwritten by the empty answer.
/// </summary>
public sealed partial class CampusVirtualCourses(CampusPulseDbContext db, MoodleClient moodle, CampusVirtualFiles files,
    IOptions<CampusVirtualOptions> options, TimeProvider time, TimetableCache timetable)
{
    public static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>How far ahead the list's deadlines look.</summary>
    public static readonly TimeSpan DueWindow = TimeSpan.FromDays(14);

    private static readonly HashSet<string> NoAccessCodes = new(StringComparer.Ordinal) { "requireloginerror", "nopermissions", "errorcoursecontextnotvalid" };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    /// <summary>Now, to the microsecond, as Postgres keeps it: a time kept in a snapshot and one kept in a column compare
    /// exactly ("new since the last visit").</summary>
    private DateTimeOffset Now() => Truncated(time.GetUtcNow());

    /// <summary>A time to the microsecond, as Postgres keeps it.</summary>
    public static DateTimeOffset Truncated(DateTimeOffset at) => new(at.UtcTicks - (at.UtcTicks % 10), TimeSpan.Zero);

    private string CourseUrl(long courseId) => $"{Site}/course/view.php?id={courseId}";

    // --- the courses list ---

    public async Task<CampusVirtualCourseList> ListAsync(OpenConnection open, StudentTimetableChoices? choices, CancellationToken cancellationToken)
    {
        var session = open.Session;
        var userId = session.UserId;
        var now = time.GetUtcNow();
        var today = RomanianTime.DateOf(now);
        var (startYear, semester) = CourseNames.Term(today);

        var enrolled = (await moodle.ReadAsync(session, MoodleFunctions.UsersCourses, new MoodleParams().Add("userid", open.Row.MoodleUserId),
            cancellationToken)) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToList() : [];
        var ids = enrolled.Select(c => MoodleJson.Number(c, "id")).OfType<long>().ToList();
        var details = new Dictionary<long, JsonElement>();
        var noAccess = new HashSet<long>();
        if (ids.Count > 0)
        {
            var byField = await moodle.ReadAsync(session, MoodleFunctions.CoursesByField,
                new MoodleParams().Add("field", "ids").Add("value", string.Join(',', ids)), cancellationToken);
            foreach (var course in MoodleJson.Array(byField, "courses"))
            {
                if (MoodleJson.Number(course, "id") is { } id)
                {
                    details[id] = course;
                }
            }

            foreach (var warning in MoodleJson.Array(byField, "warnings"))
            {
                if (MoodleJson.String(warning, "item") == "course" && MoodleJson.Number(warning, "itemid") is { } id)
                {
                    noAccess.Add(id); // "No access rights in course context": only the names come back
                }
            }
        }

        var institution = await moodle.ReadOwnUserAsync(session, open.Row.MoodleUserId, cancellationToken) is { } me
            ? MoodleJson.String(me, "institution")
            : null;
        var events = Activities.ParseDeadlines(await moodle.ReadAsync(session, MoodleFunctions.ActionEvents, new MoodleParams()
            .Add("timesortfrom", now.ToUnixTimeSeconds()).Add("timesortto", (now + TimeSpan.FromDays(60)).ToUnixTimeSeconds())
            .Add("limitnum", CampusVirtualEndpoints.MaxEvents), cancellationToken));

        var rows = await db.CampusVirtualCourses.Where(c => c.UserId == userId).ToDictionaryAsync(c => c.CourseId, cancellationToken);
        var added = false;
        foreach (var course in enrolled)
        {
            if (MoodleJson.Number(course, "id") is not { } id)
            {
                continue;
            }

            if (!rows.TryGetValue(id, out var row))
            {
                rows[id] = row = new CampusVirtualCourse(userId, id, now);
                db.CampusVirtualCourses.Add(row);
                added = true;
            }

            var detail = details.GetValueOrDefault(id);
            row.Listed(MoodleJson.String(course, "shortname") ?? "", MoodleText.Formatted(MoodleJson.String(course, "fullname") ?? ""),
                detail.ValueKind == JsonValueKind.Object ? MoodleJson.String(detail, "categoryname") : row.CategoryName,
                MoodleJson.Time(course, "startdate"), now);
            if (noAccess.Contains(id))
            {
                row.AccessLost(now);
            }
        }

        foreach (var row in rows.Values.Where(r => !ids.Contains(r.CourseId)))
        {
            row.AccessLost(now);
        }

        await db.SaveChangesAsync(cancellationToken);
        if (added)
        {
            // New courses for the poller (which covers only kept ones): their grades baseline and counts at its next tick.
            await db.CampusVirtualPollStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.GradesAt, (DateTimeOffset?)null).SetProperty(s => s.CountsAt, (DateTimeOffset?)null), cancellationToken);
        }

        var codes = rows.Values.ToDictionary(r => r.CourseId, r => CourseNames.Parse(r.ShortName, r.CategoryName));
        var studentYear = StudentYear(CourseNames.YearOfCohort(institution, startYear),
            ids.Where(id => !noAccess.Contains(id)).Select(id => codes[id]).Where(c => c.Academic).Select(c => c.Year));
        var order = await TimetableOrderAsync(choices, today, cancellationToken);

        CampusVirtualCourseSummary Summary(CampusVirtualCourse row, CampusVirtualCourseAccess access)
        {
            var detail = details.GetValueOrDefault(row.CourseId);
            var staff = detail.ValueKind == JsonValueKind.Object
                ? MoodleJson.Array(detail, "contacts").Select(c => MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? "")).Where(n => n.Length > 0).ToList()
                : [];
            var course = enrolled.FirstOrDefault(c => MoodleJson.Number(c, "id") == row.CourseId);
            double? progress = course.ValueKind == JsonValueKind.Object && course.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.Number
                ? Math.Round(p.GetDouble(), 1)
                : null;
            var due = events.Where(e => e.Course?.Id == row.CourseId && e.DueAt >= now).OrderBy(e => e.DueAt).ToList();
            return new CampusVirtualCourseSummary(row.CourseId, row.ShortName, row.FullName, codes[row.CourseId], row.CategoryName, row.StartDate, access,
                staff, progress, due.FirstOrDefault()?.DueAt, due.Count(e => e.DueAt <= now + DueWindow), NewCount(row), CourseUrl(row.CourseId),
                row.LastVisitAt, row.AssignmentsTotal is null && row.QuizzesTotal is null ? null
                    : new CampusVirtualCourseCounts(row.AssignmentsTotal, row.AssignmentsHandedIn, row.QuizzesTotal, row.QuizzesAttempted, row.CountedAt));
        }

        var current = new List<(CampusVirtualCourse Row, CampusVirtualCourseAccess Access)>();
        foreach (var id in ids)
        {
            var row = rows[id];
            var access = noAccess.Contains(id) ? row.Structure is null ? CampusVirtualCourseAccess.NoAccess : CampusVirtualCourseAccess.History
                : CampusVirtualCourseAccess.Active;
            if (access != CampusVirtualCourseAccess.NoAccess) // a course with neither access nor history isn't listed
            {
                current.Add((row, access));
            }
        }

        IEnumerable<CampusVirtualCourseSummary> Sorted(IEnumerable<(CampusVirtualCourse Row, CampusVirtualCourseAccess Access)> courses) =>
            courses.OrderBy(c => order.GetValueOrDefault(c.Row.CourseId, int.MaxValue)).ThenBy(c => c.Row.FullName, StringComparer.CurrentCulture)
                .Select(c => Summary(c.Row, c.Access));

        var groups = new List<CampusVirtualCourseGroup>();
        var academic = current.Where(c => codes[c.Row.CourseId].Academic).ToList();
        if (studentYear is { } year)
        {
            var own = academic.Where(c => codes[c.Row.CourseId].Year == year).ToList();
            foreach (var state in new[] { CampusVirtualSemesterState.Current, CampusVirtualSemesterState.Upcoming, CampusVirtualSemesterState.Earlier })
            {
                var inState = own.Where(c => SemesterState(codes[c.Row.CourseId].Semester, semester) == state).ToList();
                if (inState.Count > 0)
                {
                    var shown = state == CampusVirtualSemesterState.Current ? semester : semester == 1 ? 2 : 1;
                    groups.Add(new CampusVirtualCourseGroup(CampusVirtualCourseGroupKind.YourYear, year, shown, state, null, [.. Sorted(inState)]));
                }
            }
        }

        foreach (var other in academic.Where(c => codes[c.Row.CourseId].Year != studentYear).GroupBy(c => codes[c.Row.CourseId].Year!.Value)
                     .OrderBy(g => studentYear is { } y ? Math.Abs(g.Key - y) : 0).ThenByDescending(g => g.Key))
        {
            groups.Add(new CampusVirtualCourseGroup(CampusVirtualCourseGroupKind.OtherYear, other.Key, null, null, null, [.. Sorted(other)]));
        }

        var faculty = current.Where(c => !codes[c.Row.CourseId].Academic).ToList();
        if (faculty.Count > 0)
        {
            groups.Add(new CampusVirtualCourseGroup(CampusVirtualCourseGroupKind.Faculty, null, null, null, null, [.. Sorted(faculty)]));
        }

        foreach (var past in rows.Values.Where(r => !ids.Contains(r.CourseId) && r.Structure is not null)
                     .GroupBy(r => CourseNames.StartYearOf(r.StartDate)).OrderByDescending(g => g.Key ?? 0))
        {
            groups.Add(new CampusVirtualCourseGroup(CampusVirtualCourseGroupKind.Past, null, null, null,
                past.Key is { } y ? CourseNames.AcademicYear(y) : null, [.. Sorted(past.Select(r => (r, CampusVirtualCourseAccess.History)))]));
        }

        return new CampusVirtualCourseList(CourseNames.AcademicYear(startYear), semester, studentYear, groups);
    }

    /// <summary>The student's year: their cohort's, unless their courses clearly say another (a repeated year: fewer than 3
    /// academic courses of the cohort's year, and 3 or more of another, the most of which wins). Null when the profile says
    /// nothing.</summary>
    public static int? StudentYear(int? cohortYear, IEnumerable<int?> courseYears)
    {
        if (cohortYear is not { } year)
        {
            return null;
        }

        var counts = courseYears.OfType<int>().GroupBy(y => y).ToDictionary(g => g.Key, g => g.Count());
        if (counts.GetValueOrDefault(year) < 3 && counts.Where(c => c.Key != year && c.Value >= 3).OrderByDescending(c => c.Value).ThenByDescending(c => c.Key)
                .Select(c => (int?)c.Key).FirstOrDefault() is { } repeated)
        {
            return repeated;
        }

        return year;
    }

    private static CampusVirtualSemesterState SemesterState(int? courseSemester, int semester) => courseSemester switch
    {
        null or 12 => CampusVirtualSemesterState.Current,
        _ when courseSemester == semester => CampusVirtualSemesterState.Current,
        2 => CampusVirtualSemesterState.Upcoming,
        _ => CampusVirtualSemesterState.Earlier,
    };

    private static int NewCount(CampusVirtualCourse row)
    {
        if (row.LastVisitAt is not { } visit || row.Structure is null)
        {
            return 0;
        }

        var snapshot = JsonSerializer.Deserialize<CampusVirtualStructureSnapshot>(row.Structure, SnapshotJson);
        return snapshot?.Seen.Values.Count(s => s.ChangedAt > visit) ?? 0;
    }

    /// <summary>Course id → the position of its first class in the student's coming two weeks (their own classes first).</summary>
    private async Task<Dictionary<long, int>> TimetableOrderAsync(StudentTimetableChoices? choices, DateOnly today, CancellationToken cancellationToken)
    {
        var order = new Dictionary<long, int>();
        if (choices is null)
        {
            return order;
        }

        var snapshot = await timetable.GetAsync(cancellationToken);
        var index = 0;
        foreach (var occurrence in snapshot.ForStudent(choices, today, today.AddDays(13)))
        {
            if (CourseIdOf(occurrence.CampusVirtualUrl) is { } id)
            {
                order.TryAdd(id, index++);
            }
        }

        return order;
    }

    internal static long? CourseIdOf(string? url) =>
        url is not null && CourseUrlId().Match(url) is { Success: true } m && long.TryParse(m.Groups[1].ValueSpan, out var id) ? id : null;

    [GeneratedRegex(@"/course/view\.php\?id=(\d+)$")]
    private static partial Regex CourseUrlId();

    // --- a course ---

    public async Task<CampusVirtualCourseDetail> DetailAsync(OpenConnection open, long courseId, StudentTimetableChoices? choices,
        CancellationToken cancellationToken)
    {
        var session = open.Session;
        var body = await moodle.ReadAsync(session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "id").Add("value", courseId),
            cancellationToken);
        var course = MoodleJson.Array(body, "courses").FirstOrDefault(c => MoodleJson.Number(c, "id") == courseId);
        var row = await db.CampusVirtualCourses.FirstOrDefaultAsync(c => c.UserId == session.UserId && c.CourseId == courseId, cancellationToken);
        if (course.ValueKind != JsonValueKind.Object || MoodleJson.Array(body, "warnings").Any(w => MoodleJson.Number(w, "itemid") == courseId))
        {
            await LostAsync(row, cancellationToken);
            throw course.ValueKind == JsonValueKind.Object || row is not null
                ? new CampusVirtualNoAccessException(row?.Structure is not null)
                : new CampusVirtualNotFoundException();
        }

        var shortName = MoodleJson.String(course, "shortname") ?? "";
        var fullName = MoodleText.Formatted(MoodleJson.String(course, "fullname") ?? "");
        var category = MoodleJson.String(course, "categoryname");
        var contacts = MoodleJson.Array(course, "contacts")
            .Select(c => (Id: MoodleJson.Number(c, "id"), Name: MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? "")))
            .Where(c => c.Id is not null).Select(c => (Id: c.Id!.Value, c.Name)).DistinctBy(c => c.Id).ToList();

        var members = new Dictionary<long, JsonElement>();
        if (contacts.Count > 0)
        {
            var info = await moodle.ReadAsync(session, MoodleFunctions.MemberInfo, new MoodleParams().Add("referenceuserid", open.Row.MoodleUserId)
                .AddList("userids", contacts.Select(c => c.Id)).Add("includecontactrequests", false).Add("includeprivacyinfo", true), cancellationToken);
            foreach (var member in info.ValueKind == JsonValueKind.Array ? info.EnumerateArray() : Enumerable.Empty<JsonElement>())
            {
                if (MoodleJson.Number(member, "id") is { } id)
                {
                    members[id] = member;
                }
            }
        }

        var roles = await RolesAsync(choices, courseId, contacts, cancellationToken);
        var staff = contacts.Select(c =>
        {
            var member = members.GetValueOrDefault(c.Id);
            var known = member.ValueKind == JsonValueKind.Object;
            var photo = known && MoodleJson.String(member, "profileimageurl") is { } url
                ? files.Register(session.UserId, null, url, $"{c.Name}.jpg", null, null, null)
                : null;
            return new CampusVirtualStaffMember(c.Id, c.Name, roles.GetValueOrDefault(c.Id) ?? [], known && MoodleJson.Bool(member, "canmessage") == true,
                known && MoodleJson.Bool(member, "requirescontact") == true,
                known && MoodleJson.Bool(member, "showonlinestatus") == true ? MoodleJson.Bool(member, "isonline") : null, photo);
        }).ToList();

        var imageUrl = MoodleJson.String(course, "courseimage");
        var image = imageUrl is not null && !imageUrl.Contains("/course/generated/", StringComparison.Ordinal)
            ? files.Register(session.UserId, courseId, imageUrl, null, null, null, null)
            : null;
        var summary = files.CleanHtml(session.UserId, courseId, MoodleJson.String(course, "summary"));
        var startDate = MoodleJson.Time(course, "startdate");
        long? newsForum = null;
        try
        {
            var forums = await moodle.ReadAsync(session, MoodleFunctions.ForumsByCourses, new MoodleParams().AddList("courseids", [courseId]),
                cancellationToken);
            newsForum = Forums.Find(forums, f => MoodleJson.String(f, "type") == "news") is { } news ? MoodleJson.Number(news, "cmid") : null;
        }
        catch (MoodleErrorException)
        {
            // A header without its announcements rather than none when Moodle won't list the course's forums.
        }
        if (row is not null)
        {
            row.Listed(shortName, fullName, category, startDate, time.GetUtcNow());
        }

        await db.SaveChangesAsync(cancellationToken);
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualCourseDetail(courseId, shortName, fullName, CourseNames.Parse(shortName, category), category, startDate, summary,
            image, staff, CourseUrl(courseId), newsForum);
    }

    /// <summary>Each contact's roles from the student's timetable for this course: the teacher of their lecture, their
    /// lab, seminar or project, when exactly one contact matches that teacher's name. No guesses.</summary>
    private async Task<Dictionary<long, IReadOnlyList<CampusVirtualStaffRole>>> RolesAsync(StudentTimetableChoices? choices, long courseId,
        IReadOnlyList<(long Id, string Name)> contacts, CancellationToken cancellationToken)
    {
        var roles = new Dictionary<long, IReadOnlyList<CampusVirtualStaffRole>>();
        if (choices is null || contacts.Count == 0)
        {
            return roles;
        }

        var snapshot = await timetable.GetAsync(cancellationToken);
        var today = RomanianTime.Today(time);
        var classes = snapshot.ForStudent(choices, today.AddDays(-120), today.AddDays(120)).Where(o => CourseIdOf(o.CampusVirtualUrl) == courseId);
        var found = new Dictionary<long, HashSet<CampusVirtualStaffRole>>();
        foreach (var (teacher, kinds) in classes.Where(o => o.Teacher is not null).Select(o => (o.Teacher!, o.Kinds)).Distinct())
        {
            var matches = contacts.Where(c => StaffNames.Match(teacher, c.Name)).ToList();
            if (matches.Count != 1)
            {
                continue; // ambiguous, or nobody: no role
            }

            foreach (var kind in kinds)
            {
                CampusVirtualStaffRole? role = kind switch
                {
                    ActivityKind.Course => CampusVirtualStaffRole.Lecture,
                    ActivityKind.Lab => CampusVirtualStaffRole.Lab,
                    ActivityKind.Seminar => CampusVirtualStaffRole.Seminar,
                    ActivityKind.Project => CampusVirtualStaffRole.Project,
                    _ => null,
                };
                if (role is { } r)
                {
                    (found.TryGetValue(matches[0].Id, out var set) ? set : found[matches[0].Id] = []).Add(r);
                }
            }
        }

        foreach (var (id, set) in found)
        {
            roles[id] = [.. set.Order()];
        }

        return roles;
    }

    // --- contents ---

    public async Task<CampusVirtualContents> ContentsAsync(OpenConnection open, long courseId, CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var row = await RowAsync(userId, courseId, cancellationToken);
        JsonElement body;
        try
        {
            body = await moodle.ReadAsync(open.Session, MoodleFunctions.CourseContents, new MoodleParams().Add("courseid", courseId), cancellationToken);
        }
        catch (MoodleErrorException e) when (NoAccessCodes.Contains(e.ErrorCode))
        {
            await LostAsync(row, cancellationToken);
            throw new CampusVirtualNoAccessException(row.Structure is not null);
        }

        var previous = row.Structure is null ? null : JsonSerializer.Deserialize<CampusVirtualStructureSnapshot>(row.Structure, SnapshotJson);
        var now = Now();
        var builder = new CourseContents(userId, courseId, Site, files, Retags(row), previous?.Seen ?? new Dictionary<long, CampusVirtualItemSeen>(),
            row.LastVisitAt, now);
        var contents = builder.Build(body);
        row.StructureTaken(JsonSerializer.Serialize(new CampusVirtualStructureSnapshot(contents, builder.Seen), SnapshotJson), now);
        await db.SaveChangesAsync(cancellationToken);
        await files.SaveAsync(cancellationToken);
        return contents;
    }

    public static IReadOnlyDictionary<long, CampusVirtualPart> Retags(CampusVirtualCourse row) =>
        row.SectionParts is null
            ? new Dictionary<long, CampusVirtualPart>()
            : (JsonSerializer.Deserialize<Dictionary<string, CampusVirtualPart>>(row.SectionParts, SnapshotJson) ?? [])
                .Where(p => long.TryParse(p.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                .ToDictionary(p => long.Parse(p.Key, CultureInfo.InvariantCulture), p => p.Value);

    /// <summary>Saves the student's re-tags (an empty map resets them) and answers them.</summary>
    public async Task<CampusVirtualSectionParts> RetagAsync(Guid userId, long courseId, IReadOnlyDictionary<string, CampusVirtualPart> parts,
        CancellationToken cancellationToken)
    {
        var row = await RowAsync(userId, courseId, cancellationToken);
        row.Retag(parts.Count == 0 ? null : JsonSerializer.Serialize(parts, SnapshotJson));
        await db.SaveChangesAsync(cancellationToken);
        return new CampusVirtualSectionParts(parts);
    }

    public async Task VisitAsync(Guid userId, long courseId, CancellationToken cancellationToken)
    {
        var row = await RowAsync(userId, courseId, cancellationToken);
        row.Visited(Now());
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<CampusVirtualCourse> RowAsync(Guid userId, long courseId, CancellationToken cancellationToken)
    {
        var row = await db.CampusVirtualCourses.FirstOrDefaultAsync(c => c.UserId == userId && c.CourseId == courseId, cancellationToken);
        if (row is null)
        {
            row = new CampusVirtualCourse(userId, courseId, time.GetUtcNow());
            db.CampusVirtualCourses.Add(row);
        }

        return row;
    }

    private async Task LostAsync(CampusVirtualCourse? row, CancellationToken cancellationToken)
    {
        if (row is null)
        {
            return;
        }

        row.AccessLost(time.GetUtcNow());
        if (db.Entry(row).State != EntityState.Added || row.Structure is not null)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            db.Entry(row).State = EntityState.Detached; // nothing to keep for a course never seen with access
        }
    }

    // --- grades ---

    public async Task<CampusVirtualGrades> GradesAsync(OpenConnection open, long courseId, CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var now = Now();
        var row = await RowAsync(userId, courseId, cancellationToken);
        JsonElement body;
        try
        {
            body = await moodle.ReadAsync(open.Session, MoodleFunctions.GradeItems,
                new MoodleParams().Add("courseid", courseId).Add("userid", open.Row.MoodleUserId), cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode == "nopermissiontoviewgrades")
        {
            if (db.Entry(row).State == EntityState.Added)
            {
                db.Entry(row).State = EntityState.Detached;
            }

            return new CampusVirtualGrades(courseId, false, [], null, now);
        }
        catch (MoodleErrorException e) when (NoAccessCodes.Contains(e.ErrorCode))
        {
            await LostAsync(row, cancellationToken);
            throw new CampusVirtualNoAccessException(row.Structure is not null);
        }

        var categoryNames = new Dictionary<long, string>();
        try
        {
            var items = await moodle.ReadAsync(open.Session, MoodleFunctions.GradeItemCategories, new MoodleParams().Add("courseid", courseId),
                cancellationToken);
            foreach (var item in MoodleJson.Array(items, "gradeItems"))
            {
                if (MoodleJson.Number(item, "id") is { } id && MoodleJson.String(item, "category") is { } name)
                {
                    categoryNames[id] = MoodleText.Formatted(name);
                }
            }
        }
        catch (MoodleErrorException)
        {
            // Headings without names rather than no grades.
        }

        var previous = row.Grades is null ? null : JsonSerializer.Deserialize<CampusVirtualGradesSnapshot>(row.Grades, SnapshotJson);
        var (grades, seen) = Grades.Build(userId, courseId, body, categoryNames, files, previous?.Seen, row.LastVisitAt, now);
        row.GradesTaken(JsonSerializer.Serialize(new CampusVirtualGradesSnapshot(grades, seen), SnapshotJson), now);
        await db.SaveChangesAsync(cancellationToken);
        await files.SaveAsync(cancellationToken);
        return grades;
    }

    // --- an activity ---

    public async Task<CampusVirtualActivity> ActivityAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        var session = open.Session;
        JsonElement cm;
        try
        {
            cm = MoodleJson.Object(await moodle.ReadAsync(session, MoodleFunctions.CourseModule, new MoodleParams().Add("cmid", cmid), cancellationToken), "cm")
                ?? throw new CampusVirtualNotFoundException();
        }
        catch (MoodleErrorException e) when (e.ErrorCode is "invalidrecord" or "invalidcoursemodule" || NoAccessCodes.Contains(e.ErrorCode))
        {
            throw new CampusVirtualNotFoundException();
        }

        var courseId = MoodleJson.Number(cm, "course") ?? throw new CampusVirtualNotFoundException();
        var modName = MoodleJson.String(cm, "modname") ?? "";
        var contents = await moodle.ReadAsync(session, MoodleFunctions.CourseContents, new MoodleParams().Add("courseid", courseId)
            .Add("options[0][name]", "cmid").Add("options[0][value]", cmid), cancellationToken);
        var module = (contents.ValueKind == JsonValueKind.Array ? contents.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .SelectMany(s => MoodleJson.Array(s, "modules")).FirstOrDefault(m => MoodleJson.Number(m, "id") == cmid);
        if (module.ValueKind != JsonValueKind.Object)
        {
            throw new CampusVirtualNotFoundException(); // hidden from the student
        }

        var builder = new CourseContents(session.UserId, courseId, Site, files, new Dictionary<long, CampusVirtualPart>(),
            new Dictionary<long, CampusVirtualItemSeen>(), null, time.GetUtcNow());
        var item = builder.Build(JsonSerializer.SerializeToElement(new[]
        {
            new Dictionary<string, object> { ["id"] = 0, ["section"] = 1, ["name"] = "", ["modules"] = new[] { module } },
        })).Sections.SelectMany(s => s.Items).FirstOrDefault() ?? throw new CampusVirtualNotFoundException();

        string? pageHtml = null;
        var description = files.CleanHtml(session.UserId, courseId, MoodleJson.String(module, "description"));
        if (modName == "page")
        {
            var pages = await moodle.ReadAsync(session, MoodleFunctions.Pages, new MoodleParams().AddList("courseids", [courseId]), cancellationToken);
            if (MoodleJson.Array(pages, "pages").FirstOrDefault(p => MoodleJson.Number(p, "coursemodule") == cmid) is { ValueKind: JsonValueKind.Object } page)
            {
                pageHtml = files.CleanHtml(session.UserId, courseId, MoodleJson.String(page, "content"));
                if (description.Length == 0)
                {
                    description = files.CleanHtml(session.UserId, courseId, MoodleJson.String(page, "intro"));
                }
            }
        }

        await files.SaveAsync(cancellationToken);
        return new CampusVirtualActivity(cmid, courseId, modName, MoodleText.Formatted(MoodleJson.String(cm, "name") ?? item.Name), item.Available,
            item.Restriction, item.Dates, item.Html ?? description, pageHtml, item.Files, item.Link, item.CvUrl);
    }

    // --- search ---

    public const int MaxResults = 50;

    /// <summary>Searches the names CampusPulse kept of the student's courses (courses, sections, activities, files) and
    /// labels' text: every word of <paramref name="query"/> must start a word there, diacritics and case ignored. No call to
    /// Campus Virtual.</summary>
    public async Task<CampusVirtualSearchResults> SearchAsync(Guid userId, string query, long? courseId, CancellationToken cancellationToken)
    {
        var words = Words(query);
        var rows = await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == userId && (courseId == null || c.CourseId == courseId))
            .ToListAsync(cancellationToken);
        var results = new List<CampusVirtualSearchResult>();
        if (words.Count == 0)
        {
            return new CampusVirtualSearchResults(query, [], false);
        }

        bool Hit(string? text) => text is not null && Words(text) is var target && words.All(w => target.Any(t => t.StartsWith(w, StringComparison.Ordinal)));

        foreach (var row in rows.OrderBy(r => r.AccessLostAt is null ? 0 : 1).ThenBy(r => r.FullName, StringComparer.CurrentCulture))
        {
            if (Hit($"{row.FullName} {row.ShortName} {CourseNames.Parse(row.ShortName, row.CategoryName).Code}"))
            {
                results.Add(new CampusVirtualSearchResult(CampusVirtualSearchKind.Course, row.FullName, row.CourseId, row.FullName, null, null, null, null, null));
            }

            if (row.Structure is null || JsonSerializer.Deserialize<CampusVirtualStructureSnapshot>(row.Structure, SnapshotJson) is not { } snapshot)
            {
                continue;
            }

            void Walk(CampusVirtualSection section)
            {
                if (Hit(section.Name))
                {
                    results.Add(new CampusVirtualSearchResult(CampusVirtualSearchKind.Section, section.Name, row.CourseId, row.FullName, null, null, null, null, null));
                }

                foreach (var item in section.Items)
                {
                    if (item.Subsection is { } sub)
                    {
                        Walk(sub);
                        continue;
                    }

                    if (item.ModName == "label")
                    {
                        var text = MoodleText.Plain(item.Html ?? "");
                        if (Hit(text))
                        {
                            results.Add(new CampusVirtualSearchResult(CampusVirtualSearchKind.Label, item.Name, row.CourseId, row.FullName, section.Name,
                                item.Cmid, item.ModName, null, text.Length > 160 ? text[..160] + "…" : text));
                        }

                        continue;
                    }

                    if (Hit(item.Name))
                    {
                        results.Add(new CampusVirtualSearchResult(CampusVirtualSearchKind.Activity, item.Name, row.CourseId, row.FullName, section.Name,
                            item.Cmid, item.ModName, null, null));
                    }

                    foreach (var file in item.Files.Where(f => Hit(f.Name)))
                    {
                        results.Add(new CampusVirtualSearchResult(CampusVirtualSearchKind.File, file.Name, row.CourseId, row.FullName, section.Name,
                            item.Cmid, item.ModName, file.FileId, null));
                    }
                }
            }

            foreach (var section in snapshot.Contents.Sections)
            {
                Walk(section);
            }
        }

        var ordered = results.OrderBy(r => r.Kind).ToList();
        return new CampusVirtualSearchResults(query, [.. ordered.Take(MaxResults)], ordered.Count > MaxResults);
    }

    private static List<string> Words(string text) =>
        [.. WordPattern().Matches(CourseNames.Fold(text)).Select(m => m.Value)];

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    // --- history ---

    public async Task<CampusVirtualHistory> HistoryAsync(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await db.CampusVirtualCourses.AsNoTracking().Where(c => c.UserId == userId && c.AccessLostAt != null && c.Structure != null)
            .ToListAsync(cancellationToken);
        return new CampusVirtualHistory([.. rows.GroupBy(r => CourseNames.StartYearOf(r.StartDate)).OrderByDescending(g => g.Key ?? 0)
            .Select(g => new CampusVirtualHistoryYear(g.Key is { } y ? CourseNames.AcademicYear(y) : "", [.. g.OrderBy(r => r.FullName, StringComparer.CurrentCulture)
                .Select(Kept)]))]);
    }

    public async Task<CampusVirtualKeptCourseDetail?> KeptAsync(Guid userId, long courseId, CancellationToken cancellationToken)
    {
        var row = await db.CampusVirtualCourses.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId && c.CourseId == courseId
            && (c.Structure != null || c.Grades != null), cancellationToken);
        if (row is null)
        {
            return null;
        }

        var structure = row.Structure is null ? null : JsonSerializer.Deserialize<CampusVirtualStructureSnapshot>(row.Structure, SnapshotJson);
        var grades = row.Grades is null ? null : JsonSerializer.Deserialize<CampusVirtualGradesSnapshot>(row.Grades, SnapshotJson);
        return new CampusVirtualKeptCourseDetail(Kept(row), structure?.Contents, grades?.Grades);
    }

    private static CampusVirtualKeptCourse Kept(CampusVirtualCourse row) =>
        new(row.CourseId, row.ShortName, row.FullName, CourseNames.Parse(row.ShortName, row.CategoryName), row.StructureAt ?? row.GradesAt,
            row.AccessLostAt);

    /// <summary>Deletes what CampusPulse kept of one course (or of every course, <paramref name="courseId"/> null): its
    /// snapshots and its files' rows. A course still enrolled keeps its row (names, visits, re-tags) and is kept again the
    /// next time it is opened; one Campus Virtual no longer gives goes entirely.</summary>
    public async Task ForgetAsync(Guid userId, long? courseId, CancellationToken cancellationToken)
    {
        var rows = await db.CampusVirtualCourses.Where(c => c.UserId == userId && (courseId == null || c.CourseId == courseId))
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            if (row.AccessLostAt is not null)
            {
                db.CampusVirtualCourses.Remove(row);
            }
            else if (courseId is not null)
            {
                row.ForgetHistory();
            }
        }

        var lost = rows.Where(r => r.AccessLostAt is not null || courseId is not null).Select(r => (long?)r.CourseId).ToList();
        await db.SaveChangesAsync(cancellationToken);
        await db.CampusVirtualFiles.Where(f => f.UserId == userId && lost.Contains(f.CourseId)).ExecuteDeleteAsync(cancellationToken);
    }
}

/// <summary>Matching a timetable's teacher ("Ș.l. Dr. Ing. M. Ionescu", "IONESCU Maria") with a Campus Virtual name ("Maria
/// Ionescu"): titles dropped, diacritics and case ignored, the surname and the first name's initial, in either order.</summary>
public static partial class StaffNames
{
    private static readonly HashSet<string> Titles = new(StringComparer.Ordinal)
    {
        "prof", "conf", "sl", "s", "l", "dr", "ing", "asist", "lect", "drd", "univ", "mat", "ec", "phd", "msc", "dipl", "cs", "cercet",
    };

    public static bool Match(string teacher, string fullName)
    {
        var parts = Tokens(teacher);
        var name = Tokens(fullName).Where(t => t.Length > 1).ToList();
        if (parts.Count == 0 || name.Count < 2)
        {
            return false;
        }

        // Some token of the name is a surname in the teacher's text, and another of the name's tokens starts with one of
        // the teacher's other tokens' initial (or equals it).
        foreach (var surname in name)
        {
            if (!parts.Contains(surname))
            {
                continue;
            }

            var others = parts.Where(p => p != surname).ToList();
            if (name.Where(n => n != surname).Any(first => others.Any(o => o.Length == 1 ? first[0] == o[0] : first == o)))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> Tokens(string text) =>
        [.. NameToken().Matches(CourseNames.Fold(text)).Select(m => m.Value).Where(t => !Titles.Contains(t))];

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex NameToken();
}
