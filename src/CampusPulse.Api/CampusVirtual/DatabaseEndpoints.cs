using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Body of <c>POST …/databases/{cmid}/entries</c>: the fields' values, and <see cref="Confirm"/> (the client's
/// second confirmation step: the entry is shown to the course, and CampusPulse doesn't change or delete it).</summary>
public sealed record CampusVirtualDatabaseEntryAdd(IReadOnlyList<CampusVirtualDatabaseValueInput>? Values, bool Confirm = false);

/// <summary>
/// Databases through the API (CampusPulse-ro/api#103; <see cref="CampusVirtualDatabases"/>). Errors as the other Campus
/// Virtual endpoints, plus: 409 <c>campus-virtual-not-allowed</c> (<c>reason</c>: not open, closed, not allowed,
/// needsCampusVirtual); 400 <c>campus-virtual-invalid-input</c> for values that don't fit (each with its <c>fieldId</c>); 422
/// <c>campus-virtual-write-refused</c> with Moodle's notifications when it didn't add the entry.
/// </summary>
public static class DatabaseEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualDatabases(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");
        const string Database = "/databases/{cmid:long}";
        cv.MapGet(Database, Get).WithName("GetCampusVirtualDatabase").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet(Database + "/entries", Entries).WithName("GetCampusVirtualDatabaseEntries").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost(Database + "/entries", Add).WithName("AddCampusVirtualDatabaseEntry")
            .WithMetadata(new RequestSizeLimitAttribute(QuestionnaireEndpoints.MaxAnswersBodyBytes)).WithWrites();
        return app;
    }

    /// <summary>The database: intro, fields, whether the student may add an entry now (and why not), approval, the entry
    /// counts and limits.</summary>
    internal static Task<Results<Ok<CampusVirtualDatabase>, ProblemHttpResult>> Get(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualDatabases databases, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualDatabase>(principal, db, configuration, connections, loggers, async open =>
            TypedResults.Ok(await databases.DatabaseAsync(open, await databases.FindAsync(open, cmid, cancellationToken), cancellationToken)),
            cancellationToken);

    /// <summary>A page (<c>page</c>, from 1; 20 entries each) of the entries the student may see, with their values and files.</summary>
    internal static Task<Results<Ok<CampusVirtualDatabaseEntries>, ProblemHttpResult>> Entries(long cmid, int? page, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualDatabases databases,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualDatabaseEntries>(principal, db, configuration, connections, loggers, async open =>
        {
            if (page is < 1 or > 10_000)
            {
                return CampusVirtualProblems.NotFound();
            }

            return TypedResults.Ok(await databases.EntriesAsync(open, await databases.FindAsync(open, cmid, cancellationToken), page ?? 1,
                cancellationToken));
        }, cancellationToken);

    /// <summary>Adds the student's entry (with <c>confirm</c>). Answers the entry read again.</summary>
    internal static Task<Results<Ok<CampusVirtualDatabaseEntry>, ProblemHttpResult>> Add(long cmid, CampusVirtualDatabaseEntryAdd request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualDatabases databases, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualDatabaseEntry>(principal, db, configuration, connections, loggers, async open =>
        {
            if (!request.Confirm)
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]);
            }

            return TypedResults.Ok(await databases.AddAsync(open, await databases.FindAsync(open, cmid, cancellationToken), request.Values ?? [],
                cancellationToken));
        }, cancellationToken);
}
