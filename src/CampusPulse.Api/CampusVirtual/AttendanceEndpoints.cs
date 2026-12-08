using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Body of <c>POST …/attendance/{cmid}/sessions</c>: <see cref="Confirm"/>, the client's confirmation that the student
/// opens it knowing Campus Virtual may record a status on its own (a session set to assign one on opening).</summary>
public sealed record CampusVirtualAttendanceOpen(bool Confirm = false);

/// <summary>Body of <c>POST …/attendance/{cmid}/sessions/{sessionId}</c>: the status chosen from the session's
/// <c>marking.statuses</c>, the session's password when it asks for one, and <see cref="Confirm"/> (the confirmation that
/// names the session and the status).</summary>
public sealed record CampusVirtualAttendanceMark(long StatusId, string? Password = null, bool Confirm = false);

/// <summary>
/// Attendance through the API (CampusPulse-ro/api#103; <see cref="CampusVirtualAttendance"/>). Errors as the other Campus
/// Virtual endpoints, plus: 409 <c>campus-virtual-not-allowed</c> for a session Moodle doesn't offer to mark now, 409
/// <c>campus-virtual-attendance-unsupported</c> for a page the API can't read, 400 <c>campus-virtual-invalid-input</c>
/// (<c>confirm</c>, <c>option</c>: a status the session doesn't offer, <c>password</c>), 422 <c>campus-virtual-write-refused</c>
/// when Moodle didn't record the mark.
/// </summary>
public static class AttendanceEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualAttendance(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");
        cv.MapGet("/attendance/{cmid:long}", Get).WithName("GetCampusVirtualAttendance").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/attendance/{cmid:long}/sessions", Open).WithName("OpenCampusVirtualAttendance").WithWrites();
        cv.MapPost("/attendance/{cmid:long}/sessions/{sessionId:long}", Mark).WithName("MarkCampusVirtualAttendance").WithWrites();
        return app;
    }

    /// <summary>The attendance activity and the student's attendance grade (the gradebook's), without opening it.</summary>
    internal static Task<Results<Ok<CampusVirtualAttendanceActivity>, ProblemHttpResult>> Get(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualAttendance attendance,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualAttendanceActivity>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await attendance.AttendanceAsync(open, await attendance.FindAsync(open, cmid, cancellationToken), cancellationToken)),
            cancellationToken);

    /// <summary>Opens the attendance as the official app does, with <c>confirm</c>: the sessions around now with their status
    /// and how to mark them, the summary. Campus Virtual may record a status on its own (<c>recordedWhileOpening</c>).</summary>
    internal static Task<Results<Ok<CampusVirtualAttendanceSessions>, ProblemHttpResult>> Open(long cmid, CampusVirtualAttendanceOpen request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualAttendance attendance, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualAttendanceSessions>(principal, db, configuration, connections, loggers, async open =>
            !request.Confirm
                ? CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)])
                : TypedResults.Ok(await attendance.OpenAsync(open, await attendance.FindAsync(open, cmid, cancellationToken), cancellationToken)),
            cancellationToken);

    /// <summary>Marks the student in a session (with <c>confirm</c>), when a fresh open offers it, with one of its statuses
    /// and its password when asked. Answers the attendance as Moodle shows it after.</summary>
    internal static Task<Results<Ok<CampusVirtualAttendanceSessions>, ProblemHttpResult>> Mark(long cmid, long sessionId,
        CampusVirtualAttendanceMark request, ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
        CampusVirtualConnections connections, CampusVirtualAttendance attendance, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualAttendanceSessions>(principal, db, configuration, connections, loggers, async open =>
        {
            if (!request.Confirm)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]);
            }

            if (request.StatusId <= 0 || sessionId <= 0)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Option, Name: "statusId")]);
            }

            return TypedResults.Ok(await attendance.MarkAsync(open, await attendance.FindAsync(open, cmid, cancellationToken), sessionId,
                request.StatusId, request.Password, cancellationToken));
        }, cancellationToken);
}
