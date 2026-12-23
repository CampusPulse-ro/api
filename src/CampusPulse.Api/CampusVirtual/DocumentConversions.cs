using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Where a preview or conversion is, for a student polling it (UX spec 04 §4.3): <see cref="State"/>
/// <c>queued</c> (<see cref="Position"/>: how many files are ahead), <c>converting</c>, <c>ready</c>. A conversion of the
/// student's own file also has its <see cref="Id"/>, the <see cref="Name"/> its PDF gets, and when it goes.</summary>
public sealed record DocumentConversionStatus(ConversionState State, int? Position, Guid? Id = null, string? Name = null, DateTimeOffset? ExpiresAt = null);

/// <summary>A preview's or conversion's answer: the PDF (its path, name, last change and a tag for this student), where it
/// is (<see cref="Status"/>), or a problem (with when to ask again, for a limit).</summary>
public sealed record ConversionResult(DocumentConversionStatus? Status, string? PdfPath = null, string? PdfName = null, string? ETag = null,
    DateTimeOffset? ConvertedAt = null, Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult? Problem = null, int? RetryAfterSeconds = null);

/// <summary>
/// Office files as PDFs (CampusPulse-ro/api#86, UX spec 04 §4.3 and 05 §5.5; his decision of 2026-12-07): a sandboxed
/// LibreOffice on the Pi converts one file at a time (<see cref="DocumentConversionWorker"/>), each file content once,
/// cached by its SHA-256 (<see cref="DocumentPreview"/>), and shared by every student whose own course contents list it:
/// a student gets a preview only through their own file id (the file proxy's check), and the hash is never shown. The preview
/// of a file that is the student's own on Campus Virtual (a hand-in, its feedback) is kept a day. A
/// student's own file (docx → PDF before handing it in) is converted the same way, kept for them alone and deleted after
/// <see cref="DocumentConverterOptions.UploadHours"/>.
/// </summary>
public sealed class DocumentConversions(CampusPulseDbContext db, CampusVirtualFiles files, IOptions<DocumentConverterOptions> options,
    DocumentConversionWorker worker, TimeProvider time)
{
    /// <summary>How long a passing failure (the converter off, the file unreachable) stays an answer before a new ask
    /// starts afresh.</summary>
    public static readonly TimeSpan PassingFailure = TimeSpan.FromMinutes(5);

    /// <summary>How long what a file linked in a text held is trusted: Campus Virtual gives no modified time for one, so a changed
    /// file shows only when it is fetched again.</summary>
    public static readonly TimeSpan LinkedFileTrust = TimeSpan.FromMinutes(10);

    /// <summary>When a student with as many files waiting as allowed asks again.</summary>
    public const int PendingRetrySeconds = 10;

    private DocumentConverterOptions Settings => options.Value;

    /// <summary>The cache's folders: <c>previews/</c> (by content hash), <c>uploads/</c> (students' own files), <c>work/</c>.</summary>
    public static string PreviewPath(string cache, byte[] sha256) => Path.Combine(cache, "previews", Convert.ToHexStringLower(sha256) + ".pdf");

    public static string UploadPath(string cache, Guid id, string suffix) => Path.Combine(cache, "uploads", $"{id:N}.{suffix}");

    /// <summary>A Campus Virtual file's source key: its URL, modified time and size as listed (a change lists a new time). Without a
    /// modified time (linked in a text, not listed), its URL for this student alone: what another student's fetch found says neither
    /// that it is still so nor that this one may open it.</summary>
    public static byte[] SourceKey(CampusVirtualFile file) => SHA256.HashData(Encoding.UTF8.GetBytes(file.ModifiedAt is { } modified
        ? string.Create(CultureInfo.InvariantCulture, $"{file.Url}\n{modified.ToUnixTimeSeconds()}\n{file.Size}")
        : $"{file.UserId:D}\n{file.Url}"));

    /// <summary>
    /// A student's file's preview: the PDF when there is one, else where its conversion is; <paramref name="ask"/> queues it
    /// when nothing is there yet (null when it isn't asked: 404), or when it is a linked file last fetched over
    /// <see cref="LinkedFileTrust"/> ago (one being read stays readable meanwhile). Not a type the converter takes, over the size limit,
    /// password-protected: <c>conversion-unsupported</c>; LibreOffice failed (with the LibreOffice still running):
    /// <c>conversion-failed</c>; the converter off or the file unreachable a moment ago: <c>conversion-unavailable</c>.
    /// </summary>
    public async Task<ConversionResult?> PreviewAsync(Guid userId, Guid fileId, bool ask, CancellationToken cancellationToken)
    {
        var file = await files.FindAsync(userId, fileId, cancellationToken);
        if (file is null)
        {
            throw new CampusVirtualNotFoundException();
        }

        var type = OfficeFiles.TypeOf(file.FileName);
        if (type is null || !OfficeFiles.PreviewTypes.Contains(type))
        {
            return Problem(ConversionProblems.Unsupported("type"));
        }

        if (file.Size > Settings.MaxSourceBytes)
        {
            return Problem(ConversionProblems.Unsupported("tooBig"));
        }

        if (!Settings.Enabled)
        {
            return Problem(ConversionProblems.Unavailable("off"));
        }

        // The job is read before the preview: the worker keeps a preview's outcome before it removes the job, so a job gone by
        // now has left its outcome for the reads below. Read the other way round, a conversion ending between the two reads
        // looked like a file never asked for (a 404 to the student polling it, or a second job queued for it).
        var key = SourceKey(file);
        var now = time.GetUtcNow();
        var job = await db.DocumentConversions.AsNoTracking().Where(c => c.SourceKey == key && c.Kind == ConversionKind.Preview)
            .OrderByDescending(c => c.RequestedAt).FirstOrDefaultAsync(cancellationToken);
        var content = await db.CampusVirtualFileContents.AsNoTracking().FirstOrDefaultAsync(c => c.SourceKey == key, cancellationToken);
        var old = file.ModifiedAt is null && content?.SeenAt <= now - LinkedFileTrust;
        var asked = ask || (job is not null && (job.FinishedAt is null || job.FinishedAt > now - PassingFailure));
        if (content is not null && !(old && asked) && await db.DocumentPreviews.AsNoTracking().FirstOrDefaultAsync(p => p.Sha256 == content.Sha256, cancellationToken)
            is { } preview)
        {
            switch (preview.Outcome)
            {
                case PreviewOutcome.Ready when File.Exists(PreviewPath(Settings.CacheDirectory!, preview.Sha256)):
                    await TouchAsync(preview, cancellationToken);
                    return new ConversionResult(new DocumentConversionStatus(ConversionState.Ready, null), PreviewPath(Settings.CacheDirectory!, preview.Sha256),
                        Path.ChangeExtension(file.FileName, ".pdf"), Tag(userId, preview.Sha256), preview.ConvertedAt);
                case PreviewOutcome.Unsupported:
                    return Problem(ConversionProblems.Unsupported(preview.Reason ?? "type"));
                case PreviewOutcome.Failed when !ask || !preview.MayRetry(worker.Version, now):
                    return Problem(ConversionProblems.Failed(preview.Reason ?? "load"));
                default:
                    // Gone from the cache, or a failure that may be tried again: converted again when asked.
                    if (!ask)
                    {
                        return null;
                    }

                    await db.DocumentPreviews.Where(p => p.Sha256 == preview.Sha256).ExecuteDeleteAsync(cancellationToken);
                    break;
            }
        }

        if (job is { State: ConversionState.Queued or ConversionState.Converting })
        {
            return await PendingAsync(job, null, cancellationToken);
        }

        if (job is { State: ConversionState.Unavailable or ConversionState.Unsupported } && job.FinishedAt > now - PassingFailure)
        {
            // A moment ago the converter or the file couldn't be reached, or the file turned out too big.
            return Problem(job.State == ConversionState.Unsupported ? ConversionProblems.Unsupported(job.Reason ?? "tooBig")
                : ConversionProblems.Unavailable(job.Reason ?? "busy"));
        }

        if (!ask)
        {
            return null;
        }

        if (await PendingLimitAsync(userId, cancellationToken) is { } limit)
        {
            return limit;
        }

        var queued = new DocumentConversion(Guid.CreateVersion7(), userId, ConversionKind.Preview, key, fileId, file.FileName, type, file.Size, now,
            now + PassingFailure);
        db.DocumentConversions.Add(queued);
        await db.SaveChangesAsync(cancellationToken);
        worker.Signal();
        return await PendingAsync(queued, null, cancellationToken);
    }

    /// <summary>
    /// Whether a student may send another file of their own now (null: yes; <paramref name="bytes"/>: its size, 0 while
    /// unknown): not with <see cref="DocumentConverterOptions.MaxPendingPerStudent"/> waiting (<c>conversion-limit</c>,
    /// <c>pending</c>) or <see cref="DocumentConverterOptions.MaxUploadsPerStudent"/> kept (<c>kept</c>, until the oldest
    /// expires), nor when every student's files together would pass <see cref="DocumentConverterOptions.UploadsMaxBytes"/>
    /// (<c>conversion-unavailable</c>, <c>full</c>).
    /// </summary>
    public async Task<ConversionResult?> UploadLimitAsync(Guid userId, long bytes, CancellationToken cancellationToken)
    {
        if (await PendingLimitAsync(userId, cancellationToken) is { } pending)
        {
            return pending;
        }

        var now = time.GetUtcNow();
        var kept = await db.DocumentConversions.Where(c => c.UserId == userId && c.Kind == ConversionKind.Upload && c.ExpiresAt > now)
            .OrderBy(c => c.ExpiresAt).Select(c => c.ExpiresAt).Take(Settings.MaxUploadsPerStudent).ToListAsync(cancellationToken);
        if (kept.Count >= Settings.MaxUploadsPerStudent)
        {
            return Problem(ConversionProblems.Limit("kept"), (int)Math.Ceiling((kept[0] - now).TotalSeconds));
        }

        // What every student's own files take: the file while it waits, its PDF once converted (the file is gone then).
        var used = await db.DocumentConversions.Where(c => c.Kind == ConversionKind.Upload && c.ExpiresAt > now)
            .SumAsync(c => c.State == ConversionState.Ready ? c.PdfBytes ?? 0
                : c.State == ConversionState.Queued || c.State == ConversionState.Converting ? c.SourceBytes ?? 0 : 0, cancellationToken);
        return used + bytes > Settings.UploadsMaxBytes ? Problem(ConversionProblems.Unavailable("full")) : null;
    }

    private async Task<ConversionResult?> PendingLimitAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.DocumentConversions.CountAsync(c => c.UserId == userId && (c.State == ConversionState.Queued || c.State == ConversionState.Converting),
            cancellationToken) >= Settings.MaxPendingPerStudent
            ? Problem(ConversionProblems.Limit("pending"), PendingRetrySeconds)
            : null;

    /// <summary>Queues the conversion of a student's own file (already in <c>uploads/</c>, checked: a type the converter
    /// takes, within the size limit and <see cref="UploadLimitAsync"/>), kept for them alone until it expires.</summary>
    public async Task<ConversionResult> UploadAsync(Guid userId, Guid id, string name, string type, long bytes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var job = new DocumentConversion(id, userId, ConversionKind.Upload, null, null, name, type, bytes, now, now.AddHours(Settings.UploadHours));
        db.DocumentConversions.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        worker.Signal();
        return await PendingAsync(job, Path.ChangeExtension(name, ".pdf"), cancellationToken);
    }

    /// <summary>A student's own conversion: its PDF when ready, else where it is; null when it isn't theirs or expired.</summary>
    public async Task<ConversionResult?> ConversionAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var job = await db.DocumentConversions.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId && c.Kind == ConversionKind.Upload && c.ExpiresAt > now, cancellationToken);
        var name = job is null ? null : Path.ChangeExtension(job.SourceName, ".pdf");
        return job?.State switch
        {
            null => null,
            ConversionState.Ready when File.Exists(UploadPath(Settings.CacheDirectory!, id, "pdf")) => new ConversionResult(
                new DocumentConversionStatus(ConversionState.Ready, null, id, name, job.ExpiresAt), UploadPath(Settings.CacheDirectory!, id, "pdf"), name,
                Tag(userId, id.ToByteArray()), job.FinishedAt),
            ConversionState.Ready => null,
            ConversionState.Failed => Problem(ConversionProblems.Failed(job.Reason ?? "load")),
            ConversionState.Unsupported => Problem(ConversionProblems.Unsupported(job.Reason ?? "type")),
            ConversionState.Unavailable => Problem(ConversionProblems.Unavailable(job.Reason ?? "busy")),
            _ => await PendingAsync(job, name, cancellationToken),
        };
    }

    private async Task<ConversionResult> PendingAsync(DocumentConversion job, string? name, CancellationToken cancellationToken)
    {
        var ahead = job.State == ConversionState.Converting ? 0
            : await db.DocumentConversions.CountAsync(c => (c.State == ConversionState.Queued || c.State == ConversionState.Converting)
                && c.RequestedAt < job.RequestedAt, cancellationToken);
        return new ConversionResult(new DocumentConversionStatus(job.State, ahead, job.Kind == ConversionKind.Upload ? job.Id : null, name,
            job.Kind == ConversionKind.Upload ? job.ExpiresAt : null));
    }

    /// <summary>Marks a preview opened (for the cache's least-recently-used order), at most hourly.</summary>
    private Task TouchAsync(DocumentPreview preview, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return preview.LastUsedAt > now.AddHours(-1) ? Task.CompletedTask
            : db.DocumentPreviews.Where(p => p.Sha256 == preview.Sha256).ExecuteUpdateAsync(u => u.SetProperty(p => p.LastUsedAt, now), cancellationToken);
    }

    /// <summary>The PDF's entity tag for this student: it says when the PDF changed without telling anyone its hash.</summary>
    private static string Tag(Guid userId, byte[] id) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData([.. userId.ToByteArray(), .. id]).AsSpan(0, 16)) + "\"";

    private static ConversionResult Problem(Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult problem, int? retryAfterSeconds = null) =>
        new(null, Problem: problem, RetryAfterSeconds: retryAfterSeconds);
}

/// <summary>The converter's problems, each with its stable type and a <c>reason</c>.</summary>
public static class ConversionProblems
{
    /// <summary>Not tried: <c>type</c> (not one the converter takes), <c>tooBig</c>, <c>passwordProtected</c>.</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Unsupported(string reason) => Problems.Of(
        StatusCodes.Status422UnprocessableEntity, "conversion-unsupported", "This file isn't converted",
        reason switch
        {
            "passwordProtected" => "Password-protected files can't be converted.",
            "tooBig" => "Files this big aren't converted.",
            _ => "Files of this type aren't converted.",
        },
        new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>LibreOffice couldn't convert it: <c>load</c>, <c>crash</c>, <c>timeout</c>. Tried again once LibreOffice
    /// changes, the last two also after a day (<see cref="DocumentPreview.MayRetry"/>).</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Failed(string reason) => Problems.Of(
        StatusCodes.Status422UnprocessableEntity, "conversion-failed", "This file couldn't be converted",
        "LibreOffice couldn't open or convert it: download it instead.", new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>A student's own limit: <c>pending</c> (as many files waiting as allowed), <c>kept</c> (as many of their own
    /// files kept as allowed). With <c>Retry-After</c>.</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Limit(string reason) => Problems.Of(
        StatusCodes.Status429TooManyRequests, "conversion-limit", "Too many conversions",
        reason == "kept" ? "You have as many converted files kept as allowed: wait for the oldest to expire."
            : "You have as many files waiting as allowed: wait for them to be converted.",
        new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>For now: <c>off</c> (the converter isn't running), <c>busy</c> (it stayed busy too long), <c>source</c>
    /// (Campus Virtual didn't give the file), <c>error</c> (something of ours failed: the database, the disk), <c>full</c>
    /// (every student's own files together take as much room as allowed).</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Unavailable(string reason) => Problems.Of(
        StatusCodes.Status503ServiceUnavailable, "conversion-unavailable", "Conversions aren't available right now",
        reason switch
        {
            "source" => "Campus Virtual didn't give the file just now: try again later.",
            "full" => "There's no room for more files right now: try again later.",
            _ => "The converter isn't available right now: try again later.",
        },
        new Dictionary<string, object?> { ["reason"] = reason });
}
