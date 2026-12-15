using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The students' assignment extensions, remembered from their own reads of each assignment (CampusPulse-ro/api#122): Moodle
/// gives an extension only in <c>mod_assign_get_submission_status</c>, never in a list (measured on the lab: not
/// <c>mod_assign_get_assignments</c>, not the calendar's action events, not the activity overview; <c>mod_assign_get_user_flags</c>
/// refuses a student), and reading that for every overdue assignment would cost a call each and log "feedback viewed" for the
/// graded ones. So the lists show what the student's last read said, with no Moodle call of their own. A remembered extension
/// whose assignment's dates have changed since is dropped.
/// </summary>
public sealed class CampusVirtualAssignmentExtensions(CampusPulseDbContext db, TimeProvider time)
{
    /// <summary>Remembers what the student's own read of <paramref name="rules"/> said: its extension, or none (removed).
    /// Never from the background: nobody looking, no read of the assignment's status.</summary>
    public async Task RecordAsync(OpenConnection open, CampusVirtualAssignment rules, DateTimeOffset? extensionDue, CancellationToken cancellationToken)
    {
        if (open.Session.Background)
        {
            return;
        }

        var userId = open.Session.UserId;
        var row = await db.CampusVirtualAssignmentExtensions.FirstOrDefaultAsync(e => e.UserId == userId && e.AssignmentId == rules.Id,
            cancellationToken);
        if (extensionDue is not { } due)
        {
            if (row is null)
            {
                return;
            }

            db.CampusVirtualAssignmentExtensions.Remove(row);
        }
        else if (row is null)
        {
            row = new CampusVirtualAssignmentExtension(userId, rules.Id, rules.Cmid, rules.CourseId, due, rules.DueAt, rules.CutoffAt, time.GetUtcNow());
            db.CampusVirtualAssignmentExtensions.Add(row);
        }
        else
        {
            row.Seen(rules.Cmid, rules.CourseId, due, rules.DueAt, rules.CutoffAt, time.GetUtcNow());
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another request of the student's wrote it first (two tabs), or the connection went meanwhile: the next read
            // says it again. A read of the assignment never fails over it.
            db.Entry(row).State = EntityState.Detached;
        }
    }

    /// <summary>The assignments with the student's remembered extensions; one read for its assignment's old dates is
    /// dropped.</summary>
    public async Task<IReadOnlyList<CampusVirtualAssignment>> WithExtensionsAsync(Guid userId, IReadOnlyList<CampusVirtualAssignment> assignments,
        CancellationToken cancellationToken)
    {
        if (assignments.Count == 0)
        {
            return assignments;
        }

        var ids = assignments.Select(a => a.Id).ToList();
        var rows = await db.CampusVirtualAssignmentExtensions.Where(e => e.UserId == userId && ids.Contains(e.AssignmentId))
            .ToDictionaryAsync(e => e.AssignmentId, cancellationToken);
        var stale = assignments.Where(a => rows.TryGetValue(a.Id, out var row) && !row.Holds(a.DueAt, a.CutoffAt)).Select(a => a.Id).ToList();
        await DropAsync(userId, stale, cancellationToken);
        return [.. assignments.Select(a => rows.TryGetValue(a.Id, out var row) && !stale.Contains(a.Id) ? a with { ExtensionDue = row.ExtensionDue } : a)];
    }

    /// <summary>The deadlines with the student's remembered extensions on assignments' due events (by course module); one read
    /// for another due date than the event's is dropped.</summary>
    public async Task<IReadOnlyList<CampusVirtualDeadline>> WithExtensionsAsync(Guid userId, IReadOnlyList<CampusVirtualDeadline> deadlines,
        CancellationToken cancellationToken)
    {
        var cmids = deadlines.Where(IsAssignmentDue).Select(d => d.Cmid!.Value).Distinct().ToList();
        if (cmids.Count == 0)
        {
            return deadlines;
        }

        var rows = (await db.CampusVirtualAssignmentExtensions.Where(e => e.UserId == userId && cmids.Contains(e.Cmid)).ToListAsync(cancellationToken))
            .GroupBy(e => e.Cmid).ToDictionary(g => g.Key, g => g.First());
        var stale = deadlines.Where(d => IsAssignmentDue(d) && rows.TryGetValue(d.Cmid!.Value, out var row) && row.DueAt != d.DueAt)
            .Select(d => rows[d.Cmid!.Value].AssignmentId).Distinct().ToList();
        await DropAsync(userId, stale, cancellationToken);
        return
        [
            .. deadlines.Select(d => IsAssignmentDue(d) && rows.TryGetValue(d.Cmid!.Value, out var row) && !stale.Contains(row.AssignmentId)
                ? d with { ExtensionDue = row.ExtensionDue }
                : d),
        ];
    }

    private static bool IsAssignmentDue(CampusVirtualDeadline deadline) => deadline is { Module: "assign", EventType: "due", Cmid: not null };

    private async Task DropAsync(Guid userId, IReadOnlyCollection<long> assignmentIds, CancellationToken cancellationToken)
    {
        if (assignmentIds.Count > 0)
        {
            await db.CampusVirtualAssignmentExtensions.Where(e => e.UserId == userId && assignmentIds.Contains(e.AssignmentId))
                .ExecuteDeleteAsync(cancellationToken);
        }
    }
}
