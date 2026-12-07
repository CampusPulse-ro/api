using System.Security.Claims;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A comment on the student's submission. <see cref="Html"/> is sanitised; <see cref="Own"/>: the student's.</summary>
public sealed record CampusVirtualComment(long Id, long? AuthorId, string AuthorName, bool Own, string Html, DateTimeOffset? CreatedAt, bool CanDelete);

/// <summary>The comments on the student's submission of an assignment, oldest first. <see cref="Available"/> false: no
/// submission to comment on yet (or comments are off).</summary>
public sealed record CampusVirtualComments(bool Available, bool CanPost, IReadOnlyList<CampusVirtualComment> Comments);

/// <summary>A new comment: plain text.</summary>
public sealed record CampusVirtualCommentRequest(string Text);

/// <summary>
/// Submission comments through the API (CampusPulse-ro/api#86): the channel with the teacher on every UPT assignment
/// (<c>assignsubmission_comments</c>, lab fixtures <c>assign/core_comment_*</c>). Sending needs no confirmation dialog in
/// the clients: the Send button names who reads it (Sebastian's chat decision, 2026-12-07); the API still checks first
/// that Moodle takes comments there (<c>canpost</c>) and, to delete one, that it is deletable by the student.
/// </summary>
public static class SubmissionComments
{
    public const int MaxChars = 10_000;
    public const int MaxPages = 20;

    private static MoodleParams Area(CampusVirtualAssignment rules, long submissionId, string prefix = "") => new MoodleParams()
        .Add(prefix + Key("contextlevel", prefix), "module").Add(prefix + Key("instanceid", prefix), rules.Cmid)
        .Add(prefix + Key("component", prefix), "assignsubmission_comments").Add(prefix + Key("area", prefix), "submission_comments")
        .Add(prefix + Key("itemid", prefix), submissionId);

    private static string Key(string name, string prefix) => prefix.Length == 0 ? name : name + "]";

    /// <summary>The submission the comments hang on. On an assignment the student never opened, Moodle's first
    /// <c>mod_assign_get_submission_status</c> answers without a submission and makes it meanwhile: the second has it
    /// (measured on the lab, 2026-12-08), so it is read again once.</summary>
    internal static async Task<SubmissionState> SubmissionAsync(MoodleClient moodle, OpenConnection open, long assignmentId,
        CancellationToken cancellationToken)
    {
        var submission = await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken);
        return submission.SubmissionId is null
            ? await CampusVirtualEndpoints.ReadSubmissionAsync(moodle, open, assignmentId, cancellationToken)
            : submission;
    }

    /// <summary>Every comment (Moodle pages them by 15), oldest first.</summary>
    public static async Task<CampusVirtualComments> ReadAsync(MoodleClient moodle, CampusVirtualFiles files, OpenConnection open,
        CampusVirtualAssignment rules, SubmissionState submission, CancellationToken cancellationToken)
    {
        if (submission.SubmissionId is not { } submissionId)
        {
            return new CampusVirtualComments(false, false, []);
        }

        var comments = new List<CampusVirtualComment>();
        var canPost = false;
        for (var page = 0; page < MaxPages; page++)
        {
            var body = await moodle.ReadAsync(open.Session, MoodleFunctions.Comments, Area(rules, submissionId).Add("page", page), cancellationToken);
            canPost = MoodleJson.Bool(body, "canpost") == true;
            var batch = MoodleJson.Array(body, "comments").Select(c => Comment(files, open, rules.CourseId, c)).OfType<CampusVirtualComment>().ToList();
            comments.AddRange(batch.Where(c => comments.All(known => known.Id != c.Id)));
            var count = MoodleJson.Number(body, "count") ?? 0;
            if (batch.Count == 0 || comments.Count >= count)
            {
                break;
            }
        }

        await files.SaveAsync(cancellationToken);
        return new CampusVirtualComments(true, canPost, [.. comments.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)]);
    }

    private static CampusVirtualComment? Comment(CampusVirtualFiles files, OpenConnection open, long courseId, System.Text.Json.JsonElement c) =>
        MoodleJson.Number(c, "id") is { } id
            ? new CampusVirtualComment(id, MoodleJson.Number(c, "userid"), MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? ""),
                MoodleJson.Number(c, "userid") == open.Row.MoodleUserId, files.CleanHtml(open.Session.UserId, courseId, MoodleJson.String(c, "content")),
                MoodleJson.Time(c, "timecreated"), MoodleJson.Bool(c, "delete") == true)
            : null;

    internal static Task<Results<Ok<CampusVirtualComments>, ProblemHttpResult>> List(long courseId, long assignmentId, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, MoodleClient moodle,
        CampusVirtualFiles files, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualComments>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await CampusVirtualEndpoints.FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return CampusVirtualEndpoints.NoAssignment();
            }

            var submission = await SubmissionAsync(moodle, open, assignmentId, cancellationToken);
            return TypedResults.Ok(await ReadAsync(moodle, files, open, rules, submission, cancellationToken));
        }, cancellationToken);

    /// <summary>Adds a comment, when a fresh read says Moodle takes one (<c>canpost</c>; 409 <c>campus-virtual-not-allowed</c>
    /// otherwise); the text is 1 to 10 000 characters (400 <c>campus-virtual-invalid-input</c>, <c>empty</c>). Answers the
    /// comments read again.</summary>
    internal static Task<Results<Ok<CampusVirtualComments>, ProblemHttpResult>> Add(long courseId, long assignmentId, CampusVirtualCommentRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, CampusVirtualFiles files, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualComments>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await CampusVirtualEndpoints.FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return CampusVirtualEndpoints.NoAssignment();
            }

            var submission = await SubmissionAsync(moodle, open, assignmentId, cancellationToken);
            var before = await ReadAsync(moodle, files, open, rules, submission, cancellationToken);
            if (!before.Available || !before.CanPost)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            var text = (request.Text ?? "").Trim();
            if (text.Length is 0 or > MaxChars)
            {
                return CampusVirtualProblems.InvalidInput([text.Length == 0 ? new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty)
                    : new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Max: MaxChars)]);
            }

            var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.AddComments,
                Area(rules, submission.SubmissionId!.Value, "comments[0][").Add("comments[0][content]", text), cancellationToken);
            if (answer.ValueKind != System.Text.Json.JsonValueKind.Array || answer.GetArrayLength() == 0)
            {
                throw new MoodleWriteRefusedException([]);
            }

            return TypedResults.Ok(await ReadAsync(moodle, files, open, rules, submission, cancellationToken));
        }, cancellationToken);

    /// <summary>Deletes one of the student's comments, when a fresh read lists it as deletable (404 for one that isn't
    /// there, 409 <c>campus-virtual-not-allowed</c> for one that isn't the student's to delete). Answers the comments read
    /// again.</summary>
    internal static Task<Results<Ok<CampusVirtualComments>, ProblemHttpResult>> Delete(long courseId, long assignmentId, long commentId,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        MoodleClient moodle, CampusVirtualFiles files, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<CampusVirtualComments>(principal, db, configuration, connections, loggers, async open =>
        {
            var rules = await CampusVirtualEndpoints.FindAssignmentAsync(moodle, open, courseId, assignmentId, cancellationToken);
            if (rules is null)
            {
                return CampusVirtualEndpoints.NoAssignment();
            }

            var submission = await SubmissionAsync(moodle, open, assignmentId, cancellationToken);
            var before = await ReadAsync(moodle, files, open, rules, submission, cancellationToken);
            if (before.Comments.FirstOrDefault(c => c.Id == commentId) is not { } comment)
            {
                return CampusVirtualProblems.NotFound();
            }

            if (!comment.CanDelete)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            await moodle.WriteAsync(open.Session, MoodleFunctions.DeleteComments, new MoodleParams().AddList("comments", [commentId]), cancellationToken);
            return TypedResults.Ok(await ReadAsync(moodle, files, open, rules, submission, cancellationToken));
        }, cancellationToken);
}
