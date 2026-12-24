using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>A converter that answers as the Pi's would, without LibreOffice: a small PDF naming what it got, or the answer a
/// test set; every call kept.</summary>
public sealed class FakeConverter : IDocumentConverter
{
    private readonly List<string> _converted = [];

    public string Version { get; set; } = "680(Build:1)/1795957260";

    /// <summary>The next answers, in order (empty: a PDF).</summary>
    public Queue<ConverterAnswer> Next { get; } = new();

    /// <summary>Thrown by the next conversion instead of an answer (something of ours failing: the disk, the database).</summary>
    public Exception? ThrowOnce { get; set; }

    /// <summary>While set and not done, a conversion waits on it (to hold a job converting).</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Done once a conversion waits on <see cref="Gate"/> (its file fetched and hashed).</summary>
    public TaskCompletionSource AtGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Converted
    {
        get
        {
            lock (_converted)
            {
                return [.. _converted];
            }
        }
    }

    public Task<string?> VersionAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(Version);

    public async Task<ConverterAnswer> ConvertAsync(string type, string sourcePath, string pdfPath, CancellationToken cancellationToken)
    {
        if (Gate is { } gate)
        {
            AtGate.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        lock (_converted)
        {
            _converted.Add(type);
            if (ThrowOnce is { } failure)
            {
                ThrowOnce = null;
                throw failure;
            }
        }

        ConverterAnswer? next = null;
        lock (Next)
        {
            if (Next.Count > 0)
            {
                next = Next.Dequeue();
            }
        }

        if (next is not null)
        {
            return next with { Version = next.Version ?? (next.Outcome is ConverterOutcome.Ok or ConverterOutcome.Failed ? Version : null) };
        }

        var pdf = Encoding.ASCII.GetBytes($"%PDF-1.4\n% from a {type} of {new FileInfo(sourcePath).Length} bytes\n%%EOF\n");
        await File.WriteAllBytesAsync(pdfPath, pdf, cancellationToken);
        return new ConverterAnswer(ConverterOutcome.Ok, null, Version, pdf.Length);
    }
}

/// <summary>Office files and the converter's socket, without the API.</summary>
public sealed class DocumentConverterTests
{
    private static string Temp(string name, byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cp-{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public void Types_come_from_the_name_and_password_protection_from_the_bytes()
    {
        Assert.Equal(["pptx", "docx", null, null, "odt"], new[] { "Lecture 3 - Slides.PPTX", "a.b.docx", "noextension", "trailing.", "x.odt" }.Select(OfficeFiles.TypeOf));
        Assert.Contains("xlsx", OfficeFiles.PreviewTypes);
        Assert.DoesNotContain("xlsx", OfficeFiles.UploadTypes); // a sheet's PDF reads badly: not for handing in (UX spec 05 §5.5)

        // Office encrypts an Office Open XML file into an OLE container; a plain one is a ZIP.
        var locked = Temp("locked.docx", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]);
        var plain = Temp("plain.docx", Zip(("[Content_Types].xml", "<Types/>")));
        var lockedOdt = Temp("locked.odt", Zip(("META-INF/manifest.xml", "<manifest:file-entry><manifest:encryption-data/></manifest:file-entry>")));
        var plainOdt = Temp("plain.odt", Zip(("META-INF/manifest.xml", "<manifest:file-entry/>")));
        var notZip = Temp("broken.odt", [1, 2, 3]);
        try
        {
            Assert.True(OfficeFiles.IsPasswordProtected(locked, "docx"));
            Assert.False(OfficeFiles.IsPasswordProtected(plain, "docx"));
            Assert.True(OfficeFiles.IsPasswordProtected(lockedOdt, "odt"));
            Assert.False(OfficeFiles.IsPasswordProtected(plainOdt, "odt"));
            Assert.False(OfficeFiles.IsPasswordProtected(notZip, "odt")); // LibreOffice's to judge
            Assert.False(OfficeFiles.IsPasswordProtected(locked, "doc")); // older binary files are OLE anyway
        }
        finally
        {
            foreach (var path in new[] { locked, plain, lockedOdt, plainOdt, notZip })
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>A stand-in for campuspulse-convert.py on a local port: greets, reads the header and the file, answers as
    /// told, closes.</summary>
    private static async Task<(int Port, Task<string> Header)> ServeOnceAsync(Func<string, NetworkStream, Task> answer, bool closeAtOnce = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var header = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var stream = client.GetStream();
            if (closeAtOnce)
            {
                return ""; // as systemd does with a connection past MaxConnections: no greeting
            }

            await stream.WriteAsync("READY\n"u8.ToArray());

            var line = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one) == 1 && one[0] != '\n')
            {
                line.Append((char)one[0]);
            }

            var words = line.ToString().Split(' ');
            if (words is ["CONVERT", _, var size])
            {
                var left = long.Parse(size);
                var buffer = new byte[4096];
                while (left > 0)
                {
                    left -= await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)));
                }
            }

            await answer(line.ToString(), stream);
            return line.ToString();
        });
        return (port, header);
    }

    private static TcpDocumentConverter Converter(int port) =>
        new(Options.Create(new DocumentConverterOptions { Endpoint = $"127.0.0.1:{port}", CacheDirectory = Path.GetTempPath(), TimeoutSeconds = 20 }));

    [Fact]
    public async Task The_socket_protocol_gives_the_pdf_or_why_not()
    {
        var source = Temp("slides.pptx", Encoding.ASCII.GetBytes("PK fake slides"));
        var pdfPath = source + ".pdf";
        try
        {
            var (port, header) = await ServeOnceAsync(async (_, stream) =>
                await stream.WriteAsync(Encoding.ASCII.GetBytes("OK 9 680(Build:1)/1\n%PDF-1.4\n")));
            var ok = await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None);
            Assert.Equal(new ConverterAnswer(ConverterOutcome.Ok, null, "680(Build:1)/1", 9), ok);
            Assert.Equal("CONVERT pptx 14", await header);
            Assert.Equal("%PDF-1.4\n", await File.ReadAllTextAsync(pdfPath));

            (port, _) = await ServeOnceAsync(async (_, stream) => await stream.WriteAsync(Encoding.ASCII.GetBytes("FAILED timeout 680(Build:1)/1\n")));
            Assert.Equal(new ConverterAnswer(ConverterOutcome.Failed, "timeout", "680(Build:1)/1"), await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None));

            (port, _) = await ServeOnceAsync(async (_, stream) => await stream.WriteAsync(Encoding.ASCII.GetBytes("REFUSED size\n")));
            Assert.Equal(ConverterOutcome.Refused, (await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None)).Outcome);

            (port, _) = await ServeOnceAsync((_, _) => Task.CompletedTask, closeAtOnce: true);
            Assert.Equal(ConverterOutcome.Busy, (await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None)).Outcome);

            // Killed after it took the file (its memory or time limit), or while sending the PDF: a failure of this file,
            // never "busy" (that would send it again and again).
            (port, _) = await ServeOnceAsync((_, _) => Task.CompletedTask);
            Assert.Equal(new ConverterAnswer(ConverterOutcome.Failed, "crash"), await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None));
            (port, _) = await ServeOnceAsync(async (_, stream) => await stream.WriteAsync(Encoding.ASCII.GetBytes("OK 900 680(Build:1)/1\n%PDF-1.4\n")));
            Assert.Equal(new ConverterAnswer(ConverterOutcome.Failed, "crash", "680(Build:1)/1"),
                await Converter(port).ConvertAsync("pptx", source, pdfPath, CancellationToken.None));

            (port, _) = await ServeOnceAsync(async (_, stream) => await stream.WriteAsync(Encoding.ASCII.GetBytes("VERSION 680(Build:1)/1\n")));
            Assert.Equal("680(Build:1)/1", await Converter(port).VersionAsync(CancellationToken.None));

            // Nothing listening: off.
            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            var closed = ((IPEndPoint)free.LocalEndpoint).Port;
            free.Stop();
            Assert.Equal(ConverterOutcome.Off, (await Converter(closed).ConvertAsync("pptx", source, pdfPath, CancellationToken.None)).Outcome);
            Assert.Null(await Converter(closed).VersionAsync(CancellationToken.None));
        }
        finally
        {
            File.Delete(source);
            File.Delete(pdfPath);
        }
    }
}

/// <summary>Previews of the lab's office files and conversions of a student's own, through the API with a fake converter
/// (the queue runs as it does on the Pi, in the app's background).</summary>
public sealed class CampusVirtualConversionsTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>, IDisposable
{
    private const string Pptx = "/webservice/pluginfile.php/74/mod_resource/content/0/Lecture%203%20-%20Slides.pptx?forcedownload=1";
    private const string Docx = "/webservice/pluginfile.php/76/mod_resource/content/0/report%20template.docx?forcedownload=1";
    private const string Xlsx = "/webservice/pluginfile.php/78/mod_resource/content/0/lab%20results.xlsx?forcedownload=1";

    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"cp-conversions-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_cache))
        {
            Directory.Delete(_cache, recursive: true);
        }
    }

    private (CampusVirtualApp App, FakeConverter Converter) Lab(long? cacheMaxBytes = null, DateTimeOffset? clock = null, bool enabled = true,
        Dictionary<string, string>? more = null, Action<IServiceCollection>? services = null)
    {
        // Previews are shared by content (no student in them), and every test lists the lab's same files: each test starts
        // without what an earlier one converted (this class's tests run one at a time).
        using (var db = factory.CreateDbContext())
        {
            db.Database.ExecuteSqlRaw("DELETE FROM document_conversions; DELETE FROM document_previews; DELETE FROM campus_virtual_file_contents;");
        }

        var converter = new FakeConverter();
        var settings = new Dictionary<string, string>();
        if (enabled)
        {
            settings["Converter:Endpoint"] = "127.0.0.1:5096";
            settings["Converter:CacheDirectory"] = _cache;
        }

        if (cacheMaxBytes is { } cap)
        {
            settings["Converter:CacheMaxBytes"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        foreach (var (key, value) in more ?? [])
        {
            settings[key] = value;
        }

        var app = new CampusVirtualApp(factory, settings: settings, baseUrl: LabFixtures.Site, clockStart: clock,
            services: collection =>
            {
                collection.AddSingleton<IDocumentConverter>(converter);
                services?.Invoke(collection);
            });
        LabFixtures.Use(app.Moodle);
        app.Moodle.FileBytes[Pptx] = ("PK\u0003\u0004 the lecture's slides"u8.ToArray(), "application/vnd.openxmlformats-officedocument.presentationml.presentation");
        app.Moodle.FileBytes[Docx] = ("PK\u0003\u0004 a report template"u8.ToArray(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        return (app, converter);
    }

    /// <summary>The student's own file ids, by name, from course C1's contents (which registers them for the student).</summary>
    private static async Task<Dictionary<string, Guid>> FilesAsync(CampusVirtualApp app, CampusVirtualApp.Student student)
    {
        var contents = await app.Read<JsonElement>(await app.Get(student, "/me/campus-virtual/courses/3/contents"));
        var found = new Dictionary<string, Guid>();
        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("fileId", out var id) && element.TryGetProperty("name", out var name) && id.ValueKind == JsonValueKind.String)
                {
                    found.TryAdd(name.GetString()!, id.GetGuid());
                }

                foreach (var property in element.EnumerateObject())
                {
                    Walk(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item);
                }
            }
        }

        Walk(contents);
        return found;
    }

    /// <summary>Asks again until the answer isn't 202 (the queue runs in the app's background).</summary>
    private static async Task<HttpResponseMessage> UntilDoneAsync(Func<Task<HttpResponseMessage>> ask)
    {
        var until = DateTime.UtcNow + Patience.Long;
        while (true)
        {
            var response = await ask();
            if (response.StatusCode != HttpStatusCode.Accepted || DateTime.UtcNow > until)
            {
                return response;
            }

            await Task.Delay(50);
        }
    }

    private static Task<HttpResponseMessage> Send(CampusVirtualApp app, CampusVirtualApp.Student student, HttpMethod method, string path) =>
        app.Accounts.Send(method, path, bearer: student.AccessToken);

    [PostgresFact]
    public async Task A_file_is_converted_once_and_its_pdf_served_to_every_student_who_has_it()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];

        // Not asked yet: 404; asked: 202 queued, then ready.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(ana, $"/me/campus-virtual/files/{slides}/preview")).StatusCode);
        var asked = await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview");
        Assert.True(asked.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK, $"{asked.StatusCode} {await asked.Content.ReadAsStringAsync()}");
        if (asked.StatusCode == HttpStatusCode.Accepted)
        {
            Assert.Equal("2", asked.Headers.GetValues("Retry-After").Single());
            var status = (await asked.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!;
            Assert.True(status.State is ConversionState.Queued or ConversionState.Converting);
        }

        var pdf = await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{slides}/preview"));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", pdf.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Lecture 3 - Slides.pdf", pdf.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal((true, true), (pdf.Headers.CacheControl!.Private, pdf.Headers.CacheControl.NoStore));
        Assert.StartsWith("%PDF-1.4\n% from a pptx of 25 bytes", await pdf.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // pdf.js reads by ranges.
        var range = new HttpRequestMessage(HttpMethod.Get, $"/me/campus-virtual/files/{slides}/preview");
        range.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ana.AccessToken);
        range.Headers.Range = new RangeHeaderValue(0, 3);
        var part = await app.Accounts.Client.SendAsync(range);
        Assert.Equal((HttpStatusCode.PartialContent, "%PDF"), (part.StatusCode, await part.Content.ReadAsStringAsync()));

        // Another student with the same file: theirs at once, no second conversion. The hash is never shown.
        var bogdan = await app.ConnectedStudent(moodleUserId: 3);
        var theirs = (await FilesAsync(app, bogdan))["Lecture 3 - Slides.pptx"];
        Assert.NotEqual(slides, theirs);
        var ready = await Send(app, bogdan, HttpMethod.Post, $"/me/campus-virtual/files/{theirs}/preview");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(ConversionState.Ready, (await ready.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.State);
        Assert.Equal(["pptx"], converter.Converted);
        Assert.NotEqual(pdf.Headers.ETag, (await app.Get(bogdan, $"/me/campus-virtual/files/{theirs}/preview")).Headers.ETag);

        // A file id the student wasn't given.
        var carla = await app.ConnectedStudent(moodleUserId: 3);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(app, carla, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(carla, $"/me/campus-virtual/files/{slides}/preview")).StatusCode);

        // The bytes were fetched once, with the asking student's token.
        Assert.Equal([ana.MoodleToken], app.Moodle.CallsOf("webservice_pluginfile").Where(c => c.Fields["path"] == Pptx).Select(c => c.Token));
    }

    [PostgresFact]
    public async Task What_isnt_converted_says_why()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var files = await FilesAsync(app, ana);
        async Task<(HttpStatusCode, string?, string?)> Problem(HttpResponseMessage response)
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
            return (status, type, body.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
        }

        // A PDF needs no conversion.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-unsupported", "type"),
            await Problem(await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{files["Lecture 1 - Introduction.pdf"]}/preview")));

        // Password-protected: an OLE container where a ZIP should be.
        app.Moodle.FileBytes[Docx] = ([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3], "application/octet-stream");
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{files["report template.docx"]}/preview");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-unsupported", "passwordProtected"),
            await Problem(await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{files["report template.docx"]}/preview"))));

        // LibreOffice failed: the same answer until LibreOffice changes, then converted again.
        app.Moodle.FileBytes[Xlsx] = ("PK\u0003\u0004 a sheet"u8.ToArray(), "application/octet-stream");
        converter.Next.Enqueue(new ConverterAnswer(ConverterOutcome.Failed, "load"));
        var sheet = files["lab results.xlsx"];
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{sheet}/preview");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-failed", "load"),
            await Problem(await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{sheet}/preview"))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-failed", "load"),
            await Problem(await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{sheet}/preview")));
        Assert.Equal(["xlsx"], converter.Converted);

        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(async () =>
        {
            converter.Version = "690(Build:2)/1797000000"; // the package was upgraded (the worker learns it from its next answer)
            await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{files["Lecture 3 - Slides.pptx"]}/preview");
            return await app.Get(ana, $"/me/campus-virtual/files/{files["Lecture 3 - Slides.pptx"]}/preview");
        })).StatusCode);
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{sheet}/preview");
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{sheet}/preview"))).StatusCode);
        Assert.Equal(["xlsx", "pptx", "xlsx"], converter.Converted);
    }

    [PostgresFact]
    public async Task A_job_that_fails_on_our_side_ends_unavailable_not_converting_forever()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];
        converter.ThrowOnce = new IOException("No space left on device");
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview");
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{slides}/preview")));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "conversion-unavailable", "error"), (status, type, body.GetProperty("reason").GetString()));

        // A passing failure: asked again once it passed, converted.
        app.Accounts.Clock.Advance(DocumentConversions.PassingFailure + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{slides}/preview"))).StatusCode);
        Assert.Equal(["pptx", "pptx"], converter.Converted);
    }

    [PostgresFact]
    public async Task A_busy_converter_doesnt_make_the_file_fetched_again()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];
        converter.Next.Enqueue(new ConverterAnswer(ConverterOutcome.Busy)); // the other environment's file
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview");
        var pdf = await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{slides}/preview"));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal(["pptx", "pptx"], converter.Converted);
        Assert.Single(app.Moodle.CallsOf("webservice_pluginfile"), c => c.Fields["path"].Contains("Slides.pptx", StringComparison.Ordinal));

        // The kept file goes with the job (the worker clears its work a moment after the PDF is served).
        var until = DateTime.UtcNow + Patience.Long;
        while (Directory.GetFiles(Path.Combine(_cache, "work")).Length > 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(_cache, "work")));
    }

    /// <summary>Holds the first command, once armed, that <paramref name="matches"/>, until released.</summary>
    private sealed class HoldOneRead(Func<string, bool> matches) : DbCommandInterceptor
    {
        private int _armed;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>
    /// A poll held before one of its reads (the job's, the preview's) while the worker keeps the PDF and removes the job:
    /// whichever it is held before, it answers the PDF, never "not asked" (a 404: CampusPulse-ro/api#124).
    /// </summary>
    [PostgresTheory]
    [InlineData("document_conversions", "source_key =")]
    [InlineData("document_previews", "sha256 =")]
    public async Task A_conversion_ending_between_a_polls_reads_is_the_pdf_never_a_404(string table, string filter)
    {
        var hold = new HoldOneRead(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && sql.Contains($"FROM {table}", StringComparison.Ordinal) && sql.Contains(filter, StringComparison.Ordinal));
        var (app, converter) = Lab(services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];
        converter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview")).StatusCode);
        await converter.AtGate.Task.WaitAsync(Patience.Long); // fetched and hashed: only converting and keeping are left

        hold.Arm();
        var poll = app.Get(ana, $"/me/campus-virtual/files/{slides}/preview");
        await hold.Reached.Task.WaitAsync(Patience.Long);
        converter.Gate.SetResult();
        await using (var db = factory.CreateDbContext())
        {
            var until = DateTime.UtcNow + Patience.Long;
            while (await db.DocumentConversions.AnyAsync() && DateTime.UtcNow < until)
            {
                await Task.Delay(25);
            }

            Assert.False(await db.DocumentConversions.AnyAsync()); // converted, kept, and the job gone
        }

        hold.Release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await poll).StatusCode);
    }

    [PostgresFact]
    public async Task A_student_has_at_most_so_many_files_waiting_and_kept()
    {
        var (app, converter) = Lab(more: new() { ["Converter:MaxPendingPerStudent"] = "1", ["Converter:MaxUploadsPerStudent"] = "2" });
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];
        async Task<(HttpStatusCode, string?, string?, string?)> Refusal(HttpResponseMessage response)
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(response);
            return (status, type, body.TryGetProperty("reason", out var reason) ? reason.GetString() : null, response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // One waiting (held converting): nothing more until it is done, neither a file of their own nor a preview.
        converter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await UploadAsync(app, ana, "one.docx", "PK\u0003\u0004 one"u8.ToArray());
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var firstId = (await first.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.Id;
        Assert.Equal((HttpStatusCode.TooManyRequests, "conversion-limit", "pending", "10"),
            await Refusal(await UploadAsync(app, ana, "two.docx", "PK\u0003\u0004 two"u8.ToArray())));
        Assert.Equal((HttpStatusCode.TooManyRequests, "conversion-limit", "pending", "10"),
            await Refusal(await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview")));
        var bogdan = await app.UptStudent(); // another student isn't held up by Ana's
        Assert.Equal(HttpStatusCode.Accepted, (await UploadAsync(app, bogdan, "his.docx", "PK\u0003\u0004 his"u8.ToArray())).StatusCode);

        converter.Gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{firstId}"))).StatusCode);
        var second = await UploadAsync(app, ana, "two.docx", "PK\u0003\u0004 two"u8.ToArray());
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var secondId = (await second.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.Id;
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{secondId}"))).StatusCode);

        // Two kept: a third waits for the oldest to expire (in a day).
        var (status, type, reason, retryAfter) = await Refusal(await UploadAsync(app, ana, "three.docx", "PK\u0003\u0004 three"u8.ToArray()));
        Assert.Equal((HttpStatusCode.TooManyRequests, "conversion-limit", "kept"), (status, type, reason));
        Assert.InRange(double.Parse(retryAfter!, System.Globalization.CultureInfo.InvariantCulture), 23 * 3600, 24 * 3600);
        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(HttpStatusCode.Accepted, (await UploadAsync(app, ana, "three.docx", "PK\u0003\u0004 three"u8.ToArray())).StatusCode);
    }

    [PostgresFact]
    public async Task Students_own_files_together_have_a_cap()
    {
        var (app, converter) = Lab(more: new() { ["Converter:UploadsMaxBytes"] = "2000" });
        using var __ = app;
        var ana = await app.UptStudent();
        var bogdan = await app.UptStudent();
        static byte[] Docx(int bytes) => [.. "PK\u0003\u0004"u8, .. new byte[bytes - 4]];

        // Ana's 1000 bytes wait (held converting): Bogdan's 800 don't fit beside them (the request's length counts).
        converter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hers = await UploadAsync(app, ana, "hers.docx", Docx(1000));
        Assert.Equal(HttpStatusCode.Accepted, hers.StatusCode);
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await UploadAsync(app, bogdan, "his.docx", Docx(800)));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "conversion-unavailable", "full"), (status, type, body.GetProperty("reason").GetString()));

        // Converted, hers takes only its PDF's room: his fits.
        converter.Gate.SetResult();
        var herId = (await hers.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.Id;
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{herId}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await UploadAsync(app, bogdan, "his.docx", Docx(800))).StatusCode);
    }

    [PostgresFact]
    public async Task A_preview_link_works_without_a_bearer_until_it_expires_and_counts_as_its_student()
    {
        var (app, _) = Lab();
        using var __ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var bogdan = await app.ConnectedStudent(moodleUserId: 3);
        var slides = (await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"];
        var client = app.Accounts.Client;

        // Only for the student's own file id.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Accounts.Post($"/me/campus-virtual/files/{slides}/preview/link", new { }, bogdan.AccessToken)).StatusCode);
        var link = await app.Read<CampusVirtualFileLink>(await app.Accounts.Post($"/me/campus-virtual/files/{slides}/preview/link", new { }, ana.AccessToken));
        Assert.StartsWith($"/campus-virtual/files/{slides}/preview?user={ana.Id:D}&exp=", link.Url, StringComparison.Ordinal);

        // It answers as GET …/preview does: nothing asked yet, then waiting, then the PDF (with ranges, as pdf.js reads it).
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(link.Url)).StatusCode);
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{slides}/preview");
        var pdf = await UntilDoneAsync(() => client.GetAsync(link.Url));
        Assert.Equal((HttpStatusCode.OK, "application/pdf"), (pdf.StatusCode, pdf.Content.Headers.ContentType?.MediaType));
        Assert.True(pdf.Headers.CacheControl is { Private: true, NoStore: true }, $"{pdf.Headers.CacheControl}");
        var part = new HttpRequestMessage(HttpMethod.Get, link.Url);
        part.Headers.Range = new RangeHeaderValue(0, 3);
        var partial = await client.SendAsync(part);
        Assert.Equal((HttpStatusCode.PartialContent, "%PDF"), (partial.StatusCode, await partial.Content.ReadAsStringAsync()));

        // Its requests count as Ana's (her files bucket), as a file link's do.
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = app.Accounts.App.Services };
        context.Request.Path = link.Url[..link.Url.IndexOf('?', StringComparison.Ordinal)];
        context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(link.Url[link.Url.IndexOf('?', StringComparison.Ordinal)..]);
        Assert.Equal(ana.Id, CampusVirtualFileLinks.SignedUserOf(context));

        // Altered (another file, another student) or forged: 404; past its expiry: 403.
        var bogdansSlides = (await FilesAsync(app, bogdan))["Lecture 3 - Slides.pptx"];
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(link.Url.Replace(slides.ToString(), bogdansSlides.ToString(), StringComparison.Ordinal))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(link.Url.Replace(ana.Id.ToString("D"), bogdan.Id.ToString("D"), StringComparison.Ordinal))).StatusCode);
        app.Accounts.Clock.Advance(TimeSpan.FromMinutes(10));
        var (status, type, _) = await CampusVirtualApp.ProblemOf(await client.GetAsync(link.Url));
        Assert.Equal((HttpStatusCode.Forbidden, "campus-virtual-link-expired"), (status, type));
    }

    [PostgresFact]
    public async Task Without_a_converter_previews_are_unavailable()
    {
        var (app, _) = Lab(enabled: false);
        using var __ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await Send(app, ana, HttpMethod.Post,
            $"/me/campus-virtual/files/{(await FilesAsync(app, ana))["Lecture 3 - Slides.pptx"]}/preview"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "conversion-unavailable", "off"), (status, type, body.GetProperty("reason").GetString()));
    }

    [PostgresFact]
    public async Task Past_its_cap_the_cache_drops_the_least_recently_opened()
    {
        var (app, converter) = Lab(cacheMaxBytes: 60);
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var files = await FilesAsync(app, ana);
        foreach (var name in new[] { "Lecture 3 - Slides.pptx", "report template.docx" })
        {
            await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{files[name]}/preview");
            Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{files[name]}/preview"))).StatusCode);
            app.Accounts.Clock.Advance(TimeSpan.FromHours(2)); // opened at different times
        }

        // Each PDF is about 50 bytes: the slides went when the report came; asking again converts them again.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(ana, $"/me/campus-virtual/files/{files["Lecture 3 - Slides.pptx"]}/preview")).StatusCode);
        Assert.Single(Directory.GetFiles(Path.Combine(_cache, "previews")));
        await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{files["Lecture 3 - Slides.pptx"]}/preview");
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/files/{files["Lecture 3 - Slides.pptx"]}/preview"))).StatusCode);
        Assert.Equal(["pptx", "docx", "pptx"], converter.Converted);
    }

    /// <summary>A file the student was given, registered as its place on Campus Virtual registers it (no modified time: linked in a
    /// text).</summary>
    private async Task<Guid> Given(CampusVirtualApp app, CampusVirtualApp.Student student, string url, DateTimeOffset? modifiedAt)
    {
        await using var db = factory.CreateDbContext();
        var id = CampusVirtualFiles.IdOf(student.Id, url);
        db.CampusVirtualFiles.Add(new CampusVirtualFile(id, student.Id, 3, url, Uri.UnescapeDataString(url[(url.LastIndexOf('/') + 1)..]), null, null, modifiedAt,
            app.Accounts.Clock.GetUtcNow()));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Asks for a file's preview and gives its PDF's text (or the problem's type), once the worker has put the job away. It keeps a preview first
    /// and removes its job a moment later: a test that moves the clock in between would find that job when it asks again, and get no new fetch.
    /// (A student asks again minutes later, when it is long gone.)</summary>
    private static async Task<string> PreviewOf(CampusVirtualApp app, CampusVirtualApp.Student student, Guid file)
    {
        var asked = await Send(app, student, HttpMethod.Post, $"/me/campus-virtual/files/{file}/preview");
        var preview = asked.IsSuccessStatusCode ? await ReadPreview(app, student, file) : (await CampusVirtualApp.ProblemOf(asked)).Type!;
        await using var scope = app.Accounts.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CampusPulseDbContext>();
        for (var until = DateTime.UtcNow + Patience.Long; DateTime.UtcNow < until
            && await db.DocumentConversions.AnyAsync(c => c.State == ConversionState.Queued || c.State == ConversionState.Converting);)
        {
            await Task.Delay(20);
        }

        return preview;
    }

    private static async Task<string> ReadPreview(CampusVirtualApp app, CampusVirtualApp.Student student, Guid file)
    {
        var pdf = await UntilDoneAsync(() => app.Get(student, $"/me/campus-virtual/files/{file}/preview"));
        return pdf.IsSuccessStatusCode ? (await pdf.Content.ReadAsStringAsync()).Split('\n')[1] : (await CampusVirtualApp.ProblemOf(pdf)).Type!;
    }

    /// <summary>A file linked in a text has no modified time (api#171): each student's preview comes from their own fetch, and a
    /// file the teacher replaced shows once the last fetch is minutes old.</summary>
    [PostgresFact]
    public async Task A_linked_files_preview_is_the_students_own_fetch_and_stays_current()
    {
        const string linked = "/webservice/pluginfile.php/90/mod_assign/intro/Cerinte.docx";
        var (app, converter) = Lab();
        using var _ = app;
        app.Moodle.FileBytes[linked] = ("PK one"u8.ToArray(), "application/octet-stream");
        var (ana, bogdan) = (await app.ConnectedStudent(moodleUserId: 3), await app.ConnectedStudent(moodleUserId: 3));
        var (anas, bogdans) = (await Given(app, ana, linked, null), await Given(app, bogdan, linked, null));
        Assert.Equal("% from a docx of 6 bytes", await PreviewOf(app, ana, anas));

        // Bogdan can't open the file: Ana's preview isn't his. Once he can, his own fetch finds the same content: not converted again.
        app.Moodle.FileBytes.Remove(linked);
        Assert.Equal("conversion-unavailable", await PreviewOf(app, bogdan, bogdans));
        app.Moodle.FileBytes[linked] = ("PK one"u8.ToArray(), "application/octet-stream");
        app.Accounts.Clock.Advance(DocumentConversions.PassingFailure);
        Assert.Equal("% from a docx of 6 bytes", await PreviewOf(app, bogdan, bogdans));
        Assert.Equal(["docx"], converter.Converted);

        // The teacher replaces it. A preview being read goes on; the next time it is asked for, it is the new one.
        app.Moodle.FileBytes[linked] = ("PK two, longer"u8.ToArray(), "application/octet-stream");
        app.Accounts.Clock.Advance(DocumentConversions.LinkedFileTrust);
        Assert.Equal("% from a docx of 6 bytes", await ReadPreview(app, ana, anas));
        Assert.Equal("% from a docx of 14 bytes", await PreviewOf(app, ana, anas));
        Assert.Equal(["docx", "docx"], converter.Converted);

        // It can't be fetched any more: said so, not the old one.
        app.Moodle.FileBytes.Remove(linked);
        app.Accounts.Clock.Advance(DocumentConversions.LinkedFileTrust);
        Assert.Equal("conversion-unavailable", await PreviewOf(app, ana, anas));
        Assert.Equal("conversion-unavailable", await ReadPreview(app, ana, anas));
    }

    /// <summary>A busy server's timeout doesn't cost everyone the preview until LibreOffice is upgraded (api#171).</summary>
    [PostgresFact]
    public async Task A_timeout_is_tried_again_after_a_day_and_a_file_that_doesnt_open_isnt()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        var files = await FilesAsync(app, ana);
        converter.Next.Enqueue(new ConverterAnswer(ConverterOutcome.Failed, "timeout"));
        converter.Next.Enqueue(new ConverterAnswer(ConverterOutcome.Failed, "load"));
        Assert.Equal("conversion-failed", await PreviewOf(app, ana, files["Lecture 3 - Slides.pptx"]));
        Assert.Equal("conversion-failed", await PreviewOf(app, ana, files["report template.docx"]));

        app.Accounts.Clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal("conversion-failed", await PreviewOf(app, ana, files["Lecture 3 - Slides.pptx"]));
        app.Accounts.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("% from a pptx of 25 bytes", await PreviewOf(app, ana, files["Lecture 3 - Slides.pptx"]));
        Assert.Equal("conversion-failed", await PreviewOf(app, ana, files["report template.docx"]));
        Assert.Equal(["pptx", "docx", "pptx"], converter.Converted);
    }

    /// <summary>The preview of a student's own hand-in goes after a day and with their account; one a course has too stays
    /// (api#171).</summary>
    [PostgresFact]
    public async Task The_preview_of_a_students_own_file_goes_after_a_day_and_with_the_account()
    {
        const string own = "/webservice/pluginfile.php/228/assignsubmission_file/submission_files/345/raport.docx";
        const string same = "/webservice/pluginfile.php/228/assignsubmission_file/submission_files/345/template.docx";
        var (app, _) = Lab();
        using var __ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        app.Moodle.FileBytes[own] = ("PK my report"u8.ToArray(), "application/octet-stream");
        app.Moodle.FileBytes[same] = app.Moodle.FileBytes[Docx]; // the course's template, handed in as it was
        var (raport, template) = (await Given(app, ana, own, app.Accounts.Clock.GetUtcNow()), await Given(app, ana, same, app.Accounts.Clock.GetUtcNow()));
        Assert.Equal("% from a docx of 12 bytes", await PreviewOf(app, ana, raport));
        var ofTemplate = await PreviewOf(app, ana, template);
        var worker = app.Accounts.App.Services.GetRequiredService<DocumentConversionWorker>();
        async Task<(int Rows, int Files, int Contents)> Kept()
        {
            await using var db = factory.CreateDbContext();
            return (await db.DocumentPreviews.CountAsync(), Directory.GetFiles(Path.Combine(_cache, "previews")).Length, await db.CampusVirtualFileContents.CountAsync());
        }

        Assert.Equal((2, 2, 2), await Kept());
        Assert.Equal(ofTemplate, await PreviewOf(app, ana, (await FilesAsync(app, ana))["report template.docx"])); // the course has it: the course's now

        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        await worker.CleanAsync(CancellationToken.None);
        Assert.Equal((1, 1, 2), await Kept()); // the template's, under both files
        Assert.Equal(ofTemplate, await ReadPreview(app, ana, template));

        Assert.Equal("% from a docx of 12 bytes", await PreviewOf(app, ana, raport));
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me", bearer: ana.AccessToken)).StatusCode);
        Assert.Equal((1, 2, 3), await Kept());
        app.Accounts.Clock.Advance(TimeSpan.FromHours(2));
        await worker.CleanAsync(CancellationToken.None);
        Assert.Equal((1, 1, 2), await Kept());
    }

    /// <summary>The same content under another extension says nothing about the original (api#245): an old Word file named
    /// <c>.docx</c> looks as if it had a password, and slides read as a document come out as something else.</summary>
    [PostgresFact]
    public async Task A_renamed_copy_has_a_preview_of_its_own()
    {
        const string folder = "/webservice/pluginfile.php/90/mod_forum/attachment/7/";
        var (app, converter) = Lab();
        using var _ = app;
        byte[] old = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3];
        var slides = "PK slides"u8.ToArray();
        foreach (var (name, bytes) in new[] { ("copy.docx", old), ("curs.doc", old), ("copy2.docx", slides), ("curs.pptx", slides), ("again.pptx", slides) })
        {
            app.Moodle.FileBytes[folder + name] = (bytes, "application/octet-stream");
        }

        var (ana, bogdan) = (await app.ConnectedStudent(moodleUserId: 3), await app.ConnectedStudent(moodleUserId: 3));
        async Task<string> Preview(CampusVirtualApp.Student student, string name) => await PreviewOf(app, student, await Given(app, student, folder + name, app.Accounts.Clock.GetUtcNow()));

        Assert.Equal("conversion-unsupported", await Preview(ana, "copy.docx"));
        Assert.Equal("% from a doc of 11 bytes", await Preview(bogdan, "curs.doc"));
        Assert.Equal("% from a docx of 9 bytes", await Preview(ana, "copy2.docx"));
        Assert.Equal("% from a pptx of 9 bytes", await Preview(bogdan, "curs.pptx"));
        Assert.Equal("% from a pptx of 9 bytes", await Preview(ana, "again.pptx"));
        Assert.Equal(["doc", "docx", "pptx"], converter.Converted); // the same content and type once
    }

    /// <summary>A student's own preview is the course's as soon as the course's file has it, never a moment later (api#223): held
    /// right before that change, the course's file still waits.</summary>
    [PostgresFact]
    public async Task A_preview_is_the_courses_before_the_courses_file_has_it()
    {
        const string same = "/webservice/pluginfile.php/228/assignsubmission_file/submission_files/345/template.docx";
        var hold = new HoldOneRead(sql => sql.Contains("UPDATE document_previews", StringComparison.Ordinal)
            && sql.Contains("SET user_id", StringComparison.Ordinal));
        var (app, _) = Lab(services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        using var __ = app;
        var ana = await app.ConnectedStudent(moodleUserId: 3);
        app.Moodle.FileBytes[same] = app.Moodle.FileBytes[Docx];
        var own = await PreviewOf(app, ana, await Given(app, ana, same, app.Accounts.Clock.GetUtcNow()));

        var template = (await FilesAsync(app, ana))["report template.docx"];
        hold.Arm();
        Assert.Equal(HttpStatusCode.Accepted, (await Send(app, ana, HttpMethod.Post, $"/me/campus-virtual/files/{template}/preview")).StatusCode);
        await hold.Reached.Task.WaitAsync(Patience.Long);
        var meanwhile = (await app.Get(ana, $"/me/campus-virtual/files/{template}/preview")).StatusCode;
        hold.Release.SetResult();

        Assert.Equal(HttpStatusCode.Accepted, meanwhile);
        Assert.Equal(own, await ReadPreview(app, ana, template));
        await using var db = factory.CreateDbContext();
        Assert.Null((await db.DocumentPreviews.SingleAsync()).UserId);
    }

    private static async Task<HttpResponseMessage> UploadAsync(CampusVirtualApp app, CampusVirtualApp.Student student, string name, byte[] bytes)
    {
        var form = new MultipartFormDataContent { { new StringContent("pdf"), "target" } };
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "file", name);
        var request = new HttpRequestMessage(HttpMethod.Post, "/me/campus-virtual/conversions") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        return await app.Accounts.Client.SendAsync(request);
    }

    [PostgresFact]
    public async Task A_students_own_file_is_converted_for_them_alone_and_kept_a_day()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.UptStudent();
        var started = await UploadAsync(app, ana, "Raport laborator ăîș.docx", "PK\u0003\u0004 my report"u8.ToArray());
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var status = (await started.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!;
        Assert.Equal(("Raport laborator ăîș.pdf", ConversionState.Queued), (status.Name, status.State));

        var pdf = await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{status.Id}"));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.StartsWith("%PDF-1.4\n% from a docx of 14 bytes", await pdf.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("Raport laborator ăîș.pdf", pdf.Content.Headers.ContentDisposition?.FileNameStar);

        // Never anyone else's; the source is gone once converted, the PDF until it expires.
        var bogdan = await app.UptStudent();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(bogdan, $"/me/campus-virtual/conversions/{status.Id}")).StatusCode);
        Assert.Equal([$"{status.Id:N}.pdf"], Directory.GetFiles(Path.Combine(_cache, "uploads")).Select(Path.GetFileName));
        Assert.Equal(["docx"], converter.Converted);

        app.Accounts.Clock.Advance(TimeSpan.FromHours(25));
        await app.Accounts.App.Services.GetRequiredService<DocumentConversionWorker>().CleanAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(ana, $"/me/campus-virtual/conversions/{status.Id}")).StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(_cache, "uploads")));
    }

    [PostgresFact]
    public async Task An_upload_the_converter_doesnt_take_is_refused_before_it_is_kept()
    {
        var (app, converter) = Lab();
        using var _ = app;
        var ana = await app.UptStudent();
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await UploadAsync(app, ana, "notes.txt", "hello"u8.ToArray()));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-unsupported", "type"), (status, type, body.GetProperty("reason").GetString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await UploadAsync(app, ana, "sheet.xlsx", "PK"u8.ToArray())).StatusCode);

        var json = new HttpRequestMessage(HttpMethod.Post, "/me/campus-virtual/conversions") { Content = JsonContent.Create(new { file = "x" }) };
        json.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ana.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Accounts.Client.SendAsync(json)).StatusCode);

        // Office encrypted it: refused once looked at, nothing converted.
        var locked = await UploadAsync(app, ana, "locked.docx", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2]);
        var id = (await locked.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.Id;
        var (lockedStatus, lockedType, lockedBody) = await CampusVirtualApp.ProblemOf(await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{id}")));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "conversion-unsupported", "passwordProtected"), (lockedStatus, lockedType,
            lockedBody.GetProperty("reason").GetString()));
        Assert.Empty(converter.Converted);
        Assert.Empty(Directory.GetFiles(Path.Combine(_cache, "uploads")));
    }

    [PostgresFact]
    public async Task A_conversion_goes_with_the_account()
    {
        var (app, _) = Lab();
        using var __ = app;
        var ana = await app.UptStudent();
        var started = await UploadAsync(app, ana, "report.docx", "PK\u0003\u0004 my report"u8.ToArray());
        var id = (await started.Content.ReadFromJsonAsync<DocumentConversionStatus>(AccountsApp.Json))!.Id;
        Assert.Equal(HttpStatusCode.OK, (await UntilDoneAsync(() => app.Get(ana, $"/me/campus-virtual/conversions/{id}"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me", bearer: ana.AccessToken)).StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.DocumentConversions.AnyAsync(c => c.Id == id));

        // Its PDF too, at the next cleaning a minute on (a file just received waits that long for its job's row); one still
        // being received (.part) is left an hour.
        var worker = app.Accounts.App.Services.GetRequiredService<DocumentConversionWorker>();
        var receiving = Path.Combine(_cache, "uploads", $"{Guid.CreateVersion7():N}.part");
        await File.WriteAllBytesAsync(receiving, "PK"u8.ToArray());
        foreach (var file in Directory.GetFiles(Path.Combine(_cache, "uploads")))
        {
            File.SetLastWriteTimeUtc(file, app.Accounts.Clock.GetUtcNow().UtcDateTime); // the disk stamps them with the computer's time
        }

        await worker.CleanAsync(CancellationToken.None);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_cache, "uploads")).Length);
        app.Accounts.Clock.Advance(TimeSpan.FromMinutes(2));
        await worker.CleanAsync(CancellationToken.None);
        Assert.Equal([receiving], Directory.GetFiles(Path.Combine(_cache, "uploads")));
        app.Accounts.Clock.Advance(TimeSpan.FromHours(1));
        await worker.CleanAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(Path.Combine(_cache, "uploads")));
    }
}
