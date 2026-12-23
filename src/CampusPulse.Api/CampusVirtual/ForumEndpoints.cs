using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Forums and announcements through the API (CampusPulse-ro/api#86; <see cref="CampusVirtualForums"/>). Errors as the
/// other Campus Virtual endpoints (<see cref="CampusVirtualEndpoints.UseAsync"/>); 404 for a forum, discussion or post
/// the student can't see.
/// </summary>
public static class ForumEndpoints
{
    public const int MaxPage = 500;

    public static IEndpointRouteBuilder MapCampusVirtualForums(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("/forums/{cmid:long}", Forum).WithName("GetCampusVirtualForum").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet("/forums/{cmid:long}/discussions", Discussions).WithName("GetCampusVirtualForumDiscussions")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/forums/{cmid:long}/discussions", ForumPosting.StartAsync).WithName("StartCampusVirtualDiscussion")
            .WithMetadata(ForumPostForm.Metadata).Produces<CampusVirtualDiscussion>().WithWrites()
            .WithRequestTimeout(CampusVirtualSetup.UploadTimeoutPolicy);
        cv.MapGet("/discussions/{discussionId:long}", Discussion).WithName("GetCampusVirtualDiscussion")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/posts/{postId:long}/replies", ForumPosting.ReplyAsync).WithName("ReplyToCampusVirtualPost")
            .WithMetadata(ForumPostForm.Metadata).Produces<CampusVirtualDiscussion>().WithWrites()
            .WithRequestTimeout(CampusVirtualSetup.UploadTimeoutPolicy);
        cv.MapPatch("/posts/{postId:long}", EditPost).WithName("EditCampusVirtualPost").WithWrites();
        cv.MapDelete("/posts/{postId:long}", DeletePost).WithName("DeleteCampusVirtualPost").WithWrites();

        cv.MapGet("/announcements", Announcements).WithName("GetCampusVirtualAnnouncements").WithHttpCaching(HttpCacheScope.PerStudent)
            .WithReads();
        cv.MapPost("/announcements/read", MarkAnnouncementsRead).WithName("MarkCampusVirtualAnnouncementsRead").WithReads();
        return app;
    }

    /// <summary>A forum: kind, intro, what the student may do there now, attachment limits, dates, groups.</summary>
    internal static Task<Results<Ok<CampusVirtualForum>, ProblemHttpResult>> Forum(long cmid, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualForum>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await forums.ForumInfoAsync(open, cmid, cancellationToken)), cancellationToken);

    /// <summary>A page of a forum's discussions (20, from <c>page</c> 0), pinned first, then by the latest post.</summary>
    internal static Task<Results<Ok<CampusVirtualDiscussionPage>, ProblemHttpResult>> Discussions(long cmid, int? page, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (page is < 0 or > MaxPage)
        {
            return Task.FromResult<Results<Ok<CampusVirtualDiscussionPage>, ProblemHttpResult>>(TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Not a page", detail: $"page is 0 to {MaxPage}."));
        }

        return CampusVirtualEndpoints.UseAsync<CampusVirtualDiscussionPage>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await forums.DiscussionsAsync(open, cmid, page ?? 0, cancellationToken)), cancellationToken);
    }

    /// <summary>A discussion with its posts, oldest first. Opening it marks it read: on Campus Virtual when Moodle tracks
    /// the forum's read posts for the student (Moodle does it as it answers), and in CampusPulse. The posts' <c>isNew</c>
    /// is what it was before.</summary>
    internal static Task<Results<Ok<CampusVirtualDiscussion>, ProblemHttpResult>> Discussion(long discussionId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualDiscussion>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await forums.DiscussionAsync(open, discussionId, cancellationToken)), cancellationToken);

    /// <summary>Edits the student's own post while Moodle allows it (the post's <c>edit</c> capability, read afresh: 409
    /// <c>campus-virtual-not-allowed</c> after the editing time). Answers the discussion read again.</summary>
    internal static Task<Results<Ok<CampusVirtualDiscussion>, ProblemHttpResult>> EditPost(long postId, CampusVirtualPostEdit request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualForums forums, MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualDiscussion>(principal, db, configuration, connections, loggers, async open =>
        {
            var post = await forums.PostAsync(open, postId, cancellationToken);
            if (MoodleJson.Bool(MoodleJson.Object(post, "capabilities") ?? default, "edit") != true)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            var problems = new List<CampusVirtualInputProblem>();
            var subject = request.Subject?.Trim() ?? MoodleText.Formatted(MoodleJson.String(post, "subject") ?? "");
            if (subject.Length is 0 or > Forums.MaxSubjectChars)
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Subject, Max: Forums.MaxSubjectChars));
            }

            var message = (request.Message ?? "").Length <= SubmissionForm.MaxTextChars ? Forums.MessageHtml(request.Message ?? "") : "";
            if (message.Length == 0)
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty));
            }

            if (problems.Count > 0)
            {
                return CampusVirtualProblems.InvalidInput(problems);
            }

            await moodle.WriteAsync(open.Session, MoodleFunctions.UpdatePost, new MoodleParams().Add("postid", postId).Add("subject", subject)
                .Add("message", message), cancellationToken);
            return TypedResults.Ok(await forums.DiscussionAsync(open, MoodleJson.Number(post, "discussionid") ?? 0, cancellationToken));
        }, cancellationToken);

    /// <summary>Deletes the student's own post while Moodle allows it (its <c>delete</c> capability, read afresh; clients
    /// confirm). A discussion's first post takes the discussion with it: <c>discussionDeleted</c>.</summary>
    internal static Task<Results<Ok<CampusVirtualPostDeleted>, ProblemHttpResult>> DeletePost(long postId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums,
        MoodleClient moodle, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualPostDeleted>(principal, db, configuration, connections, loggers, async open =>
        {
            var post = await forums.PostAsync(open, postId, cancellationToken);
            if (MoodleJson.Bool(MoodleJson.Object(post, "capabilities") ?? default, "delete") != true)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            await moodle.WriteAsync(open.Session, MoodleFunctions.DeletePost, new MoodleParams().Add("postid", postId), cancellationToken);
            return MoodleJson.Bool(post, "hasparent") == true && MoodleJson.Number(post, "discussionid") is { } discussionId
                ? TypedResults.Ok(new CampusVirtualPostDeleted(false, await forums.DiscussionAsync(open, discussionId, cancellationToken)))
                : TypedResults.Ok(new CampusVirtualPostDeleted(true, null));
        }, cancellationToken);

    /// <summary>The announcements (news forums) of the student's courses, or of <c>course</c>, newest first. <paramref name="fresh"/> false,
    /// for a screen that opens: as last read, by the poller too (<c>asOf</c>), which is much faster. Without it, or true (pull to refresh):
    /// read now.</summary>
    internal static Task<Results<Ok<CampusVirtualAnnouncements>, ProblemHttpResult>> Announcements(long? course, bool? fresh, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualAnnouncements>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await forums.AnnouncementsAsync(open, course, fresh ?? true, cancellationToken)), cancellationToken);

    /// <summary>"Mark all as read": every announcement of the feed (or of <c>course</c>), in CampusPulse and, where Moodle
    /// tracks the forum, on Campus Virtual. Answers the feed with nothing new.</summary>
    internal static Task<Results<Ok<CampusVirtualAnnouncements>, ProblemHttpResult>> MarkAnnouncementsRead(long? course, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualForums forums,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualAnnouncements>(principal, db, configuration, connections, loggers,
            async open => TypedResults.Ok(await forums.MarkAnnouncementsReadAsync(open, course, cancellationToken)), cancellationToken);
}
