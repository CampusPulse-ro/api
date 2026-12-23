using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Api.Users;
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
/// Previews of Campus Virtual's office files and conversions of the student's own (CampusPulse-ro/api#86; UX spec 04 §4.3,
/// 05 §5.5; <see cref="DocumentConversions"/>). A PDF when ready (inline, Range, private and never stored by a browser);
/// otherwise 202 with where it is (<c>queued</c> with how many files are ahead, <c>converting</c>) and <c>Retry-After</c>;
/// 422 <c>conversion-unsupported</c> / <c>conversion-failed</c>, 503 <c>conversion-unavailable</c>, each with a
/// <c>reason</c>. In the files bucket (a viewer polls every 2 s while it waits). A preview also has links that work without
/// a bearer for a few minutes (<c>POST …/preview/link</c>, as file links), for pdf.js and native viewers.
/// </summary>
public static class ConversionEndpoints
{
    /// <summary>The seconds a client waits before asking again.</summary>
    public const int RetryAfterSeconds = 2;

    public static IEndpointRouteBuilder MapCampusVirtualConversions(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy)
            .WithTags("CampusVirtual");
        cv.MapPost("/files/{fileId:guid}/preview", AskPreview).WithName("RequestCampusVirtualFilePreview").WithConversionResponses(pdf: false);
        cv.MapGet("/files/{fileId:guid}/preview", Preview).WithName("GetCampusVirtualFilePreview").WithConversionResponses(pdf: true);
        cv.MapPost("/conversions", ConversionForm.StartAsync).WithName("StartDocumentConversion").WithMetadata(ConversionForm.Metadata)
            .WithConversionResponses(pdf: false).ProducesProblem(StatusCodes.Status400BadRequest);
        cv.MapGet("/conversions/{id:guid}", Conversion).WithName("GetDocumentConversion").WithConversionResponses(pdf: true);
        cv.MapPost("/files/{fileId:guid}/preview/link", PreviewLink).WithName("CreateCampusVirtualFilePreviewLink")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        // No bearer: the link's signature says whose file it is, as for a file link (the rate limiter counts it as that
        // student's, RateLimitSetup.ClientKey).
        app.MapGet(CampusVirtualFileLinks.PathPrefix + "/{fileId:guid}" + CampusVirtualFileLinks.PreviewSuffix, LinkedPreview).AllowAnonymous()
            .RequireRateLimiting(RateLimitSetup.CampusVirtualFilesPolicy).WithTags("CampusVirtual").WithName("GetCampusVirtualLinkedFilePreview")
            .WithConversionResponses(pdf: true).ProducesProblem(StatusCodes.Status403Forbidden);
        return app;
    }

    private static RouteHandlerBuilder WithConversionResponses(this RouteHandlerBuilder builder, bool pdf)
    {
        builder = pdf ? builder.Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            : builder.Produces<DocumentConversionStatus>(StatusCodes.Status200OK)
                .ProducesProblemWith(StatusCodes.Status429TooManyRequests, OpenApiProblems.ConversionProblem);
        return builder.Produces<DocumentConversionStatus>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblemWith(StatusCodes.Status422UnprocessableEntity, OpenApiProblems.ConversionProblem)
            .ProducesProblemWith(StatusCodes.Status503ServiceUnavailable, OpenApiProblems.ConversionProblem)
            .Produces(StatusCodes.Status401Unauthorized);
    }

    /// <summary>Asks for a file's preview (idempotent): 200 <c>ready</c>, or 202 where its conversion is.</summary>
    internal static Task<IResult> AskPreview(Guid fileId, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, DocumentConversions conversions, CancellationToken cancellationToken) =>
        PreviewAsync(fileId, ask: true, http, principal, db, configuration, conversions, cancellationToken);

    /// <summary>A file's preview: the PDF when ready, else 202 where its conversion is; 404 when none was asked for (or the
    /// student wasn't given the file).</summary>
    internal static Task<IResult> Preview(Guid fileId, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, DocumentConversions conversions, CancellationToken cancellationToken) =>
        PreviewAsync(fileId, ask: false, http, principal, db, configuration, conversions, cancellationToken);

    private static async Task<IResult> PreviewAsync(Guid fileId, bool ask, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, DocumentConversions conversions, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (configuration.Keys is null)
        {
            return CampusVirtualProblems.NotConfigured();
        }

        ConversionResult? result;
        try
        {
            result = await conversions.PreviewAsync(userId, fileId, ask, cancellationToken);
        }
        catch (CampusVirtualNotFoundException)
        {
            return CampusVirtualProblems.NotFound();
        }

        return result is null ? NoPreviewAsked() : Answer(result, http, pdf: !ask);
    }

    private static ProblemHttpResult NoPreviewAsked() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "No preview asked for", detail: "Ask for it first: POST /me/campus-virtual/files/{fileId}/preview.");

    /// <summary>A link to a file's preview that works without a bearer for a few minutes, as a file link does
    /// (<c>/campus-virtual/files/{fileId}/preview?user=&amp;exp=&amp;sig=</c>), for pdf.js and native viewers. Only for a file
    /// the student was given (404 otherwise). It answers what <c>GET …/preview</c> answers: ask for the preview first.</summary>
    internal static async Task<Results<Ok<CampusVirtualFileLink>, ProblemHttpResult>> PreviewLink(Guid fileId, ClaimsPrincipal principal,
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
            : TypedResults.Ok(links.Create(userId, fileId, preview: true));
    }

    /// <summary>A preview through its link: no bearer, the signature checked first (404 for one this server didn't sign or
    /// an altered one, 403 <c>campus-virtual-link-expired</c> past its expiry), then as <c>GET …/preview</c> for that
    /// student.</summary>
    internal static async Task<IResult> LinkedPreview(Guid fileId, string? user, string? exp, string? sig, HttpContext http,
        CampusVirtualConfiguration configuration, CampusVirtualFileLinks links, DocumentConversions conversions, CancellationToken cancellationToken)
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

        ConversionResult? result;
        try
        {
            result = await conversions.PreviewAsync(userId, fileId, ask: false, cancellationToken);
        }
        catch (CampusVirtualNotFoundException)
        {
            return CampusVirtualProblems.NotFound();
        }

        return result is null ? NoPreviewAsked() : Answer(result, http, pdf: true);
    }

    /// <summary>A conversion of the student's own file: the PDF when ready, else 202 where it is; 404 when it isn't theirs or
    /// it expired.</summary>
    internal static async Task<IResult> Conversion(Guid id, HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db,
        DocumentConversions conversions, CancellationToken cancellationToken)
    {
        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        return await conversions.ConversionAsync(userId, id, cancellationToken) is { } result
            ? Answer(result, http, pdf: true)
            : TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such conversion",
                detail: "This account has no such conversion (they are kept 24 hours).");
    }

    /// <summary>The PDF (inline, Range, conditional, never stored by a browser), the status, or the problem.</summary>
    internal static IResult Answer(ConversionResult result, HttpContext http, bool pdf)
    {
        if (result.Problem is { } problem)
        {
            if (result.RetryAfterSeconds is { } seconds)
            {
                http.Response.Headers.RetryAfter = Math.Max(1, seconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return problem;
        }

        var status = result.Status!;
        if (status.State != Domain.CampusVirtual.ConversionState.Ready)
        {
            http.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return TypedResults.Accepted((string?)null, status);
        }

        if (!pdf)
        {
            return TypedResults.Ok(status);
        }

        http.Response.Headers.CacheControl = "private, no-store";
        var disposition = new ContentDispositionHeaderValue("inline");
        disposition.SetHttpFileName(result.PdfName ?? "document.pdf");
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.Headers.ContentSecurityPolicy = SecurityHeaders.PdfContentSecurityPolicy;
        return TypedResults.PhysicalFile(result.PdfPath!, "application/pdf", lastModified: result.ConvertedAt,
            entityTag: result.ETag is null ? null : new EntityTagHeaderValue(result.ETag), enableRangeProcessing: true);
    }
}

/// <summary>
/// The body of <c>POST /me/campus-virtual/conversions</c> in the contract: <c>multipart/form-data</c> with <c>target</c>
/// (optional, <c>pdf</c>, the only one) and one <c>file</c> part: a document or slides (docx, doc, odt, rtf, pptx, ppt, odp)
/// of at most 50 MB. It is converted for this student alone and kept 24 hours.
/// </summary>
public sealed class ConversionForm
{
    public const string Schema = nameof(ConversionForm);
    private const string Multipart = "multipart/form-data";

    public static readonly ConversionForm Metadata = new();

    private ConversionForm()
    {
    }

    /// <summary>Puts the form in the contract, as <see cref="SaveSubmissionForm"/> does for its own.</summary>
    public static OpenApiOptions AddConversionFormSchema(OpenApiOptions options)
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
            document.Components.Schemas[Schema] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "A student's own file to convert to PDF before handing it in, multipart/form-data: target (optional), then "
                    + "one file part. Converted for this student alone, kept 24 hours. 422 conversion-unsupported for a type the converter "
                    + "doesn't take (reason type) or a file over 50 MB (tooBig); 429 conversion-limit with 5 waiting (pending) or 10 kept "
                    + "(kept); 503 conversion-unavailable full when there's no room. Any other content type: 400 invalid-request.",
                Required = new HashSet<string> { "file" },
                Properties = new Dictionary<string, IOpenApiSchema>
                {
                    ["target"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "pdf (the only one; absent: pdf)." },
                    ["file"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Format = "binary",
                        Description = "The file: docx, doc, odt, rtf, pptx, ppt or odp, by its name's extension.",
                    },
                },
            };
            return Task.CompletedTask;
        });
    }

    /// <summary>Takes the student's file into the converter's cache (streamed, within the size limit) and queues it: 202
    /// with its id and where it is.</summary>
    public static async Task<IResult> StartAsync(HttpContext http, ClaimsPrincipal principal, CampusPulseDbContext db, DocumentConversions conversions,
        IOptions<DocumentConverterOptions> options, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = settings.MaxSourceBytes + 64 * 1024;
        }

        if (await Caller.IdAsync(db, principal, cancellationToken) is not { } userId)
        {
            return MeEndpoint.NoAccount();
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals(Multipart, StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return SubmissionForm.InvalidRequest("The body must be multipart/form-data.");
        }

        if (!settings.Enabled)
        {
            return ConversionProblems.Unavailable("off");
        }

        // The student's limits and the room left, before the body is read (its length, when sent, stands for the file's).
        if (await conversions.UploadLimitAsync(userId, http.Request.ContentLength ?? 0, cancellationToken) is { } refused)
        {
            return ConversionEndpoints.Answer(refused, http, pdf: false);
        }

        var reader = new MultipartReader(boundary, http.Request.Body);
        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
            {
                return SubmissionForm.InvalidRequest("Every part must be form-data.");
            }

            var field = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            if (field == "target" && !(disposition.FileName.HasValue || disposition.FileNameStar.HasValue))
            {
                if (await SubmissionForm.ReadFieldAsync(section.Body, cancellationToken) is not "pdf")
                {
                    return SubmissionForm.InvalidRequest("target is pdf, the only one.");
                }

                continue;
            }

            var name = (disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : HeaderUtilities.RemoveQuotes(disposition.FileName).Value)?.Trim();
            if (field != "file" || string.IsNullOrEmpty(name))
            {
                return SubmissionForm.InvalidRequest("The parts are target (optional), then one file part named file, with its file name.");
            }

            name = Path.GetFileName(name.Replace('\\', '/'));
            if (name.Length is 0 or > SubmissionForm.MaxNameChars)
            {
                return SubmissionForm.InvalidRequest("The file's name is 1 to 255 characters.");
            }

            if (OfficeFiles.TypeOf(name) is not { } type || !OfficeFiles.UploadTypes.Contains(type))
            {
                return ConversionProblems.Unsupported("type");
            }

            // Streamed into the cache, never into memory, as a .part (the cleaning leaves those alone for an hour); over the
            // limit stops it there. Named .src once whole, just before its job is kept.
            var id = Guid.CreateVersion7();
            var path = DocumentConversions.UploadPath(settings.CacheDirectory!, id, "part");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            long size = 0;
            bool more;
            try
            {
                await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await section.Body.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        size += read;
                        if (size > settings.MaxSourceBytes)
                        {
                            break;
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }

                more = size <= settings.MaxSourceBytes && size > 0 && await reader.ReadNextSectionAsync(cancellationToken) is not null;
            }
            catch
            {
                File.Delete(path);
                throw;
            }

            if (size > settings.MaxSourceBytes || size == 0 || more)
            {
                File.Delete(path);
                return size > settings.MaxSourceBytes ? ConversionProblems.Unsupported("tooBig")
                    : SubmissionForm.InvalidRequest(size == 0 ? "The file is empty." : "One file part only.");
            }

            if (http.Request.ContentLength is null && await conversions.UploadLimitAsync(userId, size, cancellationToken) is { } full)
            {
                File.Delete(path);
                return ConversionEndpoints.Answer(full, http, pdf: false);
            }

            File.Move(path, DocumentConversions.UploadPath(settings.CacheDirectory!, id, "src"));
            var result = await conversions.UploadAsync(userId, id, name, type, size, cancellationToken);
            return ConversionEndpoints.Answer(result, http, pdf: false);
        }

        return SubmissionForm.InvalidRequest("A file part named file is required.");
    }
}
