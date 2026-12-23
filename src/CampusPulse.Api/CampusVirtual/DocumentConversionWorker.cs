using System.Security.Cryptography;
using System.Text;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The converter's queue (CampusPulse-ro/api#86, UX spec 04 §4.3, the interactive lane): one conversion at a time, in the
/// order students asked. A preview's file is fetched from Campus Virtual with the asking student's connection, hashed
/// (SHA-256) and remembered by its source (URL, modified time, size); a content already converted, failed not to be tried again yet
/// (<see cref="DocumentPreview.MayRetry"/>), or password-protected isn't sent again. The PDF goes into the cache (least recently
/// opened out past <see cref="DocumentConverterOptions.CacheMaxBytes"/>; a student's own file's after a day). A student's own file is converted from where the upload put it.
/// The converter busy with another environment's file: the job waits its turn again (up to a few minutes). Expired uploads,
/// finished jobs and leftovers are cleared every few minutes. Logs counts and outcomes only, never a name or content.
/// </summary>
public sealed partial class DocumentConversionWorker(IServiceScopeFactory scopes, IDocumentConverter converter, IOptions<DocumentConverterOptions> options,
    TimeProvider time, ILogger<DocumentConversionWorker> logger) : BackgroundService
{
    /// <summary>How long a job waits for a busy converter before it is <c>unavailable</c> (<c>busy</c>).</summary>
    public static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BusyRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CleanEvery = TimeSpan.FromMinutes(10);

    /// <summary>A job converting this long was left by a run that failed on our side: the cleaning ends it.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);

    /// <summary>How long a file in <c>previews/</c> without its row, or in <c>work/</c>, is left before it goes.</summary>
    private static readonly TimeSpan LeftoverAfter = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _signal = new(0);
    private DateTimeOffset _cleanedAt = DateTimeOffset.MinValue;

    /// <summary>The LibreOffice build the converter last named (null until it answered): a failure made by another build is
    /// tried again.</summary>
    public string? Version { get; private set; }

    private DocumentConverterOptions Settings => options.Value;

    /// <summary>Wakes the worker: a job was queued.</summary>
    public void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            _signal.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Settings.Enabled)
        {
            return;
        }

        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var waited = Idle;
            try
            {
                // In the loop, so a cache folder that can't be made or a database that isn't up yet only delays the queue (an
                // exception out of here would stop the API).
                if (!recovered)
                {
                    CreateFolders();
                    Version ??= await converter.VersionAsync(stoppingToken);
                    await RecoverAsync(stoppingToken);
                    recovered = true;
                }

                if (time.GetUtcNow() - _cleanedAt >= CleanEvery)
                {
                    // Its own failure (a folder removed by hand, a file it can't delete) is logged and tried at the next
                    // round; the queue goes on.
                    _cleanedAt = time.GetUtcNow();
                    try
                    {
                        await CleanAsync(stoppingToken);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        LogFailed(logger, e);
                    }
                }

                waited = await RunNextAsync(stoppingToken) switch
                {
                    Run.Done => TimeSpan.Zero,
                    Run.Busy => BusyRetry,
                    _ => Idle,
                };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogFailed(logger, e);
            }

            if (waited > TimeSpan.Zero)
            {
                await _signal.WaitAsync(waited, stoppingToken);
            }
        }
    }

    private enum Run
    {
        Done,
        Busy,
        Nothing,
    }

    /// <summary>Jobs left converting by a process that stopped go back in the queue.</summary>
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        await db.DocumentConversions.Where(c => c.State == ConversionState.Converting).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.State, ConversionState.Queued).SetProperty(c => c.StartedAt, (DateTimeOffset?)null), cancellationToken);
    }

    /// <summary>Converts the oldest queued job, if any.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken) => await RunNextAsync(cancellationToken) == Run.Done;

    private async Task<Run> RunNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        var job = await db.DocumentConversions.Where(c => c.State == ConversionState.Queued).OrderBy(c => c.RequestedAt).FirstOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            return Run.Nothing;
        }

        var now = time.GetUtcNow();
        job.Started(now);
        await db.SaveChangesAsync(cancellationToken);
        CreateFolders();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        string outcome;
        try
        {
            outcome = job.Kind == ConversionKind.Preview
                ? await PreviewAsync(scope.ServiceProvider, db, job, cancellationToken)
                : await UploadAsync(db, job, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Ours, not the file's (the database, the disk): the job ends unavailable rather than converting forever.
            LogFailed(logger, e);
            await AbandonAsync(job.Id, cancellationToken);
            outcome = "unavailable error";
        }

        LogJob(logger, job.Kind.ToString().ToLowerInvariant(), job.Extension, job.SourceBytes ?? 0, outcome,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
        return outcome == "busy" ? Run.Busy : Run.Done;
    }

    private async Task<string> PreviewAsync(IServiceProvider services, CampusPulseDbContext db, DocumentConversion job, CancellationToken cancellationToken)
    {
        var cache = Settings.CacheDirectory!;
        var source = Path.Combine(cache, "work", $"{job.Id:N}.src");
        var fetched = Path.Combine(cache, "work", $"{job.Id:N}.kept"); // whole, from a turn the converter was busy for
        var pdf = Path.Combine(cache, "work", $"{job.Id:N}.pdf");
        var keep = false;
        // Whose the preview is: a course's, kept for everyone, or the student's own (also when their file is gone by now).
        var file = await services.GetRequiredService<CampusVirtualFiles>().FindAsync(job.UserId, job.FileId!.Value, cancellationToken);
        Guid? owner = file is not null && CampusVirtualFiles.IsCourseContent(file.Url) ? null : job.UserId;
        try
        {
            byte[]? sha256;
            long size;
            if (File.Exists(fetched))
            {
                // Not fetched from Campus Virtual again for every turn it waits.
                File.Move(fetched, source, overwrite: true);
                (sha256, size) = await HashAsync(source, cancellationToken);
            }
            else
            {
                (sha256, size, var why) = await FetchAsync(services, job, source, cancellationToken);
                if (sha256 is null)
                {
                    return await FinishAsync(db, job, why == "tooBig" ? ConversionState.Unsupported : ConversionState.Unavailable, why, null,
                        cancellationToken);
                }
            }

            // What comes out depends on the type too: whether it takes a password, and how LibreOffice reads it. A copy under another
            // extension has a preview of its own, so that it never says anything about the original (api#245).
            sha256 = KeyOf(sha256, job.Extension);

            // A student's own file that a course has too (a template handed in as it was) is the course's from now on. In one
            // statement: from the moment the course's file has this content, its preview is no longer one that goes after a day.
            await db.Database.ExecuteSqlRawAsync("""
                WITH the_courses AS (
                    UPDATE document_previews SET user_id = NULL WHERE {4} AND sha256 = {1} AND user_id IS NOT NULL)
                INSERT INTO campus_virtual_file_contents (source_key, sha256, size, seen_at) VALUES ({0}, {1}, {2}, {3})
                ON CONFLICT (source_key) DO UPDATE SET sha256 = excluded.sha256, size = excluded.size, seen_at = excluded.seen_at
                """, [job.SourceKey!, sha256, size, time.GetUtcNow(), owner is null], cancellationToken);
            if (await db.DocumentPreviews.AsNoTracking().FirstOrDefaultAsync(p => p.Sha256 == sha256, cancellationToken) is { } known
                && (known.Outcome != PreviewOutcome.Ready || File.Exists(DocumentConversions.PreviewPath(cache, sha256)))
                && !known.MayRetry(Version, time.GetUtcNow()))
            {
                // The same content under another file (or an earlier version of this one): converted once only.
                return await FinishAsync(db, job, null, "known", null, cancellationToken);
            }

            if (OfficeFiles.IsPasswordProtected(source, job.Extension))
            {
                await KeepAsync(db, sha256, PreviewOutcome.Unsupported, "passwordProtected", null, owner, cancellationToken);
                return await FinishAsync(db, job, null, "passwordProtected", null, cancellationToken);
            }

            var answer = await converter.ConvertAsync(job.Extension, source, pdf, cancellationToken);
            Version = answer.Version ?? Version;
            switch (answer.Outcome)
            {
                case ConverterOutcome.Ok:
                    File.Move(pdf, DocumentConversions.PreviewPath(cache, sha256), overwrite: true);
                    await KeepAsync(db, sha256, PreviewOutcome.Ready, null, answer.PdfBytes, owner, cancellationToken);
                    await EvictAsync(db, cancellationToken);
                    return await FinishAsync(db, job, null, "ready", null, cancellationToken);
                case ConverterOutcome.Failed:
                    await KeepAsync(db, sha256, PreviewOutcome.Failed, answer.Reason, null, owner, cancellationToken);
                    return await FinishAsync(db, job, null, "failed " + answer.Reason, null, cancellationToken);
                case ConverterOutcome.Refused:
                    await KeepAsync(db, sha256, PreviewOutcome.Unsupported, answer.Reason == "size" ? "tooBig" : "type", null, owner, cancellationToken);
                    return await FinishAsync(db, job, null, "refused " + answer.Reason, null, cancellationToken);
                default:
                    var outcome = await BusyOrOffAsync(db, job, answer.Outcome, cancellationToken);
                    if (outcome == "busy")
                    {
                        File.Move(source, fetched, overwrite: true);
                        keep = true;
                    }

                    return outcome;
            }
        }
        finally
        {
            File.Delete(source);
            File.Delete(pdf);
            if (!keep)
            {
                File.Delete(fetched);
            }
        }
    }

    /// <summary>What a preview is kept under: the content's SHA-256 and the type it is read as.</summary>
    public static byte[] KeyOf(byte[] contentSha256, string extension) => SHA256.HashData([.. contentSha256, .. Encoding.ASCII.GetBytes(extension.ToLowerInvariant())]);

    /// <summary>A file's SHA-256 and size.</summary>
    private static async Task<(byte[] Sha256, long Size)> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        return (await SHA256.HashDataAsync(file, cancellationToken), file.Length);
    }

    private async Task<string> UploadAsync(CampusPulseDbContext db, DocumentConversion job, CancellationToken cancellationToken)
    {
        var cache = Settings.CacheDirectory!;
        var source = DocumentConversions.UploadPath(cache, job.Id, "src");
        if (!File.Exists(source))
        {
            return await FinishAsync(db, job, ConversionState.Unavailable, "source", null, cancellationToken);
        }

        if (OfficeFiles.IsPasswordProtected(source, job.Extension))
        {
            File.Delete(source);
            return await FinishAsync(db, job, ConversionState.Unsupported, "passwordProtected", null, cancellationToken);
        }

        var pdf = DocumentConversions.UploadPath(cache, job.Id, "pdf");
        var answer = await converter.ConvertAsync(job.Extension, source, pdf, cancellationToken);
        Version = answer.Version ?? Version;
        switch (answer.Outcome)
        {
            case ConverterOutcome.Ok:
                File.Delete(source);
                return await FinishAsync(db, job, ConversionState.Ready, null, answer.PdfBytes, cancellationToken);
            case ConverterOutcome.Failed or ConverterOutcome.Refused:
                File.Delete(source);
                File.Delete(pdf);
                return await FinishAsync(db, job, answer.Outcome == ConverterOutcome.Failed ? ConversionState.Failed : ConversionState.Unsupported,
                    answer.Outcome == ConverterOutcome.Failed ? answer.Reason : answer.Reason == "size" ? "tooBig" : "type", null, cancellationToken);
            default:
                File.Delete(pdf);
                return await BusyOrOffAsync(db, job, answer.Outcome, cancellationToken);
        }
    }

    /// <summary>Ends a job that failed on our side: <c>unavailable</c> (<c>error</c>), as a passing failure; an upload's
    /// files go (the student sends it again).</summary>
    private async Task AbandonAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        if (await db.DocumentConversions.FirstOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } job)
        {
            return;
        }

        if (job.Kind == ConversionKind.Upload)
        {
            File.Delete(DocumentConversions.UploadPath(Settings.CacheDirectory!, job.Id, "src"));
            File.Delete(DocumentConversions.UploadPath(Settings.CacheDirectory!, job.Id, "pdf"));
        }

        var now = time.GetUtcNow();
        job.Finished(ConversionState.Unavailable, "error", null, now, job.Kind == ConversionKind.Preview ? now + DocumentConversions.PassingFailure : null);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The converter busy (another environment's file): the job waits its turn again, up to
    /// <see cref="BusyLimit"/>. Off: <c>unavailable</c>.</summary>
    private async Task<string> BusyOrOffAsync(CampusPulseDbContext db, DocumentConversion job, ConverterOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome == ConverterOutcome.Busy && time.GetUtcNow() - job.RequestedAt < BusyLimit)
        {
            job.Requeued();
            await db.SaveChangesAsync(cancellationToken);
            return "busy";
        }

        if (job.Kind == ConversionKind.Upload)
        {
            File.Delete(DocumentConversions.UploadPath(Settings.CacheDirectory!, job.Id, "src"));
        }

        return await FinishAsync(db, job, ConversionState.Unavailable, outcome == ConverterOutcome.Off ? "off" : "busy", null, cancellationToken);
    }

    /// <summary>Ends a job: a preview's goes once its outcome is kept (<paramref name="state"/> null), or stays a few minutes
    /// with a passing failure; an upload's stays with its outcome until it expires. Kept first, then gone, never the other
    /// way round: <see cref="DocumentConversions.PreviewAsync"/> reads the job before the preview, so a student polling it
    /// sees one or the other, never neither.</summary>
    private async Task<string> FinishAsync(CampusPulseDbContext db, DocumentConversion job, ConversionState? state, string? reason, long? pdfBytes,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (state is null)
        {
            db.DocumentConversions.Remove(job);
        }
        else
        {
            job.Finished(state.Value, reason, pdfBytes, now, job.Kind == ConversionKind.Preview ? now + DocumentConversions.PassingFailure : null);
        }

        await db.SaveChangesAsync(cancellationToken);
        return state is null ? reason ?? "done" : $"{state.Value.ToString().ToLowerInvariant()} {reason}".Trim();
    }

    /// <summary>The preview file's bytes from Campus Virtual, with the asking student's connection, into
    /// <paramref name="path"/>: their SHA-256 and size, or why not (<c>tooBig</c>, <c>source</c>).</summary>
    private async Task<(byte[]? Sha256, long Size, string? Why)> FetchAsync(IServiceProvider services, DocumentConversion job, string path,
        CancellationToken cancellationToken)
    {
        var connections = services.GetRequiredService<CampusVirtualConnections>();
        var files = services.GetRequiredService<CampusVirtualFiles>();
        var moodle = services.GetRequiredService<MoodleClient>();
        var (connection, _) = await connections.OpenAsync(job.UserId, cancellationToken);
        if (connection is not { } open || await files.FindAsync(job.UserId, job.FileId!.Value, cancellationToken) is not { } file)
        {
            return (null, 0, "source");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Settings.TimeoutSeconds));
        try
        {
            using var answer = await moodle.GetFileAsync(open.Session, file.Url, null, null, timeout.Token);
            if (answer.Content.Headers.ContentLength > Settings.MaxSourceBytes)
            {
                return (null, 0, "tooBig");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var body = await answer.Content.ReadAsStreamAsync(timeout.Token);
            await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long size = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
            {
                size += read;
                if (size > Settings.MaxSourceBytes)
                {
                    return (null, 0, "tooBig");
                }

                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }

            return (hash.GetHashAndReset(), size, null);
        }
        catch (MoodleTokenRefusedException)
        {
            await connections.RefuseAsync(job.UserId, open.Row.Nonce!, CancellationToken.None);
            return (null, 0, "source");
        }
        catch (Exception e) when (e is MoodleUnavailableException or MoodleErrorException or IOException
            || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, 0, "source");
        }
    }

    /// <summary>Keeps a content's outcome (replacing an older one).</summary>
    private async Task KeepAsync(CampusPulseDbContext db, byte[] sha256, PreviewOutcome outcome, string? reason, long? pdfBytes, Guid? owner,
        CancellationToken cancellationToken)
    {
        await db.DocumentPreviews.Where(p => p.Sha256 == sha256).ExecuteDeleteAsync(cancellationToken);
        db.DocumentPreviews.Add(new DocumentPreview(sha256, outcome, reason, pdfBytes, Version, time.GetUtcNow(), owner));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Past the cache's cap, the least recently opened previews go (their PDF and their row) until it is under 90 %.</summary>
    private async Task EvictAsync(CampusPulseDbContext db, CancellationToken cancellationToken)
    {
        var total = await db.DocumentPreviews.Where(p => p.Outcome == PreviewOutcome.Ready).SumAsync(p => p.PdfBytes ?? 0, cancellationToken);
        if (total <= Settings.CacheMaxBytes)
        {
            return;
        }

        var goal = Settings.CacheMaxBytes * 9 / 10;
        foreach (var preview in await db.DocumentPreviews.AsNoTracking().Where(p => p.Outcome == PreviewOutcome.Ready).OrderBy(p => p.LastUsedAt)
                     .Select(p => new { p.Sha256, p.PdfBytes }).ToListAsync(cancellationToken))
        {
            if (total <= goal)
            {
                break;
            }

            File.Delete(DocumentConversions.PreviewPath(Settings.CacheDirectory!, preview.Sha256));
            await db.DocumentPreviews.Where(p => p.Sha256 == preview.Sha256).ExecuteDeleteAsync(cancellationToken);
            total -= preview.PdfBytes ?? 0;
        }

        LogEvicted(logger, total);
    }

    /// <summary>Expired uploads (their files too), previews of students' own files after a day, finished preview jobs, jobs a failed
    /// run left converting, and files nothing will read again: an upload whose job is gone, a PDF in <c>previews/</c> without its row, old work.</summary>
    public async Task CleanAsync(CancellationToken cancellationToken)
    {
        CreateFolders();
        var cache = Settings.CacheDirectory!;
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();

        // This loop converts one job at a time and isn't converting now: a job converting this long is one whose run failed
        // and couldn't even end it (the database gone a moment). Ended as that run would have: unavailable, error.
        var (stuck, passes) = (now - StuckAfter, now + DocumentConversions.PassingFailure);
        await db.DocumentConversions.Where(c => c.State == ConversionState.Converting && c.StartedAt < stuck).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.State, ConversionState.Unavailable).SetProperty(c => c.Reason, "error").SetProperty(c => c.FinishedAt, now)
            .SetProperty(c => c.ExpiresAt, c => c.Kind == ConversionKind.Preview ? passes : c.ExpiresAt), cancellationToken);

        var expired = await db.DocumentConversions.Where(c => c.ExpiresAt <= now && c.State != ConversionState.Queued && c.State != ConversionState.Converting)
            .Select(c => new { c.Id, c.Kind }).ToListAsync(cancellationToken);
        foreach (var job in expired.Where(j => j.Kind == ConversionKind.Upload))
        {
            File.Delete(DocumentConversions.UploadPath(cache, job.Id, "src"));
            File.Delete(DocumentConversions.UploadPath(cache, job.Id, "pdf"));
        }

        var ids = expired.Select(j => j.Id).ToList();
        await db.DocumentConversions.Where(c => ids.Contains(c.Id)).ExecuteDeleteAsync(cancellationToken);

        // Students' own files' previews: a day, as uploads. What a source held is of use only with its content's preview.
        var dayAgo = now.AddHours(-Settings.UploadHours);
        foreach (var sha256 in await db.DocumentPreviews.Where(p => p.UserId != null && p.ConvertedAt <= dayAgo).Select(p => p.Sha256).ToListAsync(cancellationToken))
        {
            File.Delete(DocumentConversions.PreviewPath(cache, sha256));
            await db.DocumentPreviews.Where(p => p.Sha256 == sha256).ExecuteDeleteAsync(cancellationToken);
        }

        await db.CampusVirtualFileContents.Where(c => !db.DocumentPreviews.Any(p => p.Sha256 == c.Sha256)).ExecuteDeleteAsync(cancellationToken);

        // An upload whose job is gone (the account was deleted), and work left by a process that stopped. A file being
        // received (.part) has no job yet: it goes an hour after its last write; a whole one gets its job's row within a
        // moment of being named, so it is left a minute.
        var live = (await db.DocumentConversions.Where(c => c.Kind == ConversionKind.Upload).Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(cache, "uploads")))
        {
            var orphan = !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) || !live.Contains(id);
            var grace = file.EndsWith(".part", StringComparison.Ordinal) ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(1);
            if (orphan && File.GetLastWriteTimeUtc(file) < now.UtcDateTime - grace)
            {
                File.Delete(file);
            }
        }

        // A PDF whose row is gone (its student deleted their account) or didn't get kept (the process stopped between the two)
        // would be outside the cap's count.
        var ready = (await db.DocumentPreviews.Where(p => p.Outcome == PreviewOutcome.Ready).Select(p => p.Sha256).ToListAsync(cancellationToken))
            .Select(Convert.ToHexStringLower).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(cache, "previews"))
                     .Where(f => !ready.Contains(Path.GetFileNameWithoutExtension(f)) && File.GetLastWriteTimeUtc(f) < now.UtcDateTime - LeftoverAfter))
        {
            File.Delete(file);
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(cache, "work")).Where(f => File.GetLastWriteTimeUtc(f) < now.UtcDateTime - LeftoverAfter))
        {
            File.Delete(file);
        }
    }

    private void CreateFolders()
    {
        foreach (var folder in new[] { "previews", "uploads", "work" })
        {
            Directory.CreateDirectory(Path.Combine(Settings.CacheDirectory!, folder));
        }
    }

    [LoggerMessage(EventId = 890, Level = LogLevel.Information, Message = "Conversion ({Kind}, {Type}, {Bytes} B): {Outcome} in {Seconds:0.0} s")]
    private static partial void LogJob(ILogger logger, string kind, string type, long bytes, string outcome, double seconds);

    [LoggerMessage(EventId = 891, Level = LogLevel.Information, Message = "Preview cache over its cap: least recently opened removed, {Bytes} B left")]
    private static partial void LogEvicted(ILogger logger, long bytes);

    [LoggerMessage(EventId = 892, Level = LogLevel.Warning, Message = "Conversion queue run failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
