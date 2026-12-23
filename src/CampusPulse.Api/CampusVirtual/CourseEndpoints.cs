using System.Buffers;
using System.Security.Claims;
using System.Text.RegularExpressions;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Timetable;
using CampusPulse.Api.Users;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Courses through the API (CampusPulse-ro/api#86): the courses list, a course's header and staff, its contents, re-tags
/// and visits, its grades, any activity, search, history, and the file proxy. Errors as the other Campus Virtual endpoints
/// (<see cref="CampusVirtualEndpoints"/>), plus 410 <c>campus-virtual-no-access</c> for a course Campus Virtual no longer
/// gives (<c>historyAvailable</c>: CampusPulse kept it).
/// </summary>
public static partial class CourseEndpoints
{
    public static IEndpointRouteBuilder MapCampusVirtualCourses(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("/courses", List).WithName("GetCampusVirtualCourses").WithHttpCaching(HttpCacheScope.PerStudent).WithCourseReads();
        cv.MapGet("/courses/{courseId:long}", Course).WithName("GetCampusVirtualCourse").WithHttpCaching(HttpCacheScope.PerStudent)
            .WithCourseReads();
        cv.MapGet("/courses/{courseId:long}/contents", Contents).WithName("GetCampusVirtualCourseContents")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithCourseReads();
        cv.MapGet("/courses/{courseId:long}/grades", CourseGrades).WithName("GetCampusVirtualCourseGrades")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithCourseReads();
        cv.MapGet("/activities/{cmid:long}", Activity).WithName("GetCampusVirtualActivity").WithHttpCaching(HttpCacheScope.PerStudent)
            .WithCourseReads();

        cv.MapPut("/courses/{courseId:long}/section-parts", Retag).WithName("SetCampusVirtualSectionParts")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable).Produces(StatusCodes.Status401Unauthorized);
        cv.MapPost("/courses/{courseId:long}/visits", Visit).WithName("RecordCampusVirtualCourseVisit")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        cv.MapGet("/search", Search).WithName("SearchCampusVirtual").WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        cv.MapGet("/history", History).WithName("GetCampusVirtualHistory").WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        cv.MapGet("/history/{courseId:long}", Kept).WithName("GetCampusVirtualKeptCourse").WithHttpCaching(HttpCacheScope.PerStudent)
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        cv.MapDelete("/history/{courseId:long}", ForgetCourse).WithName("DeleteCampusVirtualKeptCourse")
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);
        cv.MapDelete("/history", ForgetAll).WithName("DeleteCampusVirtualHistory")
            .ProducesProblem(StatusCodes.Status404NotFound).Produces(StatusCodes.Status401Unauthorized);

        // Files have their own bucket: a viewer reads a PDF or a video in many ranges. Making links calls nothing on Campus
        // Virtual, so it takes from that bucket too, not from CampusVirtual's.
        app.MapGet("/me/campus-virtual/files/{fileId:guid}", File).RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy)
            .WithTags("CampusVirtual").WithName("GetCampusVirtualFile").WithFileResponses()
            .Produces(StatusCodes.Status401Unauthorized);
        app.MapPost("/me/campus-virtual/files/{fileId:guid}/link", Link).RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy).WithTags("CampusVirtual").WithName("CreateCampusVirtualFileLink")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);
        app.MapPost("/me/campus-virtual/files/links", Links).RequireAuthorization()
            .RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy).WithTags("CampusVirtual").WithName("CreateCampusVirtualFileLinks")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);
        // No bearer: the link's signature says whose file it is. The rate limiter counts it as that student's when the
        // signature holds (RateLimitSetup.ClientKey), else per client address.
        app.MapGet("/campus-virtual/files/{fileId:guid}", LinkedFile).AllowAnonymous()
            .RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy).WithTags("CampusVirtual").WithName("GetCampusVirtualLinkedFile")
            .WithFileResponses().ProducesProblem(StatusCodes.Status403Forbidden);
        return app;
    }

    private static RouteHandlerBuilder WithFileResponses(this RouteHandlerBuilder builder) => builder
        .WithMetadata(new CampusVirtualDownloadMetadata(), new RequestTimeoutAttribute(CampusVirtualSetup.DownloadTimeoutPolicy))
        .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
        .Produces(StatusCodes.Status206PartialContent, contentType: "application/octet-stream")
        .Produces(StatusCodes.Status304NotModified)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static RouteHandlerBuilder WithCourseReads(this RouteHandlerBuilder builder) => builder
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblemWith(StatusCodes.Status410Gone, OpenApiProblems.CampusVirtualNoAccessProblem)
        .ProducesProblemWith(StatusCodes.Status502BadGateway, OpenApiProblems.CampusVirtualErrorProblem)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .Produces(StatusCodes.Status401Unauthorized);

    /// <summary>The courses list, grouped as the app shows it: the student's year (this semester, the next, an earlier one),
    /// other years they are in (nearest first), faculty and administration courses, and past years CampusPulse kept. The
    /// student's year comes from their profile's cohort code, checked against their courses; within a group, the courses
    /// of their timetable come first, in the order of their next classes. <paramref name="fresh"/> false, for a screen that opens: with the
    /// student's courses as read in the last ten minutes, which is much faster; the deadlines are always read. Without it, or true (pull to
    /// refresh): everything read again, so a new enrolment shows at once.</summary>
    internal static async Task<Results<Ok<CampusVirtualCourseList>, ProblemHttpResult>> List(bool? fresh, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualCourses courses, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var choices = await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken);
        return await CampusVirtualEndpoints.UseAsync<CampusVirtualCourseList>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await courses.ListAsync(open, choices, fresh ?? true, cancellationToken)), cancellationToken);
    }

    /// <summary>A course's header and teaching staff, with roles from the student's timetable where one person matches
    /// unambiguously, and whether each can be messaged.</summary>
    internal static async Task<Results<Ok<CampusVirtualCourseDetail>, ProblemHttpResult>> Course(long courseId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualCourses courses,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var choices = await StudentTimetableChoices.ForCallerAsync(db, principal, cancellationToken);
        return await CampusVirtualEndpoints.UseAsync<CampusVirtualCourseDetail>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await courses.DetailAsync(open, courseId, choices, cancellationToken)), cancellationToken);
    }

    /// <summary>A course's sections and items, grouped into the course and lab parts where the section names allow it
    /// (<see cref="CourseContents"/>). Kept by CampusPulse for search, "new since your last visit" and history.</summary>
    internal static Task<Results<Ok<CampusVirtualContents>, ProblemHttpResult>> Contents(long courseId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualCourses courses,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualContents>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await courses.ContentsAsync(open, courseId, cancellationToken)), cancellationToken);

    /// <summary>The student's grades in a course, by category. <c>available: false</c> for a course that shows none.</summary>
    internal static Task<Results<Ok<CampusVirtualGrades>, ProblemHttpResult>> CourseGrades(long courseId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualCourses courses,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualGrades>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await courses.GradesAsync(open, courseId, cancellationToken)), cancellationToken);

    /// <summary>Any activity by its course module id: what every kind has, and what the API can show of its own (a page,
    /// files, a link, a label). 404 when the student doesn't have it.</summary>
    internal static Task<Results<Ok<CampusVirtualActivity>, ProblemHttpResult>> Activity(long cmid, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualCourses courses,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualActivity>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await courses.ActivityAsync(open, cmid, cancellationToken)), cancellationToken);

    /// <summary>Saves the student's re-tags of a course's sections (section id → part; <c>info</c> isn't one: section 0
    /// always is), replacing the earlier ones; an empty map resets them. Stored on CampusPulse only: nothing goes to Campus
    /// Virtual. 400 for a section id that isn't a number, or more than 200.</summary>
    internal static async Task<Results<Ok<CampusVirtualSectionParts>, ProblemHttpResult>> Retag(long courseId, CampusVirtualSectionParts request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualCourses courses,
        CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        if (request.Parts.Count > 200 || request.Parts.Any(p => !SectionId().IsMatch(p.Key) || p.Value == CampusVirtualPart.Info))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a re-tag",
                detail: "Section ids are numbers, parts are course, lab, seminar, project, exam or other, and at most 200.");
        }

        return TypedResults.Ok(await courses.RetagAsync(userId, courseId, request.Parts, cancellationToken));
    }

    [GeneratedRegex("^[0-9]{1,18}$")]
    private static partial Regex SectionId();

    /// <summary>Records that the student left the course page now: from here, items added or changed are "new". Nothing
    /// goes to Campus Virtual.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Visit(long courseId, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualCourses courses, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        await courses.VisitAsync(userId, courseId, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Searches the names CampusPulse kept of the student's courses (courses, sections, activities, files) and
    /// labels' text, in one course with <paramref name="course"/>: every word typed must start a word there, diacritics and
    /// case ignored ("masurari" finds "Măsurări"). No call to Campus Virtual; a course is searchable once its page was
    /// opened. 400 without at least two letters.</summary>
    internal static async Task<Results<Ok<CampusVirtualSearchResults>, ProblemHttpResult>> Search(string q, long? course, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualCourses courses, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        var query = q.Trim();
        if (query.Length is < 2 or > 100)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a search", detail: "Search with 2 to 100 characters.");
        }

        return TypedResults.Ok(await courses.SearchAsync(userId, query, course, cancellationToken));
    }

    /// <summary>The courses CampusPulse kept after Campus Virtual stopped giving access, by academic year.</summary>
    internal static async Task<Results<Ok<CampusVirtualHistory>, ProblemHttpResult>> History(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualCourses courses, CancellationToken cancellationToken) =>
        await Caller.IdAsync(db, principal, cancellationToken) is { } userId
            ? TypedResults.Ok(await courses.HistoryAsync(userId, cancellationToken))
            : MeEndpoint.NoAccount();

    /// <summary>What CampusPulse kept of a course: its structure and the student's grades, read-only. 404 when it kept
    /// nothing.</summary>
    internal static async Task<Results<Ok<CampusVirtualKeptCourseDetail>, ProblemHttpResult>> Kept(long courseId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualCourses courses, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        return await courses.KeptAsync(userId, courseId, cancellationToken) is { } kept ? TypedResults.Ok(kept) : CampusVirtualProblems.NotFound();
    }

    /// <summary>Deletes what CampusPulse kept of a course: 204, also when it kept nothing.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> ForgetCourse(long courseId, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualCourses courses, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await courses.ForgetAsync(userId, courseId, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Deletes everything CampusPulse kept of past courses: 204.</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> ForgetAll(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualCourses courses, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        await courses.ForgetAsync(userId, null, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// A Campus Virtual file the student's own listings named, streamed from Campus Virtual with their token (never in a
    /// logged URL): <c>Range</c> and <c>If-None-Match</c> passed through (206, 304), <c>ETag</c>, <c>Last-Modified</c>,
    /// <c>Content-Range</c> back; <c>?download=true</c> as an attachment. The name comes from Campus Virtual's listing
    /// (its own header mangles diacritics). 404 for a file id the student wasn't given or that Campus Virtual no longer
    /// has. <c>private, no-store</c>, like the student's other data; a client that keeps its own copy asks with
    /// <c>If-None-Match</c> (a 304 when it hasn't changed).
    /// </summary>
    internal static async Task<IResult> File(Guid fileId, bool? download, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualFiles files, MoodleClient moodle,
        CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        var file = await files.FindAsync(userId, fileId, cancellationToken);
        return file is null ? CampusVirtualProblems.NotFound() : await ServeAsync(file, download == true, http, connections, moodle, cancellationToken);
    }

    /// <summary>A link to one of the student's files that works without a bearer for <c>CampusVirtual__FileLinkMinutes</c>
    /// (<see cref="CampusVirtualFileLinks"/>), for where a page can't attach a token: <c>&lt;img&gt;</c>, <c>&lt;video&gt;</c>,
    /// a download link (add <c>&amp;download=true</c>), pdf.js. 404 for a file id the student wasn't given.</summary>
    internal static async Task<Results<Ok<CampusVirtualFileLink>, ProblemHttpResult>> Link(Guid fileId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualFiles files, CampusVirtualFileLinks links,
        CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        return await files.FindAsync(userId, fileId, cancellationToken) is null
            ? CampusVirtualProblems.NotFound()
            : TypedResults.Ok(links.Create(userId, fileId));
    }

    /// <summary>Links for many files at once (a page with images, a folder): as <c>POST …/files/{fileId}/link</c> for each,
    /// in one request. An id the student wasn't given is left out. 400 for no ids or more than 100.</summary>
    internal static async Task<Results<Ok<CampusVirtualFileLinkList>, ProblemHttpResult>> Links(CampusVirtualFileLinksRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualFiles files,
        CampusVirtualFileLinks links, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        if (request.FileIds is not { Count: > 0 and <= CampusVirtualFileLinks.MaxBatch })
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a list of files",
                detail: $"fileIds lists 1 to {CampusVirtualFileLinks.MaxBatch} file ids.");
        }

        var ids = request.FileIds.Distinct().ToList();
        var own = await files.OwnAsync(userId, ids, cancellationToken);
        return TypedResults.Ok(new CampusVirtualFileLinkList([.. ids.Where(own.Contains).Select(id => links.Create(userId, id))]));
    }

    /// <summary>
    /// A file through a link from <c>POST /me/campus-virtual/files/{fileId}/link</c>: no bearer; served as
    /// <c>GET /me/campus-virtual/files/{fileId}</c> serves it, with the same student's connection. The signature is checked
    /// first, without the database. 404 for a link this server didn't sign (or an altered one), 403
    /// <c>campus-virtual-link-expired</c> for one past its expiry.
    /// </summary>
    internal static async Task<IResult> LinkedFile(Guid fileId, string? user, string? exp, string? sig, bool? download, HttpContext http,
        CampusVirtualConfiguration configuration, CampusVirtualFileLinks links, CampusVirtualConnections connections, CampusVirtualFiles files,
        MoodleClient moodle, CancellationToken cancellationToken)
    {
        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        switch (links.Check(fileId, user, exp, sig, out var userId))
        {
            case CampusVirtualLinkCheck.Expired:
                return CampusVirtualProblems.LinkExpired();
            case CampusVirtualLinkCheck.Invalid:
                return CampusVirtualProblems.NotFound();
        }

        var file = await files.FindAsync(userId, fileId, cancellationToken);
        return file is null ? CampusVirtualProblems.NotFound() : await ServeAsync(file, download == true, http, connections, moodle, cancellationToken);
    }

    /// <summary>Streams one of a student's files from Campus Virtual with that student's token.</summary>
    private static async Task<IResult> ServeAsync(CampusVirtualFile file, bool download, HttpContext http, CampusVirtualConnections connections,
        MoodleClient moodle, CancellationToken cancellationToken)
    {
        var userId = file.UserId;
        var (connection, status) = await connections.OpenAsync(userId, cancellationToken);
        if (connection is not { } open)
        {
            return status == CampusVirtualConnectionStatus.Reconnect ? CampusVirtualProblems.Reconnect() : CampusVirtualProblems.NotConnected();
        }

        var range = http.Request.Headers.Range.ToString();
        var ifNoneMatch = http.Request.Headers.IfNoneMatch.ToString();
        HttpResponseMessage answer;
        try
        {
            answer = await moodle.GetFileAsync(open.Session, file.Url, RangePattern().IsMatch(range) ? range : null,
                ifNoneMatch.Length is > 0 and <= 200 ? ifNoneMatch : null, cancellationToken);
        }
        catch (MoodleTokenRefusedException)
        {
            await connections.RefuseAsync(userId, open.Row.Nonce!, CancellationToken.None);
            return CampusVirtualProblems.Reconnect();
        }
        catch (MoodleUnavailableException)
        {
            return CampusVirtualProblems.Unavailable();
        }
        catch (MoodleErrorException e) when (e.ErrorCode == "filenotfound")
        {
            return CampusVirtualProblems.NotFound();
        }
        catch (MoodleErrorException e)
        {
            return CampusVirtualProblems.Error(e);
        }

        return new FileProxyResult(answer, file, download, TimeSpan.FromSeconds(
            http.RequestServices.GetRequiredService<IOptions<CampusVirtualOptions>>().Value.DownloadIdleSeconds));
    }

    [GeneratedRegex(@"^bytes=\d*-\d*(?:,\s*\d*-\d*){0,9}$")]
    private static partial Regex RangePattern();

    /// <summary>Copies Campus Virtual's answer to the client: status, the headers that matter, and the body.</summary>
    private sealed class FileProxyResult(HttpResponseMessage answer, CampusVirtualFile file, bool download, TimeSpan idle) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            using (answer)
            {
                var response = http.Response;
                response.StatusCode = (int)answer.StatusCode;
                foreach (var header in new[] { HeaderNames.ETag, HeaderNames.AcceptRanges })
                {
                    if (answer.Headers.TryGetValues(header, out var values))
                    {
                        response.Headers[header] = values.ToArray();
                    }
                }

                var content = answer.Content.Headers;
                if (content.LastModified is { } lastModified)
                {
                    response.Headers.LastModified = lastModified.ToString("R");
                }

                if (content.ContentRange is { } contentRange)
                {
                    response.Headers.ContentRange = contentRange.ToString();
                }

                // The student's own data: never in a browser's HTTP cache, which a page can't clear at sign-out (a shared lab PC).
                // A client keeps its own copies (the web app in Cache Storage, cleared at sign-out) and asks with the ETag.
                response.Headers.CacheControl = "private, no-store";
                if (answer.StatusCode == System.Net.HttpStatusCode.NotModified)
                {
                    return;
                }

                var (type, inline) = FileAnswers.For(content.ContentType?.MediaType, file.MimeType, download);
                response.ContentType = type;
                if (type == FileAnswers.Pdf)
                {
                    response.Headers.ContentSecurityPolicy = SecurityHeaders.PdfContentSecurityPolicy;
                }

                if (content.ContentLength is { } length)
                {
                    response.ContentLength = length;
                }

                var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
                disposition.SetHttpFileName(System.IO.Path.GetFileName(file.FileName));
                response.Headers.ContentDisposition = disposition.ToString();
                await using var body = await answer.Content.ReadAsStreamAsync(http.RequestAborted);
                await CopyAsync(body, http);
            }
        }

        /// <summary>Copies the file while it moves: past <c>idle</c> without a byte from Campus Virtual, or without the client
        /// taking one, the connection is cut (the client sees a broken download and may ask for the rest by range), so a
        /// stopped download doesn't hold its place for the whole time a large one may take.</summary>
        private async Task CopyAsync(Stream body, HttpContext http)
        {
            using var still = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                while (true)
                {
                    still.CancelAfter(idle);
                    var read = await body.ReadAsync(buffer, still.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), still.Token);
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException
                || (e is OperationCanceledException && !http.RequestAborted.IsCancellationRequested))
            {
                http.Abort(); // the headers are out: only a cut connection says the file isn't whole
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
