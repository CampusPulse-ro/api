using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CampusPulse.Api.Tests;

/// <summary>The app on a test database with Campus Virtual pointed at <see cref="FakeMoodle"/> and a key file of its
/// own.</summary>
public sealed class CampusVirtualApp : IDisposable
{
    public const string SiteId = "9f8e7d6c5b4a39281706f5e4d3c2b1a0";

    private readonly string _keyFile = Path.Combine(Path.GetTempPath(), $"campus-virtual-{Guid.NewGuid():N}.keys");

    public CampusVirtualApp(PostgresAppFactory factory, bool withKey = true, IReadOnlyDictionary<string, string>? settings = null,
        ILoggerProvider? logs = null, DateTimeOffset? clockStart = null, string baseUrl = "https://cv.test", Action<IServiceCollection>? services = null)
    {
        File.WriteAllText(_keyFile, $"# test key\n1={Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}\n");
        var all = new Dictionary<string, string> { ["CampusVirtual:BaseUrl"] = baseUrl };
        if (withKey)
        {
            all["CampusVirtual:KeyFile"] = _keyFile;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            all[key] = value;
        }

        Logs = logs as CollectingLoggerProvider ?? new CollectingLoggerProvider();
        Accounts = new AccountsApp(factory, all, logs ?? Logs, collection =>
        {
            PushTesting.UseHandler(collection, Moodle);
            services?.Invoke(collection);
        }, clockStart);
        Moodle.Now = Accounts.Clock.GetUtcNow;
        Factory = factory;
    }

    public PostgresAppFactory Factory { get; }

    public AccountsApp Accounts { get; }

    public FakeMoodle Moodle { get; } = new();

    public CollectingLoggerProvider Logs { get; }

    public CampusVirtualKeyRing Keys => CampusVirtualKeyRing.Load(_keyFile);

    public sealed record Student(Guid Id, string AccessToken, string MoodleToken, long MoodleUserId, string Username);

    public static string NewMoodleToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The base64 payload of Moodle's launch redirect, with a private token.</summary>
    public static string Payload(string token) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{SiteId}:::{token}:::PrivAteTokenThatTheApiDrops0123"));

    /// <summary>A student signed in with UPT (<c>first.last…@student.upt.ro</c>), and the Campus Virtual account Moodle
    /// has for them (username = the address's local part, as on cv.upt.ro).</summary>
    public async Task<Student> UptStudent(long? moodleUserId = null)
    {
        var username = $"ana.pop{Guid.NewGuid():N}"[..20];
        var tokens = await Accounts.SignInWithUpt(PushTesting.NewOid(), email: $"{username}@student.upt.ro");
        var moodleToken = NewMoodleToken();
        var userIdOnMoodle = moodleUserId ?? Random.Shared.NextInt64(1000, 99999);
        if (moodleUserId is not null)
        {
            Moodle.Emails[userIdOnMoodle] = null; // a shared Moodle id: matched by username, not by one student's email
        }

        Moodle.Tokens[moodleToken] = (userIdOnMoodle, username, "Pop Ana");
        return new Student(tokens.User.Id, tokens.AccessToken, moodleToken, userIdOnMoodle, username);
    }

    public async Task<Student> ConnectedStudent(long? moodleUserId = null)
    {
        var student = await UptStudent(moodleUserId);
        var response = await Connect(student, Payload(student.MoodleToken));
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return student;
    }

    public Task<HttpResponseMessage> Connect(Student student, string token) =>
        Accounts.Send(HttpMethod.Put, "/me/campus-virtual", new { token }, student.AccessToken);

    public Task<HttpResponseMessage> Get(Student student, string path) => Accounts.Send(HttpMethod.Get, path, bearer: student.AccessToken);

    /// <summary>The status, type and body of a problem, its body read once.</summary>
    public static async Task<(HttpStatusCode Status, string? Type, JsonElement Body)> ProblemOf(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        return (response.StatusCode, body.TryGetProperty("type", out var type) ? type.GetString() : null, body);
    }

    public async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(AccountsApp.Json))!;
    }

    /// <summary>A submission save as the apps send it: the fields, then one part per file.</summary>
    public Task<HttpResponseMessage> Save(Student student, long course, long assignment, string? text = null, bool? acceptStatement = null,
        IReadOnlyList<(string Name, byte[] Bytes)>? files = null, string? declared = null, IReadOnlyList<Guid>? keep = null,
        CancellationToken cancellationToken = default, string? modifiedAt = null)
    {
        var form = new MultipartFormDataContent();
        if (modifiedAt is not null)
        {
            form.Add(new StringContent(modifiedAt), "modifiedAt");
        }

        if (text is not null)
        {
            form.Add(new StringContent(text), "text");
        }

        if (acceptStatement is { } accept)
        {
            form.Add(new StringContent(accept ? "true" : "false"), "acceptStatement");
        }

        if (keep is not null)
        {
            form.Add(new StringContent(JsonSerializer.Serialize(keep)), "keep");
        }

        if (files is not null || declared is not null)
        {
            form.Add(new StringContent(declared ?? JsonSerializer.Serialize(files!.Select(f => new { name = f.Name, bytes = f.Bytes.Length }))), "files");
        }

        foreach (var (name, bytes) in files ?? [])
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "file", name);
        }

        var request = new HttpRequestMessage(HttpMethod.Put, $"/me/campus-virtual/courses/{course}/assignments/{assignment}/submission")
        {
            Content = form,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        return Accounts.Client.SendAsync(request, cancellationToken);
    }

    public void Dispose()
    {
        Accounts.Dispose();
        File.Delete(_keyFile);
    }
}

/// <summary>Campus Virtual through the API (CampusPulse-ro/api#86): connecting, the stored token, the reads the apps show
/// and the writes, each checked before it is sent.</summary>
public sealed class CampusVirtualApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const long Course = 7;

    [PostgresFact]
    public async Task Connecting_keeps_the_token_encrypted_and_never_gives_it_back()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.UptStudent();

        var response = await app.Connect(student, CampusVirtualApp.Payload(student.MoodleToken));
        var body = await response.Content.ReadAsStringAsync();
        var status = await app.Read<CampusVirtualStatus>(response);

        Assert.Equal((CampusVirtualConnectionStatus.Connected, true, (DateTimeOffset?)null), (status.Status, status.Connected, status.RefusedAt));
        Assert.Equal(new CampusVirtualMoodleUser(student.MoodleUserId, student.Username, "Pop Ana"), status.MoodleUser);
        Assert.Equal(status.ConnectedAt!.Value.AddDays(84), status.ExpiresAt);
        Assert.DoesNotContain(student.MoodleToken, body, StringComparison.Ordinal);
        var read = await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"));
        Assert.Equal((true, status.MoodleUser), (read.Connected, read.MoodleUser));
        Close(status.ExpiresAt, read.ExpiresAt);

        // Only the token went to Moodle (site info, then the account's own record by its id): never the private token.
        Assert.Equal([MoodleFunctions.SiteInfo, MoodleFunctions.OwnUser], app.Moodle.Functions);
        Assert.All(app.Moodle.Calls, c => Assert.Equal(student.MoodleToken, c.Token));
        var lookup = app.Moodle.CallsOf(MoodleFunctions.OwnUser).Single().Fields;
        Assert.Equal(("id", student.MoodleUserId.ToString()), (lookup["field"], lookup["values[0]"]));

        await using var db = factory.CreateDbContext();
        var row = await db.CampusVirtualConnections.SingleAsync(c => c.UserId == student.Id);
        Assert.DoesNotContain(student.MoodleToken, Encoding.Latin1.GetString(row.Ciphertext!), StringComparison.Ordinal);
        Assert.Equal(student.MoodleToken, app.Keys.Unprotect(student.Id, row.Token!));
        Assert.Null(app.Keys.Unprotect(Guid.NewGuid(), row.Token!));
        Assert.DoesNotContain(app.Logs.Entries, e => e.Message.Contains(student.MoodleToken, StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Connecting_the_same_token_again_keeps_its_time_and_a_new_one_starts_its_own()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        var first = await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"));

        app.Accounts.Clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(first, await app.Read<CampusVirtualStatus>(await app.Connect(student, student.MoodleToken)));

        var renewed = CampusVirtualApp.NewMoodleToken();
        app.Moodle.Tokens[renewed] = app.Moodle.Tokens[student.MoodleToken];
        var second = await app.Read<CampusVirtualStatus>(await app.Connect(student, renewed));
        Close(first.ConnectedAt!.Value.AddDays(3), second.ConnectedAt);
        Close(first.ExpiresAt!.Value.AddDays(3), second.ExpiresAt);
    }

    /// <summary>Two instants the same up to the database's precision (microseconds; the test clock has 100 ns).</summary>
    private static void Close(DateTimeOffset? expected, DateTimeOffset? actual) =>
        Assert.True(expected is { } e && actual is { } a && Math.Abs((e - a).TotalMilliseconds) < 1, $"{expected:O} vs {actual:O}");

    [PostgresFact]
    public async Task Only_the_linked_UPT_accounts_Campus_Virtual_connects()
    {
        using var app = new CampusVirtualApp(factory);

        // An account without UPT: refused before asking Moodle anything.
        var email = await app.Accounts.SignInByEmail(AccountsApp.NewEmail());
        var noUpt = new CampusVirtualApp.Student(email.User.Id, email.AccessToken, CampusVirtualApp.NewMoodleToken(), 1, "x");
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-needs-upt"), await AccountsApp.Problem(await app.Connect(noUpt, noUpt.MoodleToken)));
        Assert.Empty(app.Moodle.Calls);

        // A token of another Campus Virtual account (a classmate's, or the student's second one).
        var student = await app.UptStudent();
        var other = CampusVirtualApp.NewMoodleToken();
        app.Moodle.Tokens[other] = (4242, "ion.popescu", "Popescu Ion");
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-wrong-account"), await AccountsApp.Problem(await app.Connect(student, other)));

        // Same username as the student's address, but Moodle's record has another email: the email decides.
        var lookalike = CampusVirtualApp.NewMoodleToken();
        app.Moodle.Tokens[lookalike] = (4343, student.Username, "Pop Ana");
        app.Moodle.Emails[4343] = $"{student.Username}@upt.ro";
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-wrong-account"), await AccountsApp.Problem(await app.Connect(student, lookalike)));

        // Not a token, or one Moodle refuses.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-token-invalid"), await AccountsApp.Problem(await app.Connect(student, "hello")));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "campus-virtual-token-invalid"),
            await AccountsApp.Problem(await app.Connect(student, CampusVirtualApp.NewMoodleToken())));

        await using var db = factory.CreateDbContext();
        Assert.False(await db.CampusVirtualConnections.AnyAsync(c => c.UserId == student.Id || c.UserId == noUpt.Id));
        Assert.Equal(CampusVirtualConnectionStatus.NotConnected,
            (await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"))).Status);
    }

    [PostgresFact]
    public async Task The_UPT_account_matches_by_its_exact_email_and_by_username_only_without_one()
    {
        using var app = new CampusVirtualApp(factory);

        // Moodle's record has the UPT address (any case) while the username is something else: connected.
        var byEmail = await app.UptStudent();
        app.Moodle.Tokens[byEmail.MoodleToken] = (byEmail.MoodleUserId, "u" + byEmail.MoodleUserId, "Pop Ana");
        app.Moodle.Emails[byEmail.MoodleUserId] = $"{byEmail.Username.ToUpperInvariant()}@Student.UPT.ro";
        Assert.Equal(HttpStatusCode.OK, (await app.Connect(byEmail, byEmail.MoodleToken)).StatusCode);

        // No email from Moodle: the username rule (the UPT address's local part).
        var byUsername = await app.UptStudent();
        app.Moodle.Emails[byUsername.MoodleUserId] = null;
        Assert.Equal(HttpStatusCode.OK, (await app.Connect(byUsername, byUsername.MoodleToken)).StatusCode);

        var neither = await app.UptStudent();
        app.Moodle.Tokens[neither.MoodleToken] = (neither.MoodleUserId, "someone.else", "Else Some");
        app.Moodle.Emails[neither.MoodleUserId] = null;
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-wrong-account"), await AccountsApp.Problem(await app.Connect(neither, neither.MoodleToken)));
    }

    /// <summary>The web service switched off, or a function taken out of it (api#157): the connection stays and works again when
    /// Campus Virtual does.</summary>
    [PostgresTheory]
    [InlineData(true, "campus-virtual-unavailable")]
    [InlineData(false, "campus-virtual-error")]
    public async Task A_change_of_the_sites_settings_keeps_the_connection(bool everythingOff, string type)
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Override = call => everythingOff || call.Function != MoodleFunctions.SiteInfo
            ? FakeMoodle.Json(new { exception = "webservice_access_exception", errorcode = "accessexception", message = "Access control exception" })
            : null;

        Assert.Equal((HttpStatusCode.BadGateway, type), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/deadlines")));

        app.Moodle.Override = null;
        Assert.Equal(CampusVirtualConnectionStatus.Connected, (await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me/campus-virtual/deadlines")).StatusCode);
    }

    [PostgresFact]
    public async Task A_token_Moodle_refuses_is_dropped_and_the_refusal_remembered_until_the_student_connects_again()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Tokens.Remove(student.MoodleToken); // it expired on Campus Virtual

        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-reconnect"), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/deadlines")));

        // The token is gone; the row says it was refused, and whose access it was.
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.CampusVirtualConnections.AsNoTracking().SingleAsync(c => c.UserId == student.Id);
            Assert.Null(row.Ciphertext);
            Assert.Null(row.Nonce);
            Assert.Null(row.KeyVersion);
            Assert.NotNull(row.RefusedAt);
        }

        var calls = app.Moodle.Calls.Count;
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-reconnect"), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/assignments")));
        Assert.Equal(calls, app.Moodle.Calls.Count); // nothing left to send
        var status = await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"));
        Assert.Equal((CampusVirtualConnectionStatus.Reconnect, false, student.Username), (status.Status, status.Connected, status.MoodleUser!.Username));
        Assert.NotNull(status.RefusedAt);
        Assert.Null(status.ConnectedAt);
        Assert.Null(status.ExpiresAt);

        // Connecting again (a new token, as Moodle makes once the old one expired) clears it.
        var renewed = CampusVirtualApp.NewMoodleToken();
        app.Moodle.Tokens[renewed] = (student.MoodleUserId, student.Username, "Pop Ana");
        var again = await app.Read<CampusVirtualStatus>(await app.Connect(student, renewed));
        Assert.Equal((CampusVirtualConnectionStatus.Connected, (DateTimeOffset?)null), (again.Status, again.RefusedAt));
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me/campus-virtual/deadlines")).StatusCode);
    }

    [PostgresFact]
    public async Task Never_connected_and_disconnected_are_not_connected_not_reconnect()
    {
        using var app = new CampusVirtualApp(factory);
        var never = await app.UptStudent();

        var status = await app.Read<CampusVirtualStatus>(await app.Get(never, "/me/campus-virtual"));
        Assert.Equal(new CampusVirtualStatus(CampusVirtualConnectionStatus.NotConnected, false, null, null, null, null), status);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-connected"), await AccountsApp.Problem(await app.Get(never, "/me/campus-virtual/deadlines")));

        // Refused, then disconnected by the student: not connected, the refusal forgotten too.
        var student = await app.ConnectedStudent();
        app.Moodle.Tokens.Remove(student.MoodleToken);
        await app.Get(student, "/me/campus-virtual/deadlines");
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: student.AccessToken)).StatusCode);
        Assert.Equal(CampusVirtualConnectionStatus.NotConnected, (await app.Read<CampusVirtualStatus>(await app.Get(student, "/me/campus-virtual"))).Status);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-connected"), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/deadlines")));
        Assert.Contains("\"status\":\"notConnected\"", await (await app.Get(student, "/me/campus-virtual")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task A_row_copied_to_another_account_does_not_decrypt_there()
    {
        using var app = new CampusVirtualApp(factory);
        var victim = await app.ConnectedStudent();
        var thief = await app.UptStudent();

        await using (var db = factory.CreateDbContext())
        {
            var row = await db.CampusVirtualConnections.AsNoTracking().SingleAsync(c => c.UserId == victim.Id);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO campus_virtual_connections (user_id, ciphertext, nonce, key_version, moodle_user_id, moodle_username,
                    moodle_full_name, connected_at, expires_at, last_used_at)
                SELECT {thief.Id}, ciphertext, nonce, key_version, moodle_user_id, moodle_username, moodle_full_name, connected_at,
                    expires_at, last_used_at FROM campus_virtual_connections WHERE user_id = {victim.Id}
                """);
        }

        var calls = app.Moodle.Calls.Count;
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-reconnect"), await AccountsApp.Problem(await app.Get(thief, "/me/campus-virtual/deadlines")));
        Assert.Equal(calls, app.Moodle.Calls.Count);
        await using var check = factory.CreateDbContext();
        Assert.Null((await check.CampusVirtualConnections.AsNoTracking().SingleAsync(c => c.UserId == thief.Id)).Ciphertext); // dropped
        Assert.NotNull((await check.CampusVirtualConnections.AsNoTracking().SingleAsync(c => c.UserId == victim.Id)).Ciphertext);
    }

    [PostgresFact]
    public async Task Deadlines_come_soonest_first_within_the_range()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        var now = app.Accounts.Clock.GetUtcNow();
        app.Moodle.Events = new JsonObject
        {
            ["events"] = new JsonArray
            {
                Event(2, "Quiz 2 closes", "quiz", 480129, now.AddDays(5)),
                Event(1, "Lab 3 is due", "assign", 447940, now.AddDays(2)),
            },
            ["firstid"] = 1,
            ["lastid"] = 2,
        };

        var deadlines = await app.Read<List<CampusVirtualDeadline>>(await app.Get(student, "/me/campus-virtual/deadlines"));

        Assert.Equal([447940L, 480129L], deadlines.Select(d => d.Cmid!.Value));
        var call = app.Moodle.CallsOf(MoodleFunctions.ActionEvents).Single();
        Assert.Equal((now.ToUnixTimeSeconds().ToString(), now.AddDays(14).ToUnixTimeSeconds().ToString(), "50"),
            (call.Fields["timesortfrom"], call.Fields["timesortto"], call.Fields["limitnum"]));
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Get(student,
            $"/me/campus-virtual/deadlines?from={Uri.EscapeDataString(now.ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(-1).ToString("O"))}")).StatusCode);

        // Every call is in the usage log, with the account and never the token.
        var usage = app.Logs.Entries.Where(e => e.Category == typeof(MoodleClient).FullName).ToList();
        Assert.Contains(usage, e => e.Message.Contains(MoodleFunctions.ActionEvents, StringComparison.Ordinal)
            && e.Message.Contains(student.Id.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(usage, e => e.Message.Contains(student.MoodleToken, StringComparison.Ordinal));
    }

    /// <summary>The timeline has no event for an assignment with only a cut-off date, nor for one that counts as done without a hand-in
    /// (api#250): both are deadlines while they are ahead and not handed in.</summary>
    [PostgresFact]
    public async Task Assignments_that_the_timeline_leaves_out_are_deadlines_too()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        var now = app.Accounts.Clock.GetUtcNow();
        long In(double days) => now.AddDays(days).ToUnixTimeSeconds();
        app.Moodle.Events = new JsonObject { ["events"] = new JsonArray { Event(1, "On the timeline", "assign", 40, now.AddDays(2)) } };
        app.Moodle.Courses[Course] = ("Mobile Systems",
        [
            FakeMoodle.Assignment(4, 40, Course, "On the timeline", files: true, due: In(2)),
            FakeMoodle.Assignment(5, 50, Course, "Cut-off only", files: true, cutoff: In(3)),
            FakeMoodle.Assignment(6, 60, Course, "Done by looking", onlineText: true, due: In(1), cutoff: In(4)),
            FakeMoodle.Assignment(7, 70, Course, "Handed in", files: true, due: In(5)),
            FakeMoodle.Assignment(8, 80, Course, "Handed in, cut-off only", files: true, cutoff: In(5)),
            FakeMoodle.Assignment(9, 90, Course, "On paper", due: In(5)),
            FakeMoodle.Assignment(10, 100, Course, "Over", files: true, due: In(-1), cutoff: In(6)),
            FakeMoodle.Assignment(11, 110, Course, "Much later", files: true, cutoff: In(40)),
            FakeMoodle.Assignment(12, 120, Course, "No date", files: true),
        ]);
        app.Moodle.Submissions[7] = new() { Status = "submitted" };
        app.Moodle.Submissions[8] = new() { Status = "submitted" };
        app.Moodle.Submissions[6] = new() { Status = "draft" };
        app.Moodle.Answers[MoodleFunctions.CourseOverview] = fields => AssignmentOverviewTests.Overview(app.Moodle, long.Parse(fields["courseid"]));
        async Task<List<CampusVirtualDeadline>> Read(string query = "") =>
            await app.Read<List<CampusVirtualDeadline>>(await app.Get(student, "/me/campus-virtual/deadlines" + query));

        var deadlines = await Read();
        Assert.Equal([(-60, 60, "due"), (1, 40, "due"), (-50, 50, "close")], deadlines.Select(d => (d.Id, d.Cmid!.Value, d.EventType)));
        var closes = deadlines[2];
        Assert.Equal(("Cut-off only", "assign", now.AddDays(3).ToUnixTimeSeconds(), false, "https://cv.test/mod/assign/view.php?id=50", (long?)Course, "C" + Course, "Mobile Systems"),
            (closes.Name, closes.Module, closes.DueAt.ToUnixTimeSeconds(), closes.Overdue, closes.Url, closes.Course?.Id, closes.Course?.ShortName, closes.Course?.FullName));

        // Kept: a second look asks for the timeline alone. What is over adds nothing. An assignment's own status is never read here.
        await Read();
        Assert.Equal(["On the timeline"], (await Read($"?from={Uri.EscapeDataString(now.AddDays(-20).ToString("O"))}&to={Uri.EscapeDataString(now.ToString("O"))}")).Select(d => d.Name));
        Assert.Equal((3, 1, 1, 0), (app.Moodle.CallsOf(MoodleFunctions.ActionEvents).Count(), app.Moodle.CallsOf(MoodleFunctions.Assignments).Count(),
            app.Moodle.CallsOf(MoodleFunctions.CourseOverview).Count(), app.Moodle.CallsOf(MoodleFunctions.SubmissionStatus).Count()));

        // Read again once it isn't kept any more, and what is handed in by then is gone.
        app.Moodle.Submissions[5] = new() { Status = "submitted" };
        app.Accounts.Clock.Advance(CampusVirtualKept.For);
        Assert.Equal([60L, 40L], (await Read()).Select(d => d.Cmid!.Value));
    }

    /// <summary>A full answer of the timeline goes on after its last event: nothing later is added to it, or a client that asks on from there
    /// would miss events. And the timeline comes also when the rest can't be read.</summary>
    [PostgresFact]
    public async Task What_the_timeline_leaves_out_never_hides_an_event()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        var now = app.Accounts.Clock.GetUtcNow();
        app.Moodle.Events = new JsonObject
        {
            ["events"] = new JsonArray([.. Enumerable.Range(1, CampusVirtualEndpoints.MaxEvents).Select(n => (JsonNode)Event(n, $"Quiz {n}", "quiz", 1000 + n, now.AddHours(n)))]),
        };
        app.Moodle.Courses[Course] = ("Mobile Systems",
        [
            FakeMoodle.Assignment(5, 50, Course, "Between", files: true, cutoff: now.AddHours(3).AddMinutes(1).ToUnixTimeSeconds()),
            FakeMoodle.Assignment(6, 60, Course, "After", files: true, cutoff: now.AddHours(CampusVirtualEndpoints.MaxEvents + 1).ToUnixTimeSeconds()),
        ]);
        app.Moodle.Answers[MoodleFunctions.CourseOverview] = fields => AssignmentOverviewTests.Overview(app.Moodle, long.Parse(fields["courseid"]));
        var full = await app.Read<List<CampusVirtualDeadline>>(await app.Get(student, "/me/campus-virtual/deadlines"));
        Assert.Equal((CampusVirtualEndpoints.MaxEvents + 1, "Between", $"Quiz {CampusVirtualEndpoints.MaxEvents}"), (full.Count, full[3].Name, full[^1].Name));

        app.Moodle.Override = call => call.Function == MoodleFunctions.Assignments ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;
        app.Accounts.Clock.Advance(CampusVirtualKept.For);
        var alone = await app.Read<List<CampusVirtualDeadline>>(await app.Get(student, "/me/campus-virtual/deadlines"));
        Assert.Equal(CampusVirtualEndpoints.MaxEvents, alone.Count);
    }

    private static JsonObject Event(long id, string name, string module, long cmid, DateTimeOffset at) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["activityname"] = name,
        ["modulename"] = module,
        ["instance"] = cmid,
        ["eventtype"] = "due",
        ["timesort"] = at.ToUnixTimeSeconds(),
        ["overdue"] = false,
        ["url"] = $"https://cv.test/mod/{module}/view.php?id={cmid}",
        ["course"] = new JsonObject { ["id"] = Course, ["shortname"] = "MSA", ["fullname"] = "Mobile Systems" },
        ["action"] = new JsonObject { ["name"] = "Add submission", ["url"] = "", ["itemcount"] = 1, ["actionable"] = true },
    };

    [PostgresFact]
    public async Task Completion_is_marked_by_hand_only_where_Moodle_allows_it()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Completion[Course] = new JsonArray
        {
            new JsonObject { ["cmid"] = 11, ["modname"] = "page", ["instance"] = 1, ["state"] = 0, ["tracking"] = 1, ["overrideby"] = null,
                ["hascompletion"] = true, ["isautomatic"] = false, ["istrackeduser"] = true, ["uservisible"] = true },
            new JsonObject { ["cmid"] = 12, ["modname"] = "assign", ["instance"] = 2, ["state"] = 0, ["tracking"] = 2, ["overrideby"] = null,
                ["hascompletion"] = true, ["isautomatic"] = true, ["istrackeduser"] = true, ["uservisible"] = true },
        };

        var statuses = await app.Read<List<CampusVirtualCompletion>>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/completion"));
        Assert.Equal([true, false], statuses.Select(s => s.CanMarkManually));
        Assert.Equal(student.MoodleUserId.ToString(), app.Moodle.CallsOf(MoodleFunctions.CompletionStatus).First().Fields["userid"]);

        var done = await app.Read<CampusVirtualCompletion>(await app.Accounts.Send(HttpMethod.Put,
            $"/me/campus-virtual/courses/{Course}/completion/11", new { done = true }, student.AccessToken));
        Assert.True(done.Done);
        Assert.Equal("1", app.Moodle.CallsOf(MoodleFunctions.UpdateCompletionManually).Single().Fields["completed"]);

        // Automatic completion: refused here, nothing sent.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await AccountsApp.Problem(await app.Accounts.Send(HttpMethod.Put,
            $"/me/campus-virtual/courses/{Course}/completion/12", new { done = true }, student.AccessToken)));
        Assert.Single(app.Moodle.CallsOf(MoodleFunctions.UpdateCompletionManually));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Accounts.Send(HttpMethod.Put,
            $"/me/campus-virtual/courses/{Course}/completion/99", new { done = true }, student.AccessToken)).StatusCode);

        // A course the student isn't in: Moodle's error, with its code.
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Get(student, "/me/campus-virtual/courses/999/completion"));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-error"), (status, type));
        Assert.Equal("requireloginerror", body.GetProperty("moodleError").GetString());
    }

    [PostgresFact]
    public async Task A_text_over_the_word_limit_is_refused_before_anything_is_written()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true, wordLimit: 50, drafts: true, statement: true)]);

        var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 4,
            text: string.Join(' ', Enumerable.Range(0, 60).Select(i => $"word{i}"))));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
        var problem = body.GetProperty("inputProblems")[0];
        Assert.Equal(("tooManyWords", 60, 50), (problem.GetProperty("kind").GetString(), problem.GetProperty("words").GetInt32(), problem.GetProperty("limit").GetInt32()));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SaveSubmission));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.UnusedDraftItemId));

        var saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 4, text: "Line one.\nLine two."));
        Assert.Equal((CampusVirtualSubmissionStatus.Draft, "Line one.\nLine two.", true), (saved.Submission.Status, saved.Submission.Text, saved.Actions.SubmitForGrading));
        Assert.Equal("<p>Line one.</p><p>Line two.</p>", app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Single().Fields["plugindata[onlinetext_editor][text]"]);
    }

    [PostgresFact]
    public async Task Files_are_checked_streamed_to_the_draft_area_and_replace_the_set()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(5, 50, Course, "Report", files: true, maxFiles: 2, maxBytes: 1048576,
            fileTypes: ".pdf", drafts: false)]);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n");

        // Type, count and size: Moodle's web service checks none of them, so the API does, before uploading anything.
        foreach (var (files, kind) in new (IReadOnlyList<(string, byte[])>, string)[]
                 {
                     ([("notes.txt", pdf)], "wrongType"),
                     ([("a.pdf", pdf), ("b.pdf", pdf), ("c.pdf", pdf)], "tooMany"),
                     ([("big.pdf", new byte[1048577])], "tooBig"),
                 })
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 5, files: files));
            Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
            Assert.Equal(kind, body.GetProperty("inputProblems")[0].GetProperty("kind").GetString());
        }

        Assert.Empty(app.Moodle.CallsOf("upload"));

        var saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("Report.PDF", pdf), ("annex.pdf", new byte[] { 1, 2, 3 })]));
        Assert.Equal(["Report.PDF", "annex.pdf"], saved.Submission.Files.Select(f => f.Name));
        Assert.Equal(CampusVirtualSubmissionStatus.Submitted, saved.Submission.Status); // no drafts: a save submits
        var uploads = app.Moodle.CallsOf("upload").ToList();
        Assert.Equal(new[] { pdf, new byte[] { 1, 2, 3 } }, uploads.Select(u => u.Files.Single().Bytes));
        var itemId = app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Single().Fields["plugindata[files_filemanager]"];
        Assert.All(uploads, u => Assert.Equal(itemId, u.Fields["itemid"]));

        // A save with files replaces the whole set.
        saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 5, files: [("v2.pdf", pdf)]));
        Assert.Equal(["v2.pdf"], saved.Submission.Files.Select(f => f.Name));

        // A file whose bytes don't match what was declared: refused, and nothing saved.
        var saves = app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Count();
        foreach (var declared in new[] { """[{"name":"x.pdf","bytes":10}]""", """[{"name":"x.pdf","bytes":20}]""" })
        {
            var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 5, files: [("x.pdf", pdf)], declared: declared));
            Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), (status, type));
            Assert.Equal("sizeMismatch", body.GetProperty("inputProblems")[0].GetProperty("kind").GetString());
        }

        Assert.Equal(saves, app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Count());

        // Parts that don't follow the contract.
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-request"),
            await AccountsApp.Problem(await app.Save(student, Course, 5, files: [("x.pdf", pdf)], declared: """[{"name":"x.pdf","bytes":15},{"name":"y.pdf","bytes":1}]""")));
        // Not multipart at all: a ProblemDetails, before Moodle is asked anything.
        var before = app.Moodle.Calls.Count;
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-request"), await AccountsApp.Problem(await app.Accounts.Send(HttpMethod.Put,
            $"/me/campus-virtual/courses/{Course}/assignments/5/submission", new { text = "json" }, student.AccessToken)));
        Assert.Equal(before, app.Moodle.Calls.Count);
    }

    [PostgresFact]
    public async Task A_files_only_save_sends_the_stored_text_back_unchanged()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(6, 60, Course, "Lab", onlineText: true, files: true, maxFiles: 3)]);
        const string formatted = "<p>My <strong>bold</strong> answer</p><ul><li>one</li></ul>";
        app.Moodle.Submissions[6] = new FakeMoodle.Submission { Status = "draft", TextHtml = formatted };

        var saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, files: [("lab.pdf", new byte[] { 1 })]));

        Assert.Equal(formatted, app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Single().Fields["plugindata[onlinetext_editor][text]"]);
        Assert.Equal((formatted, 1), (app.Moodle.Submissions[6].TextHtml, saved.Submission.Files.Count));
    }

    /// <summary>Images pasted into the text on the website (CampusPulse-ro/api#153): changing the files leaves the text and its
    /// images exactly as they were; changing the text is refused.</summary>
    [PostgresFact]
    public async Task Images_pasted_into_the_text_stay_when_the_files_change()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(6, 60, Course, "Lab", onlineText: true, files: true, maxFiles: 3)]);
        const string stored = "<p>My screenshot: <img src=\"@@PLUGINFILE@@/ecran%201.png\" alt=\"s\" /></p>";
        app.Moodle.Submissions[6] = new FakeMoodle.Submission { Status = "draft", TextHtml = stored, TextFiles = ["ecran 1.png"] };

        var read = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/6"));
        Assert.Equal((true, "My screenshot:"), (read.Submission.TextHasEmbeddedFiles, read.Submission.Text));

        // The files alone, and the files with the text as it was read.
        var saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, files: [("lab.pdf", new byte[] { 1 })]));
        Assert.Equal(["lab.pdf"], saved.Submission.Files.Select(f => f.Name));
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, text: read.Submission.Text, files: [("v2.pdf", new byte[] { 1 })]));
        Assert.Equal(stored, app.Moodle.Submissions[6].TextHtml);
        Assert.Equal(["ecran 1.png"], app.Moodle.Submissions[6].TextFiles);
        Assert.Equal(2, app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Count());

        var (status, type, body) = await CampusVirtualApp.ProblemOf(await app.Save(student, Course, 6, text: "new", files: [("v3.pdf", new byte[] { 1 })]));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input", "embeddedFiles"),
            (status, type, body.GetProperty("inputProblems")[0].GetProperty("kind").GetString()));
        Assert.Equal(2, app.Moodle.CallsOf(MoodleFunctions.SaveSubmission).Count());
        Assert.Equal(["v2.pdf"], app.Moodle.Submissions[6].Files.Select(f => f.Name));
    }

    /// <summary>A text formatted on Campus Virtual: said so, kept by a save that sends it as it was read, and plain once changed.</summary>
    [PostgresFact]
    public async Task A_formatted_text_says_so_and_stays_until_it_is_changed()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(6, 60, Course, "Lab", onlineText: true, files: true, maxFiles: 3)]);
        const string stored = "<p>My <strong>answer</strong></p><ul><li>one</li></ul>";
        app.Moodle.Submissions[6] = new FakeMoodle.Submission { Status = "draft", TextHtml = stored };

        var read = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/6"));
        Assert.Equal((true, false), (read.Submission.TextHasFormatting, read.Submission.TextHasEmbeddedFiles));

        var kept = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, text: read.Submission.Text, files: [("a.pdf", new byte[] { 1 })]));
        Assert.Equal(stored, app.Moodle.Submissions[6].TextHtml);
        Assert.True(kept.Submission.TextHasFormatting);

        var changed = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, text: "My new answer"));
        Assert.Equal("<p>My new answer</p>", app.Moodle.Submissions[6].TextHtml);
        Assert.False(changed.Submission.TextHasFormatting);
    }

    /// <summary>A kept file is copied only as Campus Virtual lists it: with another length, or without its name, nothing is
    /// saved.</summary>
    [PostgresFact]
    public async Task A_kept_file_is_copied_only_when_it_is_the_one_listed()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(6, 60, Course, "Lab", files: true, maxFiles: 3)]);
        var saved = await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 6, files: [("lab.pdf", "my lab"u8.ToArray())]));
        var keep = new[] { saved.Submission.Files.Single().FileId!.Value };
        var path = FakeMoodle.SubmittedFilePath(6, "lab.pdf");
        Task<HttpResponseMessage> Add() => app.Save(student, Course, 6, files: [("more.pdf", new byte[] { 1 })], keep: keep);

        app.Moodle.FileBytes[path] = ("another length"u8.ToArray(), "application/pdf");
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable"), await AccountsApp.Problem(await Add()));
        app.Moodle.Override = call => call.Function == "webservice_pluginfile"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("sixsix") }
            : null;
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable"), await AccountsApp.Problem(await Add()));
        Assert.Single(app.Moodle.CallsOf(MoodleFunctions.SaveSubmission));

        app.Moodle.Override = null;
        app.Moodle.FileBytes[path] = ("my lab"u8.ToArray(), "application/pdf");
        Assert.Equal(["lab.pdf", "more.pdf"], (await app.Read<CampusVirtualAssignmentDetail>(await Add())).Submission.Files.Select(f => f.Name));
    }

    /// <summary>Submitting can't be undone: refused when the client says it wasn't confirmed; apps from before <c>confirm</c> still
    /// submit.</summary>
    [PostgresFact]
    public async Task Submitting_for_grading_unconfirmed_is_refused()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true, drafts: true)]);
        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 4, text: "Done."));
        Task<HttpResponseMessage> Post(object body) => app.Accounts.Send(HttpMethod.Post,
            $"/me/campus-virtual/courses/{Course}/assignments/4/submission/submit-for-grading", body, student.AccessToken);

        var (status, _, problem) = await CampusVirtualApp.ProblemOf(await Post(new { confirm = false }));
        Assert.Equal((HttpStatusCode.BadRequest, "confirm"), (status, problem.GetProperty("inputProblems")[0].GetProperty("kind").GetString()));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SubmitForGrading));

        var submitted = await app.Read<CampusVirtualAssignmentDetail>(await Post(new { confirm = true }));
        Assert.Equal(CampusVirtualSubmissionStatus.Submitted, submitted.Submission.Status);
    }

    [PostgresFact]
    public async Task Submitting_for_grading_needs_a_draft_and_the_statement()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true, drafts: true, statement: true)]);
        Task<HttpResponseMessage> Post(bool accept) => app.Accounts.Send(HttpMethod.Post,
            $"/me/campus-virtual/courses/{Course}/assignments/4/submission/submit-for-grading", new { acceptStatement = accept }, student.AccessToken);

        // Nothing saved yet: not a draft, so nothing to submit.
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await AccountsApp.Problem(await Post(true)));

        await app.Read<CampusVirtualAssignmentDetail>(await app.Save(student, Course, 4, text: "Done."));
        Assert.Equal((HttpStatusCode.BadRequest, "campus-virtual-invalid-input"), await AccountsApp.Problem(await Post(false)));
        Assert.Empty(app.Moodle.CallsOf(MoodleFunctions.SubmitForGrading));

        var submitted = await app.Read<CampusVirtualAssignmentDetail>(await Post(true));
        Assert.Equal((CampusVirtualSubmissionStatus.Submitted, false, CampusVirtualNotEditable.Submitted),
            (submitted.Submission.Status, submitted.Actions.Edit, submitted.Actions.Reason));
        Assert.Equal("1", app.Moodle.CallsOf(MoodleFunctions.SubmitForGrading).Single().Fields["acceptsubmissionstatement"]);
        Assert.Equal((HttpStatusCode.Conflict, "campus-virtual-not-allowed"), await AccountsApp.Problem(await app.Save(student, Course, 4, text: "Changed")));
    }

    [PostgresFact]
    public async Task Assignments_are_listed_with_their_rules_and_one_comes_with_the_submission()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent();
        app.Moodle.Courses[Course] = ("Mobile Systems", [FakeMoodle.Assignment(4, 40, Course, "Essay", onlineText: true, wordLimit: 50)]);
        app.Moodle.Courses[8] = ("Databases", [FakeMoodle.Assignment(9, 90, 8, "Schema", files: true, fileTypes: "document")]);

        var all = await app.Read<List<CampusVirtualAssignment>>(await app.Get(student, "/me/campus-virtual/assignments"));
        Assert.Equal([4L, 9L], all.Select(a => a.Id).Order());
        var one = await app.Read<List<CampusVirtualAssignment>>(await app.Get(student, "/me/campus-virtual/assignments?courseId=8"));
        Assert.Equal("Databases", Assert.Single(one).CourseName);

        var detail = await app.Read<CampusVirtualAssignmentDetail>(await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/4"));
        Assert.Equal((50, CampusVirtualSubmissionStatus.New, true), (detail.Assignment.OnlineText!.WordLimit, detail.Submission.Status, detail.Actions.Edit));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(student, $"/me/campus-virtual/courses/{Course}/assignments/9")).StatusCode);
    }

    [PostgresFact]
    public async Task Unlinking_UPT_and_deleting_the_account_forget_the_token()
    {
        using var app = new CampusVirtualApp(factory);
        var unlinking = await app.ConnectedStudent(); // its email is its UPT address, so it can sign in without UPT
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: unlinking.AccessToken)).StatusCode);

        var deleting = await app.ConnectedStudent();
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me", bearer: deleting.AccessToken)).StatusCode);

        var disconnecting = await app.ConnectedStudent();
        Assert.Equal(HttpStatusCode.NoContent, (await app.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual", bearer: disconnecting.AccessToken)).StatusCode);
        Assert.Equal(CampusVirtualConnectionStatus.NotConnected,
            (await app.Read<CampusVirtualStatus>(await app.Get(disconnecting, "/me/campus-virtual"))).Status);

        await using var check = factory.CreateDbContext();
        Assert.False(await check.CampusVirtualConnections.AnyAsync(c => c.UserId == unlinking.Id || c.UserId == deleting.Id || c.UserId == disconnecting.Id));
    }

    [PostgresFact]
    public async Task Without_a_key_Campus_Virtual_is_unavailable()
    {
        using var app = new CampusVirtualApp(factory, withKey: false);
        var student = await app.UptStudent();

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "campus-virtual-not-configured"),
            await AccountsApp.Problem(await app.Connect(student, student.MoodleToken)));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "campus-virtual-not-configured"),
            await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual/deadlines")));
        Assert.Empty(app.Moodle.Calls);
    }

    [PostgresFact]
    public async Task Each_student_has_a_Campus_Virtual_bucket()
    {
        using var app = new CampusVirtualApp(factory, settings: new Dictionary<string, string>
        {
            ["RateLimits:CampusVirtual:Burst"] = "2",
            ["RateLimits:CampusVirtual:PerMinute"] = "1",
        });
        var student = await app.UptStudent();

        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me/campus-virtual")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me/campus-virtual")).StatusCode);
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited"), await AccountsApp.Problem(await app.Get(student, "/me/campus-virtual")));
        Assert.Equal(HttpStatusCode.OK, (await app.Get(student, "/me")).StatusCode); // the rest of the API isn't touched
    }
}
