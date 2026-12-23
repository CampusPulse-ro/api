using System.Security.Claims;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Timetable;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Timetable;

/// <summary>What a student's own timetable is made of: their study group, if they picked one (<see cref="StudyGroupId"/>), what they settled
/// for single semesters (a group picked ahead, the subjects step answered), and the subjects they chose (with the offered slot
/// picked, if any). Per student, so always read from the database, never cached: a change is seen by the next request.
/// <see cref="GroupPickedAt"/>: when they last picked a group.</summary>
public sealed record StudentTimetableChoices(Guid UserId, Guid? StudyGroupId, IReadOnlyList<StudentSubject> Subjects, IReadOnlyList<StudentSemester> Semesters,
    DateTimeOffset? GroupPickedAt = null)
{
    /// <summary>Every group they picked, for any semester.</summary>
    public IEnumerable<Guid> GroupIds => new[] { StudyGroupId }.Concat(Semesters.Select(s => s.StudyGroupId)).OfType<Guid>();

    /// <summary>The choices of each of <paramref name="userIds"/>, in that order (a student without settings has
    /// no group and no subjects). Three queries, however many students.</summary>
    public static async Task<IReadOnlyList<StudentTimetableChoices>> LoadAsync(CampusPulseDbContext db, IReadOnlyList<Guid> userIds,
        CancellationToken cancellationToken)
    {
        var ids = userIds.ToList();
        var settings = await db.StudentSettings.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToDictionaryAsync(s => s.UserId, cancellationToken);
        var semesters = (await db.StudentSemesters.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToListAsync(cancellationToken)).ToLookup(s => s.UserId);
        var subjects = (await db.StudentSubjects.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToListAsync(cancellationToken))
            .ToLookup(s => s.UserId);
        return [.. ids.Select(id => Of(id, settings.GetValueOrDefault(id), [.. subjects[id]], [.. semesters[id]]))];
    }

    /// <summary>The signed-in student's choices, or null when they have no account: their <c>users</c> row, group and
    /// subjects in one query (one round trip to the database).</summary>
    public static async Task<StudentTimetableChoices?> ForCallerAsync(CampusPulseDbContext db, ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var row = await Caller.Users(db, principal).AsNoTracking().AsSingleQuery() // a handful of rows of each: one round trip is worth the product
            .Select(u => new
            {
                u.Id,
                Settings = db.StudentSettings.Where(s => s.UserId == u.Id).FirstOrDefault(),
                Subjects = db.StudentSubjects.Where(s => s.UserId == u.Id).ToList(),
                Semesters = db.StudentSemesters.Where(s => s.UserId == u.Id).ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : Of(row.Id, row.Settings, row.Subjects, row.Semesters);
    }

    private static StudentTimetableChoices Of(Guid userId, StudentSettings? settings, IReadOnlyList<StudentSubject> subjects, IReadOnlyList<StudentSemester> semesters) =>
        new(userId, settings?.StudyGroupId, subjects, semesters,
            semesters.Where(s => s.StudyGroupId is not null).Select(s => (DateTimeOffset?)s.UpdatedAt).Append(settings?.UpdatedAt).Max());
}
