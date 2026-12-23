namespace CampusPulse.Domain.CampusVirtual;

/// <summary>How converting one file's content went: a PDF, a failure of LibreOffice's (retried as
/// <see cref="DocumentPreview.MayRetry"/> says), or a file it isn't tried on (password-protected).</summary>
public enum PreviewOutcome
{
    Ready,
    Failed,
    Unsupported,
}

/// <summary>
/// The PDF of one file content, by the SHA-256 of its bytes and its type together (CampusPulse-ro/api#86, UX spec 04 §4.3; #245):
/// converted once and shared by every student whose own course contents list a file of that type with those bytes (the file proxy's check, per student,
/// stays). The PDF itself is on disk in the converter's cache (no backup); this row is its index, with the LibreOffice
/// build that made it or failed, and when it was last opened (the cache drops the least recently used past its cap).
/// A student's own file (a hand-in, its feedback: <see cref="UserId"/>) is kept a day, as an upload is, and goes with their
/// account; a course's holds no student's data.
/// </summary>
public sealed class DocumentPreview
{
    public const int ReasonMaxLength = 32;
    public const int VersionMaxLength = 64;

    /// <summary>When a file LibreOffice crashed on, or took too long for, is tried again: a busy server does that too.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    private DocumentPreview()
    {
    }

    public DocumentPreview(byte[] sha256, PreviewOutcome outcome, string? reason, long? pdfBytes, string? converterVersion, DateTimeOffset now,
        Guid? userId = null)
    {
        Sha256 = sha256;
        UserId = userId;
        Outcome = outcome;
        Reason = reason;
        PdfBytes = pdfBytes;
        ConverterVersion = converterVersion;
        ConvertedAt = now;
        LastUsedAt = now;
    }

    public byte[] Sha256 { get; private set; } = [];

    /// <summary>The student whose own file it was first asked for; null once a course's file has this content.</summary>
    public Guid? UserId { get; private set; }

    public PreviewOutcome Outcome { get; private set; }

    /// <summary>Why it failed (<c>load</c>, <c>crash</c>, <c>timeout</c>) or isn't tried (<c>passwordProtected</c>).</summary>
    public string? Reason { get; private set; }

    public long? PdfBytes { get; private set; }

    public string? ConverterVersion { get; private set; }

    public DateTimeOffset ConvertedAt { get; private set; }

    public DateTimeOffset LastUsedAt { get; private set; }

    /// <summary>Whether a failure may be tried again: LibreOffice changed (<paramref name="version"/>; null: not known), or it
    /// crashed or took too long over a day ago. One that couldn't read the file (<c>load</c>) needs another LibreOffice.</summary>
    public bool MayRetry(string? version, DateTimeOffset now) => Outcome == PreviewOutcome.Failed
        && ((version is not null && version != ConverterVersion) || (Reason is "timeout" or "crash" && now - ConvertedAt >= RetryAfter));
}

/// <summary>
/// What a Campus Virtual file's bytes were when the converter last fetched them: its source key (the SHA-256 of its URL,
/// modified time and size, as Campus Virtual lists it) → the key of its content's <see cref="DocumentPreview"/>. A file that
/// changes on Campus Virtual lists a new modified time, so a new key. A file Campus Virtual gives no modified time for (linked in a
/// text) has a key per student, trusted for minutes after <see cref="SeenAt"/>. Goes with its content's preview.
/// </summary>
public sealed class CampusVirtualFileContent
{
    private CampusVirtualFileContent()
    {
    }

    public CampusVirtualFileContent(byte[] sourceKey, byte[] sha256, long size, DateTimeOffset now)
    {
        SourceKey = sourceKey;
        Sha256 = sha256;
        Size = size;
        SeenAt = now;
    }

    public byte[] SourceKey { get; private set; } = [];

    public byte[] Sha256 { get; private set; } = [];

    public long Size { get; private set; }

    public DateTimeOffset SeenAt { get; private set; }
}

/// <summary>What is converted: the preview of a Campus Virtual file, or a student's own file to PDF (before handing it in).</summary>
public enum ConversionKind
{
    Preview,
    Upload,
}

/// <summary>Where a conversion is: waiting its turn, converting, done (<see cref="Ready"/>), or not done
/// (<see cref="Failed"/>: LibreOffice; <see cref="Unsupported"/>: not tried; <see cref="Unavailable"/>: the converter or the
/// file couldn't be reached).</summary>
public enum ConversionState
{
    Queued,
    Converting,
    Ready,
    Failed,
    Unsupported,
    Unavailable,
}

/// <summary>
/// A conversion asked for by a student (the converter's queue, one at a time, in the order asked). A preview's job goes once
/// its outcome is in <see cref="DocumentPreview"/> (a passing failure stays a few minutes, so a student polling sees it);
/// an upload's job keeps the student's own file and its PDF on disk until <see cref="ExpiresAt"/> (24 hours), never
/// shared. Under the student's account, deleted with it.
/// </summary>
public sealed class DocumentConversion
{
    public const int NameMaxLength = 255;
    public const int ExtensionMaxLength = 8;
    public const int ReasonMaxLength = 32;

    private DocumentConversion()
    {
    }

    public DocumentConversion(Guid id, Guid userId, ConversionKind kind, byte[]? sourceKey, Guid? fileId, string sourceName, string extension,
        long? sourceBytes, DateTimeOffset now, DateTimeOffset expiresAt)
    {
        Id = id;
        UserId = userId;
        Kind = kind;
        SourceKey = sourceKey;
        FileId = fileId;
        SourceName = sourceName.Length <= NameMaxLength ? sourceName : sourceName[..NameMaxLength];
        Extension = extension;
        SourceBytes = sourceBytes;
        State = ConversionState.Queued;
        RequestedAt = now;
        ExpiresAt = expiresAt;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public ConversionKind Kind { get; private set; }

    /// <summary>A preview's source (<see cref="CampusVirtualFileContent.SourceKey"/>): one job per source at a time.</summary>
    public byte[]? SourceKey { get; private set; }

    /// <summary>A preview's file, the student's own file id (the file proxy's row), to fetch it with their connection.</summary>
    public Guid? FileId { get; private set; }

    public string SourceName { get; private set; } = "";

    /// <summary>The type the converter is told (the file's extension, lower case).</summary>
    public string Extension { get; private set; } = "";

    public long? SourceBytes { get; private set; }

    public ConversionState State { get; private set; }

    public string? Reason { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>An upload's PDF, when ready.</summary>
    public long? PdfBytes { get; private set; }

    public void Started(DateTimeOffset now)
    {
        State = ConversionState.Converting;
        StartedAt = now;
    }

    /// <summary>Back in the queue (the converter was busy with another environment's file, or the API restarted).</summary>
    public void Requeued()
    {
        State = ConversionState.Queued;
        StartedAt = null;
    }

    public void Finished(ConversionState state, string? reason, long? pdfBytes, DateTimeOffset now, DateTimeOffset? expiresAt = null)
    {
        State = state;
        Reason = reason is { Length: > ReasonMaxLength } ? reason[..ReasonMaxLength] : reason;
        PdfBytes = pdfBytes;
        FinishedAt = now;
        ExpiresAt = expiresAt ?? ExpiresAt;
    }
}
