using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The <c>Converter</c> configuration section (CampusPulse-ro/api#86, UX spec 04 §4.3): the office-file converter, a
/// sandboxed LibreOffice the Pi runs one file at a time (<c>deploy/pi/campuspulse-convert.py</c>, reached on
/// <see cref="Endpoint"/>), and where its PDFs are kept (<see cref="CacheDirectory"/>, in no backup). Off (previews and
/// conversions answer 503 <c>conversion-unavailable</c>) unless both are set.
/// </summary>
public sealed class DocumentConverterOptions
{
    public const string Section = "Converter";

    /// <summary>The converter's socket, <c>host:port</c> (on the Pi <c>127.0.0.1:5096</c>, systemd's
    /// <c>campuspulse-convert.socket</c>).</summary>
    public string? Endpoint { get; set; }

    /// <summary>The PDFs and students' own files in conversion (on the Pi the service's own <c>CacheDirectory=</c>).</summary>
    public string? CacheDirectory { get; set; }

    /// <summary>The most the cached previews take; past it the least recently opened go.</summary>
    public long CacheMaxBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>The largest file converted (bigger: <c>unsupported</c>, <c>tooBig</c>).</summary>
    public long MaxSourceBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>One conversion's time from the request to the PDF (LibreOffice itself gets 60 s).</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>How long a student's own converted file is kept.</summary>
    public int UploadHours { get; set; } = 24;

    /// <summary>The most a student may have waiting or converting at once (previews and their own files): one student's
    /// pile doesn't hold up everyone's previews (the queue converts one file at a time).</summary>
    public int MaxPendingPerStudent { get; set; } = 5;

    /// <summary>The most of their own files a student may have kept (until each expires).</summary>
    public int MaxUploadsPerStudent { get; set; } = 10;

    /// <summary>The most every student's own files take together (waiting ones and PDFs).</summary>
    public long UploadsMaxBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    public bool Enabled => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(CacheDirectory);
}

/// <summary>What the converter answered: a PDF; a failure of LibreOffice's (<see cref="Reason"/>: <c>load</c>, <c>crash</c>,
/// <c>timeout</c>); a refusal (a type or size it doesn't take); busy with another file (another environment's: try again
/// soon); or off (nothing listens).</summary>
public enum ConverterOutcome
{
    Ok,
    Failed,
    Refused,
    Busy,
    Off,
}

/// <summary>The converter's answer: its outcome, why, the LibreOffice build that answered, the PDF's size.</summary>
public sealed record ConverterAnswer(ConverterOutcome Outcome, string? Reason = null, string? Version = null, long PdfBytes = 0);

/// <summary>The office-file converter (<see cref="TcpDocumentConverter"/>; tests use their own).</summary>
public interface IDocumentConverter
{
    /// <summary>The LibreOffice build it runs, or null when it can't be reached.</summary>
    Task<string?> VersionAsync(CancellationToken cancellationToken);

    /// <summary>Converts the file at <paramref name="sourcePath"/>, of <paramref name="type"/> (its extension), into a PDF at
    /// <paramref name="pdfPath"/>.</summary>
    Task<ConverterAnswer> ConvertAsync(string type, string sourcePath, string pdfPath, CancellationToken cancellationToken);
}

/// <summary>
/// The converter over its socket (<c>deploy/pi/campuspulse-convert.py</c> has the protocol): it greets a connection it
/// takes with <c>READY</c>; then a header line and the file's bytes; back a header line and the PDF's. systemd runs one
/// conversion at a time across stage and prod: a connection it turns away (another runs) closes without the greeting,
/// which is <see cref="ConverterOutcome.Busy"/>; nothing listening is <see cref="ConverterOutcome.Off"/>. A converter that
/// took the file and closed without an answer was killed (its memory or time limit): <c>crash</c>, a failure of that file.
/// </summary>
public sealed class TcpDocumentConverter(IOptions<DocumentConverterOptions> options) : IDocumentConverter
{
    private const int MaxHeaderBytes = 200;

    /// <summary>How long asking for the version may take.</summary>
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);

    public async Task<string?> VersionAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(VersionTimeout);
        try
        {
            var (client, _) = await OpenAsync(timeout.Token);
            if (client is null)
            {
                return null;
            }

            using (client)
            {
                var stream = client.GetStream();
                await stream.WriteAsync("VERSION\n"u8.ToArray(), timeout.Token);
                return await ReadHeaderAsync(stream, timeout.Token) is ["VERSION", var version] ? version : null;
            }
        }
        catch (Exception e) when (e is IOException or SocketException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    public async Task<ConverterAnswer> ConvertAsync(string type, string sourcePath, string pdfPath, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
        try
        {
            var (client, outcome) = await OpenAsync(timeout.Token);
            if (client is null)
            {
                return new ConverterAnswer(outcome);
            }

            using var _ = client;
            var stream = client.GetStream();
            try
            {
                await using var source = File.OpenRead(sourcePath);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"CONVERT {type} {source.Length}\n")),
                    timeout.Token);
                await source.CopyToAsync(stream, timeout.Token);
            }
            catch (IOException)
            {
                // It stopped reading: a refusal it sent first (read below), or it was killed.
            }

            string[]? header;
            try
            {
                header = await ReadHeaderAsync(stream, timeout.Token);
            }
            catch (IOException)
            {
                header = null;
            }

            switch (header)
            {
                case null:
                    return new ConverterAnswer(ConverterOutcome.Failed, "crash");
                case ["OK", var length, var version] when long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes):
                    await using (var pdf = new FileStream(pdfPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var left = bytes;
                        var buffer = new byte[81920];
                        while (left > 0)
                        {
                            int read;
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), timeout.Token);
                            }
                            catch (IOException)
                            {
                                read = 0;
                            }

                            if (read == 0)
                            {
                                // Cut short: killed while sending it.
                                return new ConverterAnswer(ConverterOutcome.Failed, "crash", version);
                            }

                            await pdf.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                            left -= read;
                        }
                    }

                    return new ConverterAnswer(ConverterOutcome.Ok, null, version, bytes);
                case ["FAILED", var reason, var version]:
                    return new ConverterAnswer(ConverterOutcome.Failed, reason, version);
                case ["REFUSED", var reason]:
                    return new ConverterAnswer(ConverterOutcome.Refused, reason);
                default:
                    return new ConverterAnswer(ConverterOutcome.Failed, "protocol");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConverterAnswer(ConverterOutcome.Failed, "timeout");
        }
        catch (SocketException)
        {
            return new ConverterAnswer(ConverterOutcome.Busy);
        }
    }

    /// <summary>A connection the converter took (it greeted it); else null and why: <see cref="ConverterOutcome.Off"/>
    /// (nothing listens) or <see cref="ConverterOutcome.Busy"/> (turned away: closed without the greeting).</summary>
    private async Task<(TcpClient? Client, ConverterOutcome Outcome)> OpenAsync(CancellationToken cancellationToken)
    {
        var client = await ConnectAsync(cancellationToken);
        if (client is null)
        {
            return (null, ConverterOutcome.Off);
        }

        try
        {
            if (await ReadHeaderAsync(client.GetStream(), cancellationToken) is ["READY"])
            {
                return (client, ConverterOutcome.Ok);
            }
        }
        catch (IOException)
        {
        }
        catch
        {
            client.Dispose();
            throw;
        }

        client.Dispose();
        return (null, ConverterOutcome.Busy);
    }

    /// <summary>A connection to the converter, or null when nothing listens there. One that doesn't connect within 5 s
    /// throws a <see cref="SocketException"/> (busy, not a failure of the file).</summary>
    private async Task<TcpClient?> ConnectAsync(CancellationToken cancellationToken)
    {
        var endpoint = options.Value.Endpoint ?? throw new InvalidOperationException("The converter isn't configured.");
        var colon = endpoint.LastIndexOf(':');
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connect.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(endpoint[..colon], int.Parse(endpoint[(colon + 1)..], CultureInfo.InvariantCulture), connect.Token);
            return client;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
        {
            client.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>The answer's header line as words; null when the connection closed before one.</summary>
    private static async Task<string[]?> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (line.Count < MaxHeaderBytes)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                return null;
            }

            if (one[0] == (byte)'\n')
            {
                return Encoding.ASCII.GetString([.. line]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }

            line.Add(one[0]);
        }

        return [];
    }
}

/// <summary>Office files: which the converter takes, and which can't be opened without a password.</summary>
public static class OfficeFiles
{
    /// <summary>Previews (UX spec 04 §4.1): documents, slides and sheets (a sheet's PDF is its print layout).</summary>
    public static readonly IReadOnlySet<string> PreviewTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "doc", "docx", "odt", "rtf", "ppt", "pptx", "odp", "xls", "xlsx", "ods",
    };

    /// <summary>A student's own file to PDF before handing it in (UX spec 05 §5.5): documents and slides.</summary>
    public static readonly IReadOnlySet<string> UploadTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "doc", "docx", "odt", "rtf", "ppt", "pptx", "odp",
    };

    private static readonly HashSet<string> OfficeOpenXml = new(StringComparer.Ordinal) { "docx", "xlsx", "pptx" };
    private static readonly HashSet<string> OpenDocument = new(StringComparer.Ordinal) { "odt", "ods", "odp" };

    /// <summary>A file name's type: its extension, lower case, without the dot (null without one).</summary>
    public static string? TypeOf(string name)
    {
        var dot = name.LastIndexOf('.');
        var type = dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : null;
        return type is { Length: <= Domain.CampusVirtual.DocumentConversion.ExtensionMaxLength } && type.All(char.IsAsciiLetterOrDigit) ? type : null;
    }

    /// <summary>Whether the file needs a password to open: an Office Open XML file Office encrypted is an OLE container, not
    /// a ZIP; an OpenDocument file's manifest lists its encryption. (Older binary files are left to LibreOffice, which fails
    /// on them.)</summary>
    public static bool IsPasswordProtected(string path, string type)
    {
        if (OfficeOpenXml.Contains(type))
        {
            Span<byte> magic = stackalloc byte[4];
            using var file = File.OpenRead(path);
            return file.Read(magic) == 4 && magic.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0 });
        }

        if (OpenDocument.Contains(type))
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                if (zip.GetEntry("META-INF/manifest.xml") is not { Length: < 1024 * 1024 } manifest)
                {
                    return false;
                }

                using var reader = new StreamReader(manifest.Open());
                return reader.ReadToEnd().Contains("encryption-data", StringComparison.Ordinal);
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        return false;
    }
}
