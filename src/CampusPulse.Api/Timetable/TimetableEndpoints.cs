using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Timetable;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CampusPulse.Api.Timetable;

public sealed record TeachingWeekResponse(int Number, DateOnly StartsOn);

/// <summary>A calendar name in Romanian and English: a client shows the one of its UI language. <see cref="En"/> is the
/// Romanian name when the timetable gives no English one.</summary>
public sealed record CalendarNameResponse(string Ro, string En)
{
    public static CalendarNameResponse Of(CalendarName name) => new(name.Ro, name.En ?? name.Ro);
}

public sealed record NonTeachingDayResponse(DateOnly Date, CalendarNameResponse Reason);

/// <summary>A break between teaching weeks, both dates included; <see cref="Name"/> is null when the timetable names none.</summary>
public sealed record BreakResponse(DateOnly From, DateOnly To, CalendarNameResponse? Name);

/// <summary>Body of <c>GET /semesters/current</c>. <see cref="TodayWeek"/> is null outside teaching weeks.</summary>
public sealed record SemesterResponse(
    Guid Id,
    string AcademicYear,
    int Number,
    IReadOnlyList<TeachingWeekResponse> Weeks,
    IReadOnlyList<NonTeachingDayResponse> NonTeachingDays,
    IReadOnlyList<BreakResponse> Breaks,
    DateOnly Today,
    int? TodayWeek);

public sealed record StudyGroupResponse(Guid Id, string ProgrammeCode, string ProgrammeName, int Year, string Series, string Label)
{
    public static StudyGroupResponse Of(StudyGroup group, Programme programme) =>
        new(group.Id, programme.Code, programme.Name, group.Year, group.Series, group.Label);
}

public sealed record ProgrammeYearResponse(int Year, IReadOnlyList<StudyGroupResponse> Groups);

public sealed record ProgrammeResponse(string Code, string Name, IReadOnlyList<ProgrammeYearResponse> Years);

public sealed record OfferedSlotResponse(
    Guid Id,
    IReadOnlyList<ActivityKind> Kinds,
    DayOfWeek Weekday,
    TimeOnly StartsAt,
    TimeOnly EndsAt,
    string? Room,
    IReadOnlyList<int> Weeks);

/// <summary>A subject of a study group: one a student chooses (optional) or picks a time for (pick-slot), with its offers, or one
/// everyone in the group has (fixed), without any.
/// <see cref="CampusVirtualUrl"/>: its course page on Campus Virtual, null when it has none we know of.</summary>
public sealed record ChoiceSubjectResponse(Guid Id, string Name, string? ShortName, string? CampusVirtualUrl, SubjectChoice Choice,
    IReadOnlyList<OfferedSlotResponse> Offers);

/// <summary>
/// One class on one date. <see cref="Optional"/>: the subject is optional (in a student's own
/// timetable only when they chose it). <see cref="OfferedSlotId"/>: it's the student's pick of an
/// offered slot rather than a grid slot. <see cref="CampusVirtualUrl"/>: the subject's course page on Campus
/// Virtual, null when it has none we know of. <see cref="RoomLocation"/>: the room's building and floor, null when
/// the room isn't placed (or there is none).
/// </summary>
public sealed record OccurrenceResponse(
    DateOnly Date,
    int Week,
    TimeOnly StartsAt,
    TimeOnly EndsAt,
    Guid SubjectId,
    string Subject,
    string? ShortName,
    string? CampusVirtualUrl,
    IReadOnlyList<ActivityKind> Kinds,
    string? Room,
    RoomLocationResponse? RoomLocation,
    string? Teacher,
    string? Note,
    bool Optional,
    Guid? SlotId,
    Guid? OfferedSlotId);

public sealed record TimetableNoteResponse(string Text);

/// <summary>Body of <c>GET /me/timetable</c> and <c>GET /timetable/groups/{id}</c>: the classes from
/// <see cref="From"/> to <see cref="To"/> (dates included), in date and time order, and the notes of the
/// group's year (sport, tutoring hours, rotas written out). A student's: <see cref="StudyGroup"/> is their group in these dates'
/// semester (<see cref="SemesterId"/>), and <see cref="PickGroupAgain"/> says that this semester doesn't have it, so that these days are empty
/// until they pick one of its groups. <see cref="ChooseSubjects"/>: optional classes and labs may be missing from these days, because the
/// student hasn't answered this semester's subjects step. Neither for a semester that is over. Both can be settled before the semester
/// begins: <c>GET /timetable/programmes?semesterId=</c>, then <c>PUT /me/settings</c>, <c>PUT /me/subjects/{subjectId}</c> and
/// <c>PUT /me/semesters/{semesterId}/subjects-answered</c>. <see cref="ImportedAt"/>: when the workbook of the group's timetable was last
/// loaded, which is how old these classes are, however fresh the answer; null without a group. <see cref="PickTimeAgain"/>: the
/// student's subjects whose class the faculty moved, so that the time they had picked is gone and the class is missing from these days
/// until they pick a new one (<c>PUT /me/subjects/{subjectId}</c>); empty when there is none, and for a group's timetable.</summary>
public sealed record TimetableResponse(
    DateOnly From,
    DateOnly To,
    StudyGroupResponse? StudyGroup,
    IReadOnlyList<OccurrenceResponse> Occurrences,
    IReadOnlyList<TimetableNoteResponse> Notes,
    bool PickGroupAgain = false,
    bool ChooseSubjects = false,
    Guid? SemesterId = null,
    DateTimeOffset? ImportedAt = null)
{
    public IReadOnlyList<SubjectToPick> PickTimeAgain { get; init; } = [];
}

/// <summary>A chosen subject that needs a new time.</summary>
public sealed record SubjectToPick(Guid SubjectId, string Name, string? ShortName);

/// <summary>Body of <c>GET /me/settings</c>: the student's group in the current semester (the same programme, year, series, group and
/// subgroup as the one they picked, within an academic year). <see cref="NoLongerOffered"/>: the group isn't in the latest
/// import of its workbook (the student picks again). <see cref="FromAnotherSemester"/>: it belongs to a
/// semester that isn't the current one, which doesn't have it (the student picks again). <see cref="SuggestedGroup"/>: with either of
/// them, the current semester's group to offer first, so that picking again is one tap (the same one, a year of study up in a new
/// academic year); null when there is none like it. Never chosen for the student. <see cref="ChooseSubjects"/>: the group has optional
/// subjects or lab times to pick in the current semester (<see cref="SemesterId"/>), and the student neither chose any nor said that they
/// take none (<c>PUT /me/semesters/{semesterId}/subjects-answered</c>): until then those classes are missing from their timetable.
/// <see cref="NextSemester"/>: the one to begin after the current, once it is imported.</summary>
public sealed record StudentSettingsResponse(StudyGroupResponse? StudyGroup, bool NoLongerOffered, bool FromAnotherSemester,
    StudyGroupResponse? SuggestedGroup = null, bool ChooseSubjects = false, Guid? SemesterId = null, NextSemesterResponse? NextSemester = null);

/// <summary>The next semester for a student, who can settle it before it begins without changing this one. <see cref="StudyGroup"/>: their group
/// there (by its place, or picked ahead); null with <see cref="PickGroupAgain"/>: it doesn't have theirs, pick one of
/// <c>GET /timetable/programmes?semesterId=</c>, <see cref="SuggestedGroup"/> first. <see cref="ChooseSubjects"/>: as in the settings, for that
/// semester (<c>GET /timetable/groups/{id}/choices</c> with its group).</summary>
public sealed record NextSemesterResponse(Guid SemesterId, string AcademicYear, int Number, DateOnly StartsOn, StudyGroupResponse? StudyGroup,
    bool PickGroupAgain, StudyGroupResponse? SuggestedGroup, bool ChooseSubjects);

/// <summary>Body of <c>PUT /me/settings</c>: the student's study group, or null to clear it. A group of a semester still to come is theirs
/// for that semester only; until then nothing changes.</summary>
public sealed record UpdateStudentSettingsRequest(Guid? StudyGroupId);

/// <summary>A subject the student chose. <see cref="NoLongerOffered"/>: the latest import of its workbook
/// doesn't have it any more. <see cref="CampusVirtualUrl"/>: its course page on Campus Virtual, null when it has
/// none we know of. <see cref="FromAnotherSemester"/>: it belongs to a semester that isn't the current one (an optional subject of
/// semester 1, in semester 2). <see cref="PickTimeAgain"/>: the faculty moved the class, so the time the student had picked is gone and
/// they have to pick a new one; any new choice settles it, also one without a time.</summary>
public sealed record StudentSubjectResponse(Guid SubjectId, string Name, string? ShortName, string? CampusVirtualUrl, SubjectChoice Choice,
    Guid? OfferedSlotId, bool NoLongerOffered, bool FromAnotherSemester = false, bool PickTimeAgain = false);

/// <summary>Body of <c>PUT /me/subjects/{subjectId}</c>: the offered slot picked, or null for none yet.</summary>
public sealed record PickSubjectRequest(Guid? OfferedSlotId);

/// <summary>A room: its code as the timetables write it (<c>B528A</c>), its seats when known, and where it is
/// (<see cref="Location"/>: building and floor, null when the room isn't placed).</summary>
public sealed record RoomResponse(string Code, int? Capacity, RoomLocationResponse? Location)
{
    public static RoomResponse Of(Room room) => new(room.Code, room.Capacity, RoomLocations.Curated.Of(room.Code));
}

/// <summary>A class or offered slot in a room. <see cref="CampusVirtualUrl"/>: the subject's course page on
/// Campus Virtual, null when it has none we know of.</summary>
public sealed record RoomOccurrenceResponse(
    TimeOnly StartsAt,
    TimeOnly EndsAt,
    string Subject,
    string? CampusVirtualUrl,
    IReadOnlyList<ActivityKind> Kinds,
    IReadOnlyList<string> Groups,
    bool Offered);

public sealed record RoomTimetableResponse(DateOnly Date, int? Week, RoomResponse Room, IReadOnlyList<RoomOccurrenceResponse> Occurrences);

/// <summary>
/// The timetable (CampusPulse-ro/api#5). Everything needs sign-in: the faculty shares these files with
/// UPT accounts only. Dates are Romanian dates, and the API expands the weekly slots into dates itself
/// (teaching weeks, breaks, non-teaching days, each slot's weeks), so no client handles parity.
/// </summary>
public static class TimetableEndpoints
{
    public const int MaxRangeDays = 31;

    /// <summary>The timetable cache (<see cref="TimetableCache"/>) and its <c>TimetableCache</c> options.</summary>
    public static IServiceCollection AddCampusPulseTimetable(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TimetableCacheOptions>(configuration.GetSection(TimetableCacheOptions.Section));
        services.AddSingleton<TimetableCache>();
        services.AddSingleton<StudyGroupNotices>();
        services.AddHostedService(provider => provider.GetRequiredService<StudyGroupNotices>());
        return services;
    }

    public static IEndpointRouteBuilder MapTimetable(this IEndpointRouteBuilder app)
    {
        RomanianTime.EnsureAvailable();
        var timetable = app.MapGroup("").RequireAuthorization().WithTags("Timetable");

        timetable.MapGet("/semesters/current", GetCurrentSemester)
            .WithName("GetCurrentSemester")
            .WithHttpCaching(HttpCacheScope.SharedToday)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/timetable/programmes", GetProgrammes)
            .WithName("GetProgrammes")
            .WithHttpCaching(HttpCacheScope.SharedToday)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/timetable/groups/{id:guid}", GetGroupTimetable)
            .WithName("GetGroupTimetable")
            .WithHttpCaching(request => request.Query.ContainsKey("from") || request.Query.ContainsKey("to") ? HttpCacheScope.Shared : HttpCacheScope.SharedToday)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/timetable/groups/{id:guid}/choices", GetGroupChoices)
            .WithName("GetGroupChoices")
            .WithHttpCaching(HttpCacheScope.Shared)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/me/settings", GetSettings)
            .WithName("GetStudentSettings")
            .WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapPut("/me/settings", UpdateSettings)
            .WithName("UpdateStudentSettings")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapPut("/me/semesters/{semesterId:guid}/subjects-answered", AnswerSubjects)
            .WithName("AnswerStudentSubjects")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/me/subjects", GetSubjects)
            .WithName("GetStudentSubjects")
            .WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapPut("/me/subjects/{subjectId:guid}", PickSubject)
            .WithName("PickStudentSubject")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapDelete("/me/subjects/{subjectId:guid}", DropSubject)
            .WithName("DropStudentSubject")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/me/timetable", GetMyTimetable)
            .WithName("GetMyTimetable")
            .WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/rooms", GetRooms)
            .WithName("GetRooms")
            .WithHttpCaching(HttpCacheScope.Shared)
            .Produces(StatusCodes.Status401Unauthorized);

        timetable.MapGet("/rooms/{code}/timetable", GetRoomTimetable)
            .WithName("GetRoomTimetable")
            .WithHttpCaching(request => request.Query.ContainsKey("date") ? HttpCacheScope.Shared : HttpCacheScope.SharedToday)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    /// <summary>The semester that contains today, else the next one to start, else the last one.</summary>
    internal static async Task<Results<Ok<SemesterResponse>, ProblemHttpResult>> GetCurrentSemester(TimetableCache cache,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var today = Today(time);
        var timetable = await cache.GetAsync(t => t.CurrentSemester(today) is not null, idsFromDatabase: false, cancellationToken);
        if (timetable.CurrentSemester(today) is not { } semester)
        {
            return NoTimetable();
        }

        return TypedResults.Ok(new SemesterResponse(semester.Id, semester.AcademicYear, semester.Number,
            [.. semester.Weeks.OrderBy(w => w.Number).Select(w => new TeachingWeekResponse(w.Number, w.StartsOn))],
            [.. semester.NonTeachingDays.OrderBy(d => d.Date).Select(d => new NonTeachingDayResponse(d.Date, CalendarNameResponse.Of(d.Reason)))],
            [.. semester.Breaks.OrderBy(b => b.From).Select(b => new BreakResponse(b.From, b.To, b.Name is { } name ? CalendarNameResponse.Of(name) : null))],
            today, semester.WeekOf(today)));
    }

    /// <summary>The programmes of the current semester, or of <paramref name="semesterId"/> (to pick a group ahead), their years and study
    /// groups: what a student picks their group from.</summary>
    internal static async Task<Results<Ok<IReadOnlyList<ProgrammeResponse>>, ProblemHttpResult>> GetProgrammes(Guid? semesterId, TimetableCache cache,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var today = Today(time);
        Semester? Wanted(TimetableSnapshot t) => semesterId is { } id ? t.Semester(id) : t.CurrentSemester(today);
        var timetable = await cache.GetAsync(t => Wanted(t) is not null, idsFromDatabase: false, cancellationToken);
        return Wanted(timetable) is { } semester ? TypedResults.Ok(timetable.Programmes(semester.Id)) : semesterId is null ? NoTimetable() : NoSemester();
    }

    /// <summary>A study group's classes, optional subjects included (marked).</summary>
    internal static async Task<Results<Ok<TimetableResponse>, ProblemHttpResult>> GetGroupTimetable(Guid id, DateOnly? from,
        DateOnly? to, TimetableCache cache, TimeProvider time, CancellationToken cancellationToken)
    {
        if (Range(from, to, time) is not { } range)
        {
            return BadRange();
        }

        var (first, last) = range;
        var timetable = await cache.GetAsync(t => t.Group(id) is not null, idsFromDatabase: false, cancellationToken);
        if (timetable.Group(id) is null)
        {
            return NoGroup();
        }

        return TypedResults.Ok(TimetableResponseOf(timetable, id, first, last, timetable.ForGroup(id, first, last)));
    }

    /// <summary>A group's fixed subjects, and its year's optional and pick-a-time ones with every slot they're offered at.</summary>
    internal static async Task<Results<Ok<IReadOnlyList<ChoiceSubjectResponse>>, ProblemHttpResult>> GetGroupChoices(Guid id,
        TimetableCache cache, CancellationToken cancellationToken)
    {
        var timetable = await cache.GetAsync(t => t.Group(id) is not null, idsFromDatabase: false, cancellationToken);
        return timetable.Group(id) is { } group ? TypedResults.Ok(timetable.Choices(group)) : NoGroup();
    }

    internal static async Task<Results<Ok<StudentSettingsResponse>, ProblemHttpResult>> GetSettings(ClaimsPrincipal principal,
        CampusPulseDbContext db, TimetableCache cache, TimeProvider time, CancellationToken cancellationToken)
    {
        return await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken) is { } student
            ? TypedResults.Ok(await SettingsResponseAsync(cache, student, time, cancellationToken)) : MeEndpoint.NoAccount();
    }

    /// <summary>The settings body. The student's groups come from the database, so the cache checks at once if it doesn't have them yet.</summary>
    private static async Task<StudentSettingsResponse> SettingsResponseAsync(TimetableCache cache, StudentTimetableChoices student, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var timetable = await cache.GetAsync(t => student.GroupIds.All(id => t.Group(id) is not null), idsFromDatabase: true, cancellationToken);
        var today = Today(time);
        var current = timetable.CurrentSemester(today);
        var next = timetable.NextSemester(today) is { } coming ? NextResponse(timetable, student, coming) : null;
        if (timetable.GroupOn(student, today) is not { } group)
        {
            return new StudentSettingsResponse(null, false, false, SemesterId: current?.Id, NextSemester: next);
        }

        var (gone, elsewhere) = (group.RetiredAt is not null, current is not null && current.Id != group.SemesterId);
        return new StudentSettingsResponse(timetable.GroupResponse(group.Id), gone, elsewhere,
            current is not null && (gone || elsewhere) ? timetable.GroupResponse(timetable.SuggestedGroup(group, current)?.Id) : null,
            current is not null && timetable.AsksForSubjects(student, current), current?.Id, next);
    }

    private static NextSemesterResponse NextResponse(TimetableSnapshot timetable, StudentTimetableChoices student, Semester semester)
    {
        var (group, before) = (timetable.GroupIn(student, semester), timetable.GroupBefore(student, semester));
        return new NextSemesterResponse(semester.Id, semester.AcademicYear, semester.Number, semester.FirstDay, timetable.GroupResponse(group?.Id),
            group is null && before is not null, group is null && before is not null ? timetable.GroupResponse(timetable.SuggestedGroup(before, semester)?.Id) : null,
            timetable.AsksForSubjects(student, semester));
    }

    /// <summary>Sets the student's study group (null clears it). 400 for a group that doesn't exist. A group of a semester still to come is
    /// kept for that semester alone, so that today's timetable stays (CampusPulse-ro/api#187).</summary>
    internal static async Task<Results<Ok<StudentSettingsResponse>, ProblemHttpResult>> UpdateSettings(
        UpdateStudentSettingsRequest request, ClaimsPrincipal principal, CampusPulseDbContext db, TimetableCache cache, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await UserAsync(db, principal, cancellationToken) is not { } user)
        {
            return MeEndpoint.NoAccount();
        }

        // Checked in the database, not the cache: a write goes by what is stored now.
        if (request.StudyGroupId is { } groupId && !await db.StudyGroups.AnyAsync(g => g.Id == groupId && g.RetiredAt == null, cancellationToken))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "No such study group",
                detail: "studyGroupId must be one of GET /timetable/programmes (a group no longer offered can't be picked).");
        }

        var timetable = await cache.GetAsync(t => request.StudyGroupId is not { } id || t.Group(id) is not null, idsFromDatabase: true, cancellationToken);
        var today = Today(time);
        var semester = request.StudyGroupId is { } wanted && timetable.Group(wanted) is { } group ? timetable.Semester(group.SemesterId) : null;
        var ahead = semester is not null && semester.FirstDay > today && semester.Id != timetable.CurrentSemester(today)?.Id;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var semesters = await db.StudentSemesters.Where(s => s.UserId == user.Id).ToListAsync(cancellationToken);
                if (ahead)
                {
                    SemesterOf(db, semesters, user.Id, semester!.Id, time).SetStudyGroup(request.StudyGroupId, time.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    return TypedResults.Ok(await SettingsResponseAsync(cache, (await StudentTimetableChoices.LoadAsync(db, [user.Id], cancellationToken))[0], time,
                        cancellationToken));
                }

                // The pick counts from now on: one made ahead for the same semester is over, and with none all are.
                foreach (var earlier in semesters.Where(s => s.StudyGroupId is not null && (request.StudyGroupId is null || s.SemesterId == semester?.Id)))
                {
                    earlier.SetStudyGroup(null, time.GetUtcNow());
                }

                var settings = await db.StudentSettings.SingleOrDefaultAsync(s => s.UserId == user.Id, cancellationToken);
                if (settings is null)
                {
                    settings = new StudentSettings(user.Id, time.GetUtcNow());
                    db.StudentSettings.Add(settings);
                }

                settings.SetStudyGroup(request.StudyGroupId, time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                return TypedResults.Ok(await SettingsResponseAsync(cache, (await StudentTimetableChoices.LoadAsync(db, [user.Id], cancellationToken))[0], time,
                    cancellationToken));
            }
            catch (DbUpdateException e) when (attempt == 1 && IsRace(e))
            {
                // Another request created the row first, or the account was deleted meanwhile: read again.
                db.ChangeTracker.Clear();
                if (await UserAsync(db, principal, cancellationToken) is null)
                {
                    return MeEndpoint.NoAccount();
                }
            }
        }
    }

    private static StudentSemester SemesterOf(CampusPulseDbContext db, IEnumerable<StudentSemester> semesters, Guid userId, Guid semesterId, TimeProvider time)
    {
        var semester = semesters.FirstOrDefault(s => s.SemesterId == semesterId);
        if (semester is null)
        {
            semester = new StudentSemester(userId, semesterId, time.GetUtcNow());
            db.StudentSemesters.Add(semester);
        }

        return semester;
    }

    /// <summary>The student has answered the semester's subjects step, with subjects chosen or with none (<c>chooseSubjects</c> is false from
    /// then on). Choosing one answers it too. 404 for an unknown semester.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> AnswerSubjects(Guid semesterId, ClaimsPrincipal principal, CampusPulseDbContext db,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (await UserAsync(db, principal, cancellationToken) is not { } user)
        {
            return MeEndpoint.NoAccount();
        }

        if (!await db.Semesters.AnyAsync(s => s.Id == semesterId, cancellationToken))
        {
            return NoSemester();
        }

        await SubjectsAnsweredAsync(db, user.Id, semesterId, time, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>One statement, so that two requests at once, or an account deleted meanwhile, are no conflict.</summary>
    private static Task SubjectsAnsweredAsync(CampusPulseDbContext db, Guid userId, Guid semesterId, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_semesters (user_id, semester_id, subjects_answered_at, updated_at)
            SELECT u.id, {semesterId}, {now}, {now} FROM users u WHERE u.id = {userId} FOR KEY SHARE
            ON CONFLICT (user_id, semester_id) DO UPDATE SET subjects_answered_at = COALESCE(student_semesters.subjects_answered_at, excluded.subjects_answered_at)
            """, cancellationToken);
    }

    internal static async Task<Results<Ok<IReadOnlyList<StudentSubjectResponse>>, ProblemHttpResult>> GetSubjects(
        ClaimsPrincipal principal, CampusPulseDbContext db, TimetableCache cache, TimeProvider time, CancellationToken cancellationToken)
    {
        if (await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken) is not { } student)
        {
            return MeEndpoint.NoAccount();
        }

        var timetable = await cache.GetAsync(t => student.Subjects.All(p => t.Subject(p.SubjectId) is not null), idsFromDatabase: true, cancellationToken);
        var current = timetable.CurrentSemester(Today(time))?.Id;
        IReadOnlyList<StudentSubjectResponse> body = [.. student.Subjects
            .Select(p => (Pick: p, Subject: timetable.Subject(p.SubjectId)))
            .Where(x => x.Subject is not null)
            .OrderBy(x => x.Subject!.Name, StringComparer.InvariantCulture)
            .Select(x => new StudentSubjectResponse(x.Subject!.Id, x.Subject.Name, x.Subject.ShortName,
                CampusVirtual.CourseUrl(x.Subject.CampusVirtualCourseId), x.Subject.Choice, x.Pick.OfferedSlotId, x.Subject.RetiredAt is not null,
                x.Subject.SemesterId != current, timetable.NeedsAnotherTime(x.Pick, Today(time))))];
        return TypedResults.Ok(body);
    }

    /// <summary>
    /// Takes an optional subject, or picks a time for a pick-a-time one: <c>offeredSlotId</c> is one of its
    /// offered slots (GET /timetable/groups/{id}/choices), or null for "taking it, no time picked yet".
    /// 404 for an unknown subject; 400 for a subject with nothing to choose or an offer of another subject.
    /// Checked in the database, not the cache: a write goes by what is stored now.
    /// </summary>
    internal static async Task<Results<Ok<StudentSubjectResponse>, ProblemHttpResult>> PickSubject(Guid subjectId,
        PickSubjectRequest request, ClaimsPrincipal principal, CampusPulseDbContext db, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await UserAsync(db, principal, cancellationToken) is not { } user)
        {
            return MeEndpoint.NoAccount();
        }

        var subject = await db.Subjects.AsNoTracking().SingleOrDefaultAsync(s => s.Id == subjectId, cancellationToken);
        if (subject is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such subject");
        }

        if (subject.RetiredAt is not null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "No longer offered",
                detail: "The latest timetable doesn't have this subject any more.");
        }

        if (subject.Choice == SubjectChoice.Fixed)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Nothing to choose",
                detail: "Everyone in its groups has this subject at the times on the timetable.");
        }

        if (request.OfferedSlotId is { } offerId && !await db.OfferedSlots.AnyAsync(o => o.Id == offerId && o.SubjectId == subjectId, cancellationToken))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not an offer of this subject",
                detail: "offeredSlotId must be one of this subject's offers (GET /timetable/groups/{id}/choices).");
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var pick = await db.StudentSubjects.SingleOrDefaultAsync(s => s.UserId == user.Id && s.SubjectId == subjectId, cancellationToken);
                if (pick is null)
                {
                    pick = new StudentSubject(user.Id, subjectId, time.GetUtcNow());
                    db.StudentSubjects.Add(pick);
                }

                pick.Pick(request.OfferedSlotId, time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await SubjectsAnsweredAsync(db, user.Id, subject.SemesterId, time, cancellationToken);
                return TypedResults.Ok(new StudentSubjectResponse(subject.Id, subject.Name, subject.ShortName,
                    CampusVirtual.CourseUrl(subject.CampusVirtualCourseId), subject.Choice, pick.OfferedSlotId, NoLongerOffered: false));
            }
            catch (DbUpdateException e) when (attempt == 1 && IsRace(e))
            {
                db.ChangeTracker.Clear();
                if (await UserAsync(db, principal, cancellationToken) is null)
                {
                    return MeEndpoint.NoAccount();
                }
            }
        }
    }

    /// <summary>Drops an optional subject (or a pick): 204, also when there was nothing to drop.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> DropSubject(Guid subjectId, ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (await UserAsync(db, principal, cancellationToken) is not { } user)
        {
            return MeEndpoint.NoAccount();
        }

        if (await db.Subjects.Where(s => s.Id == subjectId && db.StudentSubjects.Any(c => c.UserId == user.Id && c.SubjectId == subjectId))
            .Select(s => (Guid?)s.SemesterId).SingleOrDefaultAsync(cancellationToken) is { } semesterId)
        {
            await SubjectsAnsweredAsync(db, user.Id, semesterId, time, cancellationToken); // taking none is an answer too
        }

        await db.StudentSubjects.Where(s => s.UserId == user.Id && s.SubjectId == subjectId).ExecuteDeleteAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The signed-in student's classes: their group's, minus optional subjects they didn't choose, plus the
    /// offered slots they picked. Without a group (none picked yet, or it disappeared in a re-import) only
    /// the picks. One query (the student's own choices); the rest is the cached timetable.
    /// </summary>
    internal static async Task<Results<Ok<TimetableResponse>, ProblemHttpResult>> GetMyTimetable(DateOnly? from, DateOnly? to,
        ClaimsPrincipal principal, CampusPulseDbContext db, TimetableCache cache, TimeProvider time, CancellationToken cancellationToken)
    {
        if (Range(from, to, time) is not { } range)
        {
            return BadRange();
        }

        var (first, last) = range;

        if (await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken) is not { } student)
        {
            return MeEndpoint.NoAccount();
        }

        var timetable = await cache.GetAsync(t => student.GroupIds.All(id => t.Group(id) is not null)
            && student.Subjects.All(s => s.OfferedSlotId is not { } offerId || t.HasOffer(offerId)), idsFromDatabase: true, cancellationToken);
        var classes = timetable.ForStudent(student, first, last);
        // The group and its year's notes: of the semester these days are in (outside teaching weeks, of the one that is current then).
        var day = timetable.SemesterOn(last) is null ? first : last;
        return TypedResults.Ok(TimetableResponseOf(timetable, timetable.GroupOn(student, day)?.Id, first, last, classes) with
        {
            PickGroupAgain = timetable.NeedsAnotherGroup(student, first, last, Today(time)),
            ChooseSubjects = timetable.NeedsSubjects(student, first, last, Today(time)),
            PickTimeAgain = [.. timetable.TimesToPickAgain(student, first, last, Today(time)).Select(s => new SubjectToPick(s.Id, s.Name, s.ShortName))],
            SemesterId = timetable.CurrentSemester(day)?.Id,
        });
    }

    internal static async Task<Ok<IReadOnlyList<RoomResponse>>> GetRooms(TimetableCache cache, CancellationToken cancellationToken) =>
        TypedResults.Ok((await cache.GetAsync(cancellationToken)).Rooms);

    /// <summary>Everything in a room on a date (default today): grid slots and offered slots.</summary>
    internal static async Task<Results<Ok<RoomTimetableResponse>, ProblemHttpResult>> GetRoomTimetable(string code, DateOnly? date,
        TimetableCache cache, TimeProvider time, CancellationToken cancellationToken)
    {
        var day = date ?? Today(time);
        if (day < Earliest || day > Latest)
        {
            return BadRange();
        }

        var normalized = Import.CellText.NormalizeRoom(code);
        var timetable = await cache.GetAsync(t => t.Room(normalized) is not null, idsFromDatabase: false, cancellationToken);
        if (timetable.Room(normalized) is not { } room)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such room");
        }

        var (week, occurrences) = timetable.RoomDay(room, day);
        return TypedResults.Ok(new RoomTimetableResponse(day, week, RoomResponse.Of(room), occurrences));
    }

    /// <summary>The body of a timetable: the classes, the group, and the notes of the group's year.</summary>
    private static TimetableResponse TimetableResponseOf(TimetableSnapshot timetable, Guid? groupId, DateOnly from, DateOnly to,
        IReadOnlyList<OccurrenceResponse> occurrences) =>
        new(from, to, timetable.GroupResponse(groupId), occurrences, timetable.Notes(groupId), ImportedAt: timetable.ImportedAt(groupId));


    private static Task<User?> UserAsync(CampusPulseDbContext db, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        MeEndpoint.FindUserAsync(db, principal, cancellationToken);

    /// <summary>A unique-index collision (two first writes at once) or a missing row (the account was
    /// deleted between the read and the write).</summary>
    private static bool IsRace(DbUpdateException e) =>
        e is DbUpdateConcurrencyException
        || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation };

    private static readonly DateOnly Earliest = new(2000, 1, 1);
    private static readonly DateOnly Latest = new(2100, 12, 31);

    /// <summary>from..to, both defaulting to today (Romania), at most <see cref="MaxRangeDays"/> days, within
    /// 2000-2100.</summary>
    private static (DateOnly From, DateOnly To)? Range(DateOnly? from, DateOnly? to, TimeProvider time)
    {
        var first = from ?? to ?? Today(time);
        var last = to ?? first;
        return first >= Earliest && last <= Latest && last >= first && last.DayNumber - first.DayNumber < MaxRangeDays
            ? (first, last)
            : null;
    }

    internal static DateOnly Today(TimeProvider time) => RomanianTime.Today(time);

    private static ProblemHttpResult BadRange() => TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad date range",
        detail: $"from must not be after to, the range is at most {MaxRangeDays} days, and both are in 2000-2100 (dates as yyyy-MM-dd).");

    private static ProblemHttpResult NoGroup() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such study group");

    private static ProblemHttpResult NoSemester() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such semester");

    private static ProblemHttpResult NoTimetable() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No timetable", detail: "No semester has been imported yet.");
}
