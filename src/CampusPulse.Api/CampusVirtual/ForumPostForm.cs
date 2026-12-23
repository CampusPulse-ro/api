using System.Globalization;
using System.Security.Claims;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The body of <c>POST /me/campus-virtual/forums/{cmid}/discussions</c> and <c>POST /me/campus-virtual/posts/{postId}/replies</c>
/// in the contract: a <c>multipart/form-data</c> read in this order (<see cref="ForumPosting"/> streams it):
/// <list type="bullet">
/// <item><c>subject</c>: the discussion's subject (1 to 255 characters; a reply's is optional, "Re: …" by default);</item>
/// <item><c>message</c>: the post, plain text (one paragraph per line) or the composer's simple HTML;</item>
/// <item><c>groupId</c> (a new discussion in a forum with groups): one of the forum's <c>groups</c>;</item>
/// <item><c>files</c> (optional): a JSON array <c>[{ "name": "screenshot.png", "bytes": 12345 }]</c>, the attachments;</item>
/// <item><c>file</c>: one part per entry of <c>files</c>, in the same order, after the fields, each exactly that entry's bytes.</item>
/// </list>
/// </summary>
public sealed class ForumPostForm
{
    public const string Schema = nameof(ForumPostForm);
    private const string Multipart = "multipart/form-data";

    /// <summary>Marks the endpoints whose body is this form.</summary>
    public static readonly ForumPostForm Metadata = new();

    private ForumPostForm()
    {
    }

    /// <summary>Puts the form in the contract, as <see cref="SaveSubmissionForm"/> does for its own.</summary>
    public static OpenApiOptions AddForumPostFormSchema(OpenApiOptions options)
    {
        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.Contains(Metadata))
            {
                operation.RequestBody = new OpenApiRequestBody
                {
                    Required = true,
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        [Multipart] = new() { Schema = new OpenApiSchemaReference(Schema, context.Document) },
                    },
                };
            }

            return Task.CompletedTask;
        });
        return options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
            static OpenApiSchema Field(JsonSchemaType type, string description) => new() { Type = type, Description = description };
            document.Components.Schemas[Schema] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "A forum post, multipart/form-data: the fields, then one file part per entry of files, in its order. Checked "
                    + "against the forum (and a fresh read of what Moodle allows) before anything is written: 400 campus-virtual-invalid-input, "
                    + "409 campus-virtual-not-allowed. Any other content type: 400 invalid-request.",
                Required = new HashSet<string> { "message" },
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["subject"] = Field(JsonSchemaType.String, "The subject, 1 to 255 characters: required for a new discussion; a reply's is "
                        + "\"Re: …\" when absent."),
                    ["message"] = Field(JsonSchemaType.String, "The post: plain text (one paragraph per line), or simple HTML (paragraphs, "
                        + "line breaks, bold, italic, lists, links, code, quotes; anything else is dropped)."),
                    ["groupId"] = Field(JsonSchemaType.Integer, "A new discussion in a forum with groups: one of the forum's groups (the only "
                        + "one when absent and there is one)."),
                    ["files"] = Field(JsonSchemaType.String, "JSON, [{ \"name\": \"screenshot.png\", \"bytes\": 12345 }]: the attachments, "
                        + "within the forum's maxAttachments and maxBytes."),
                    ["file"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                        Description = "One part per entry of files, after the fields, each exactly that entry's bytes.",
                    },
                },
            };
            return Task.CompletedTask;
        });
    }
}

/// <summary>
/// Posting to a forum (CampusPulse-ro/api#86): a new discussion or a reply, with attachments streamed through the API to
/// a private draft area. Before anything is written: the form is read, Moodle is asked afresh whether it takes the post
/// (<c>mod_forum_can_add_discussion</c>, or the parent post's <c>reply</c> capability), and the post is checked against
/// the forum (subject, message, attachment count and size, the group). The draft area becomes part of the post only when
/// the post is sent, after every file arrived with exactly its declared size. The discussion is read again and answered.
/// Once started, a post is finished whatever the client does (<see cref="SubmissionForm.FinishAsync"/>).
/// </summary>
public static class ForumPosting
{
    private sealed record Fields(string? Subject, string? Message, long? GroupId, List<SubmissionForm.DeclaredFile>? Files);

    public static async Task<Results<Ok<CampusVirtualDiscussion>, ProblemHttpResult>> StartAsync(long cmid, HttpContext http,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualForums forums, MoodleClient moodle, IOptions<CampusVirtualOptions> options, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (Boundary(http, options.Value) is not { } boundary)
        {
            return SubmissionForm.InvalidRequest("The body must be multipart/form-data.");
        }

        return await CampusVirtualEndpoints.UseAsync<CampusVirtualDiscussion>(principal, db, configuration, connections, loggers, open =>
            SubmissionForm.FinishAsync<CampusVirtualDiscussion>(http, loggers, options.Value, open, "forum post", async token =>
        {
            var reader = new MultipartReader(boundary, http.Request.Body);
            var (fields, section, problem) = await ReadFieldsAsync(reader, allowGroup: true, token);
            if (problem is not null)
            {
                return problem;
            }

            var forum = await forums.ForumAsync(open, cmid, token);
            var groups = await forums.GroupsAsync(open, forum, token);
            var groupId = fields!.GroupId ?? (groups.Count == 1 ? groups[0].Id : null);
            var problems = new List<CampusVirtualInputProblem>();
            if (groups.Count > 0 && (groupId is not { } g || groups.All(x => x.Id != g)))
            {
                return CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Group)]);
            }

            var (canStart, canAttach) = await forums.CanStartAsync(open, forum, groups.Count > 0 ? groupId : null, token);
            if (!canStart)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            var subject = fields.Subject?.Trim() ?? "";
            if (subject.Length is 0 or > Forums.MaxSubjectChars)
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Subject, Max: Forums.MaxSubjectChars));
            }

            var message = Forums.MessageHtml(fields.Message ?? "");
            problems.AddRange(Check(message, fields.Files, canAttach, Forums.MaxAttachments(forum.Settings), Forums.MaxBytes(forum.Settings),
                options.Value.MaxSubmissionBytes));
            if (problems.Count > 0)
            {
                return CampusVirtualProblems.InvalidInput(problems);
            }

            var (itemId, uploadProblem) = await UploadAsync(moodle, open, reader, section, fields.Files, token);
            if (uploadProblem is not null)
            {
                return uploadProblem;
            }

            var parameters = new MoodleParams().Add("forumid", forum.Id).Add("subject", subject).Add("message", message);
            if (groups.Count > 0)
            {
                parameters.Add("groupid", groupId!.Value);
            }

            AddAttachments(parameters, itemId);
            var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.AddDiscussion, parameters, token);
            var discussionId = MoodleJson.Number(answer, "discussionid") is { } id and > 0 ? id : throw new MoodleWriteRefusedException([]);
            return TypedResults.Ok(await forums.DiscussionAsync(open, discussionId, token));
        }), cancellationToken);
    }

    public static async Task<Results<Ok<CampusVirtualDiscussion>, ProblemHttpResult>> ReplyAsync(long postId, HttpContext http,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualForums forums, MoodleClient moodle, IOptions<CampusVirtualOptions> options, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (Boundary(http, options.Value) is not { } boundary)
        {
            return SubmissionForm.InvalidRequest("The body must be multipart/form-data.");
        }

        return await CampusVirtualEndpoints.UseAsync<CampusVirtualDiscussion>(principal, db, configuration, connections, loggers, open =>
            SubmissionForm.FinishAsync<CampusVirtualDiscussion>(http, loggers, options.Value, open, "forum post", async token =>
        {
            var reader = new MultipartReader(boundary, http.Request.Body);
            var (fields, section, problem) = await ReadFieldsAsync(reader, allowGroup: false, token);
            if (problem is not null)
            {
                return problem;
            }

            var parent = await forums.PostAsync(open, postId, token);
            if (MoodleJson.Bool(MoodleJson.Object(parent, "capabilities") ?? default, "reply") != true)
            {
                return CampusVirtualProblems.NotAllowed(CampusVirtualNotEditable.NotAllowed);
            }

            var discussionId = MoodleJson.Number(parent, "discussionid") ?? throw new CampusVirtualNotFoundException();
            var subject = fields!.Subject?.Trim() is { Length: > 0 } given ? given
                : MoodleText.Formatted(MoodleJson.String(parent, "replysubject") ?? MoodleJson.String(parent, "subject") ?? "");
            var problems = new List<CampusVirtualInputProblem>();
            if (subject.Length is 0 or > Forums.MaxSubjectChars)
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Subject, Max: Forums.MaxSubjectChars));
            }

            var message = Forums.MessageHtml(fields.Message ?? "");
            if (fields.Files is { Count: > 0 })
            {
                // Attachments: the forum's limits and the student's capability there.
                var forum = await forums.ForumOfDiscussionAsync(open, discussionId, token);
                var access = await moodle.ReadAsync(open.Session, MoodleFunctions.ForumAccess, new MoodleParams().Add("forumid", forum.Id),
                    token);
                problems.AddRange(Check(message, fields.Files, MoodleJson.Bool(access, "cancreateattachment") == true,
                    Forums.MaxAttachments(forum.Settings), Forums.MaxBytes(forum.Settings), options.Value.MaxSubmissionBytes));
            }
            else
            {
                problems.AddRange(Check(message, fields.Files, false, 0, null, options.Value.MaxSubmissionBytes));
            }

            if (problems.Count > 0)
            {
                return CampusVirtualProblems.InvalidInput(problems);
            }

            var (itemId, uploadProblem) = await UploadAsync(moodle, open, reader, section, fields.Files, token);
            if (uploadProblem is not null)
            {
                return uploadProblem;
            }

            var parameters = new MoodleParams().Add("postid", postId).Add("subject", subject).Add("message", message);
            AddAttachments(parameters, itemId);
            var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.AddPost, parameters, token);
            if (MoodleJson.Number(answer, "postid") is not > 0)
            {
                throw new MoodleWriteRefusedException([]);
            }

            return TypedResults.Ok(await forums.DiscussionAsync(open, discussionId, token));
        }), cancellationToken);
    }

    /// <summary>The multipart boundary, after letting this endpoint take a body as large as a submission's; null when the
    /// body isn't multipart/form-data.</summary>
    private static string? Boundary(HttpContext http, CampusVirtualOptions options)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = options.MaxSubmissionBytes;
        }

        return MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var contentType)
            && contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            && HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is { Length: > 0 and <= 200 } boundary
                ? boundary
                : null;
    }

    /// <summary>Reads the fields up to the first file part (which is returned, unread).</summary>
    private static async Task<(Fields? Fields, MultipartSection? FileSection, ProblemHttpResult? Problem)> ReadFieldsAsync(MultipartReader reader,
        bool allowGroup, CancellationToken cancellationToken)
    {
        string? subject = null, message = null;
        long? groupId = null;
        List<SubmissionForm.DeclaredFile>? files = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        MultipartSection? section;
        ContentDispositionHeaderValue? disposition = null;
        while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
            {
                return (null, null, SubmissionForm.InvalidRequest("Every part must be form-data."));
            }

            if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
            {
                break; // the files follow the fields
            }

            var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
            var value = await SubmissionForm.ReadFieldAsync(section.Body, cancellationToken);
            if (value is null || !seen.Add(name))
            {
                return (null, null, SubmissionForm.InvalidRequest($"The field {name} is too long, not UTF-8 or sent twice."));
            }

            switch (name)
            {
                case "subject" when value.Length <= 4 * Forums.MaxSubjectChars:
                    subject = value;
                    break;
                case "message" when value.Length <= SubmissionForm.MaxTextChars:
                    message = value;
                    break;
                case "groupId" when allowGroup && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var group):
                    groupId = group;
                    break;
                case "files" when SubmissionForm.Declared(value) is { } declared:
                    files = declared;
                    break;
                default:
                    return (null, null, SubmissionForm.InvalidRequest(
                        $"The field {name} isn't one of subject, message,{(allowGroup ? " groupId," : "")} and files, or its value isn't valid."));
            }
        }

        if (section is not null && (files is null || HeaderUtilities.RemoveQuotes(disposition!.Name).Value != "file"))
        {
            return (null, null, SubmissionForm.InvalidRequest("File parts are named file and come after the files field that declares them."));
        }

        return (new Fields(subject, message, groupId, files), section, null);
    }

    /// <summary>The message and attachments against the forum: a message, at most <paramref name="maxAttachments"/> files
    /// each within <paramref name="maxBytes"/> (the forum's; else this API's own limit), and none when the student
    /// can't attach.</summary>
    private static List<CampusVirtualInputProblem> Check(string messageHtml, IReadOnlyList<SubmissionForm.DeclaredFile>? files, bool canAttach,
        int maxAttachments, long? maxBytes, long apiLimit)
    {
        var problems = new List<CampusVirtualInputProblem>();
        if (messageHtml.Length == 0)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty));
        }

        if (files is not { Count: > 0 })
        {
            return problems;
        }

        if (!canAttach || maxAttachments == 0)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.NoAttachments));
            return problems;
        }

        if (files.Count > maxAttachments)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooMany, Max: maxAttachments));
        }

        problems.AddRange(files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Duplicate, Name: g.Key)));
        var limit = Math.Min(maxBytes ?? apiLimit, apiLimit);
        problems.AddRange(files.Where(f => f.Bytes > limit)
            .Select(f => new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooBig, Name: f.Name, MaxBytes: limit)));
        if (files.Sum(f => f.Bytes) > apiLimit)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooBig, MaxBytes: apiLimit));
        }

        return problems;
    }

    /// <summary>Streams the declared files into a new draft area; its id, or null without files.</summary>
    private static async Task<(long? ItemId, ProblemHttpResult? Problem)> UploadAsync(MoodleClient moodle, OpenConnection open,
        MultipartReader reader, MultipartSection? section, IReadOnlyList<SubmissionForm.DeclaredFile>? files, CancellationToken cancellationToken)
    {
        if (files is not { Count: > 0 })
        {
            return section is null ? (null, null) : (null, SubmissionForm.InvalidRequest("More parts than the files field declared."));
        }

        var itemId = await SubmissionForm.DraftItemIdAsync(moodle, open, cancellationToken);
        for (var i = 0; i < files.Count; i++)
        {
            if (i > 0)
            {
                section = await reader.ReadNextSectionAsync(cancellationToken);
            }

            if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var part)
                || HeaderUtilities.RemoveQuotes(part.Name).Value != "file" || !(part.FileName.HasValue || part.FileNameStar.HasValue))
            {
                return (null, SubmissionForm.InvalidRequest("Fewer file parts than the files field declared."));
            }

            try
            {
                await moodle.UploadDraftFileAsync(open.Session, itemId, files[i].Name, section.ContentType, section.Body, files[i].Bytes,
                    cancellationToken);
            }
            catch (UploadTooShortException)
            {
                return (null, SubmissionForm.SizeMismatch(files[i].Name));
            }

            if (await section.Body.ReadAsync(new byte[1], cancellationToken) > 0)
            {
                return (null, SubmissionForm.SizeMismatch(files[i].Name));
            }
        }

        return await reader.ReadNextSectionAsync(cancellationToken) is null
            ? (itemId, null)
            : (null, SubmissionForm.InvalidRequest("More parts than the files field declared."));
    }

    private static void AddAttachments(MoodleParams parameters, long? itemId)
    {
        if (itemId is { } id)
        {
            parameters.Add("options[0][name]", "attachmentsid").Add("options[0][value]", id);
        }
    }
}
