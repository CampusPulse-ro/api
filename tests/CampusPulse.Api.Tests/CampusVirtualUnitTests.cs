using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>File links (CampusPulse-ro/api#86): one student's file until <c>exp</c>, signed with a key derived from the key
/// file.</summary>
public sealed class CampusVirtualFileLinkTests
{
    private static string KeyLine(int version) => $"{version}={Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}";

    private static CampusVirtualFileLinks Links(CampusVirtualKeyRing? keys, TimeProvider time) =>
        new(new CampusVirtualConfiguration(keys, Ephemeral: false), Options.Create(new CampusVirtualOptions()), time);

    private static (long Exp, string Sig) Parts(CampusVirtualFileLink link)
    {
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://api.test" + link.Url).Query);
        return (long.Parse(query["exp"]!, System.Globalization.CultureInfo.InvariantCulture), query["sig"]!);
    }

    [Fact]
    public void A_link_works_for_its_student_and_file_until_it_expires()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var links = Links(CampusVirtualKeyRing.Parse([KeyLine(1)], "test"), clock);
        var (user, file) = (Guid.NewGuid(), Guid.NewGuid());

        var link = links.Create(user, file);
        var (exp, sig) = Parts(link);

        Assert.StartsWith($"/campus-virtual/files/{file}?user={user:D}&exp=", link.Url, StringComparison.Ordinal);
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds() + 600, exp);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(exp), link.ExpiresAt);
        Assert.Equal(43, sig.Length); // HMAC-SHA256, base64url
        Assert.Equal(CampusVirtualLinkCheck.Valid, links.Check(user, file, exp, sig));
        clock.Advance(TimeSpan.FromSeconds(599));
        Assert.Equal(CampusVirtualLinkCheck.Valid, links.Check(user, file, exp, sig));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(CampusVirtualLinkCheck.Expired, links.Check(user, file, exp, sig));
    }

    [Fact]
    public void An_altered_link_or_one_for_another_student_or_file_is_invalid()
    {
        var keys = CampusVirtualKeyRing.Parse([KeyLine(1)], "test");
        var links = Links(keys, TimeProvider.System);
        var (user, file) = (Guid.NewGuid(), Guid.NewGuid());
        var (exp, sig) = Parts(links.Create(user, file));
        var flipped = (sig[0] == 'A' ? "B" : "A") + sig[1..];

        Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(user, file, exp, flipped));
        Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(user, file, exp + 3600, sig)); // a later expiry isn't signed
        Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(user, file, exp - 3600, sig)); // nor an earlier one: not "expired"
        Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(Guid.NewGuid(), file, exp, sig));
        Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(user, Guid.NewGuid(), exp, sig));
        Assert.All(new string?[] { null, "", "abc", sig[..42], sig + "A", "!" + sig[1..], Convert.ToBase64String(new byte[31]) },
            bad => Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(user, file, exp, bad)));
        // Another server's key, and a server without one, accept nothing.
        Assert.Equal(CampusVirtualLinkCheck.Invalid, Links(CampusVirtualKeyRing.Parse([KeyLine(1)], "test"), TimeProvider.System).Check(user, file, exp, sig));
        Assert.Equal(CampusVirtualLinkCheck.Invalid, Links(null, TimeProvider.System).Check(user, file, exp, sig));
    }

    [Fact]
    public void A_links_query_is_read_strictly_and_the_rate_limiter_counts_it_as_its_student_only_when_signed()
    {
        var links = Links(CampusVirtualKeyRing.Parse([KeyLine(1)], "test"), TimeProvider.System);
        var (user, file) = (Guid.NewGuid(), Guid.NewGuid());
        var url = links.Create(user, file).Url;
        var (exp, sig) = Parts(links.Create(user, file));
        var e = exp.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(CampusVirtualLinkCheck.Valid, links.Check(file, user.ToString("D"), e, sig, out var read));
        Assert.Equal(user, read);
        Assert.All(new (string?, string?)[] { (null, e), ("not-a-guid", e), (user.ToString("N"), e), (user.ToString("D"), null),
                (user.ToString("D"), "-1"), (user.ToString("D"), "1e9"), (user.ToString("D"), e + "x") },
            bad => Assert.Equal(CampusVirtualLinkCheck.Invalid, links.Check(file, bad.Item1, bad.Item2, sig, out _)));

        var services = new ServiceCollection().AddSingleton(links).BuildServiceProvider();
        Guid? CountedAs(string pathAndQuery)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
            var parts = pathAndQuery.Split('?', 2);
            context.Request.Path = parts[0];
            context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(parts.Length > 1 ? "?" + parts[1] : "");
            return CampusVirtualFileLinks.SignedUserOf(context);
        }

        Assert.Equal(user, CountedAs(url));
        Assert.Null(CountedAs(url.Replace($"user={user:D}", $"user={Guid.NewGuid():D}", StringComparison.Ordinal)));
        Assert.Null(CountedAs(url.Replace(file.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal)));
        Assert.Null(CountedAs(url.Replace("/campus-virtual/files/", "/me/campus-virtual/files/", StringComparison.Ordinal)));
        Assert.Null(CountedAs($"/campus-virtual/files/{file}/x?{url.Split('?')[1]}"));
        Assert.Null(CountedAs("/health"));
    }

    [Fact]
    public void Links_are_signed_with_the_current_key_and_older_ones_verify_while_their_key_is_in_the_file()
    {
        var (line1, line2) = (KeyLine(1), KeyLine(2));
        var (user, file) = (Guid.NewGuid(), Guid.NewGuid());
        var (oldExp, oldSig) = Parts(Links(CampusVirtualKeyRing.Parse([line1], "test"), TimeProvider.System).Create(user, file));

        var rotated = Links(CampusVirtualKeyRing.Parse([line1, line2], "test"), TimeProvider.System);
        var (newExp, newSig) = Parts(rotated.Create(user, file));

        Assert.Equal(CampusVirtualLinkCheck.Valid, rotated.Check(user, file, oldExp, oldSig));
        var onlyNew = Links(CampusVirtualKeyRing.Parse([line2], "test"), TimeProvider.System);
        Assert.Equal(CampusVirtualLinkCheck.Valid, onlyNew.Check(user, file, newExp, newSig));
        Assert.Equal(CampusVirtualLinkCheck.Invalid, onlyNew.Check(user, file, oldExp, oldSig));
    }

    [Fact]
    public void A_purpose_key_is_not_the_token_key_and_differs_by_purpose()
    {
        var line = KeyLine(1);
        var keys = CampusVirtualKeyRing.Parse([line], "test");

        var links = keys.DeriveKeys("campus-virtual file links v1")[1];

        Assert.Equal(32, links.Length);
        Assert.NotEqual(Convert.FromBase64String(line[2..]), links);
        Assert.NotEqual(links, keys.DeriveKeys("something else")[1]);
        Assert.Equal(links, CampusVirtualKeyRing.Parse([line], "again").DeriveKeys("campus-virtual file links v1")[1]);
    }
}

/// <summary>The token's encryption (CampusPulse-ro/api#86): AES-256-GCM under the key file's current version, the account
/// id as associated data.</summary>
public sealed class CampusVirtualKeyTests
{
    private const string Token = "a1b2c3d4e5f60718293a4b5c6d7e8f90";

    private static string KeyLine(int version) => $"{version}={Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}";

    [Fact]
    public void A_token_round_trips_and_the_ciphertext_does_not_hold_it()
    {
        var keys = CampusVirtualKeyRing.Parse([KeyLine(1)], "test");
        var user = Guid.NewGuid();

        var encrypted = keys.Protect(user, Token);

        Assert.Equal(Token, keys.Unprotect(user, encrypted));
        Assert.Equal(1, encrypted.KeyVersion);
        Assert.Equal(12, encrypted.Nonce.Length);
        Assert.Equal(Token.Length + 16, encrypted.Ciphertext.Length);
        Assert.DoesNotContain(Token, Encoding.Latin1.GetString(encrypted.Ciphertext), StringComparison.Ordinal);
        Assert.NotEqual(encrypted.Nonce, keys.Protect(user, Token).Nonce); // a fresh nonce every time
    }

    [Fact]
    public void A_row_moved_to_another_account_or_altered_does_not_decrypt()
    {
        var keys = CampusVirtualKeyRing.Parse([KeyLine(1)], "test");
        var encrypted = keys.Protect(Guid.NewGuid(), Token);

        Assert.Null(keys.Unprotect(Guid.NewGuid(), encrypted));

        var altered = (byte[])encrypted.Ciphertext.Clone();
        altered[0] ^= 1;
        Assert.Null(keys.Unprotect(Guid.NewGuid(), encrypted with { Ciphertext = altered }));
    }

    [Fact]
    public void A_new_key_version_encrypts_and_the_old_one_still_decrypts()
    {
        var one = KeyLine(1);
        var user = Guid.NewGuid();
        var old = CampusVirtualKeyRing.Parse([one], "test").Protect(user, Token);

        var rotated = CampusVirtualKeyRing.Parse(["# rotated 2027-01-01", one, "", KeyLine(2)], "test");

        Assert.Equal(2, rotated.CurrentVersion);
        Assert.Equal(Token, rotated.Unprotect(user, old));
        Assert.Equal(2, rotated.Protect(user, Token).KeyVersion);
        // A version that left the file: the row can't be read (the student connects again).
        Assert.Null(CampusVirtualKeyRing.Parse([KeyLine(2)], "test").Unprotect(user, old));
    }

    [Theory]
    [InlineData("1=not base64!")]
    [InlineData("1=AAAA")] // 3 bytes
    [InlineData("0=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("v1=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("# only a comment")]
    public void A_bad_key_file_fails_without_showing_a_key(string line)
    {
        var e = Assert.Throws<InvalidOperationException>(() => CampusVirtualKeyRing.Parse([line], "keys"));
        Assert.DoesNotContain("AAAA", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_version_listed_twice_fails() =>
        Assert.Throws<InvalidOperationException>(() => CampusVirtualKeyRing.Parse([KeyLine(1), KeyLine(1)], "keys"));

    [Fact]
    public void A_missing_key_file_fails_the_start() =>
        Assert.Throws<InvalidOperationException>(() => CampusVirtualKeyRing.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())));
}

/// <summary>What a client posts to connect, and whose Campus Virtual account it is.</summary>
public sealed class CampusVirtualTokenTests
{
    private const string Token = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string SiteId = "9f8e7d6c5b4a39281706f5e4d3c2b1a0";

    private static string Payload(string text, bool urlSafe = false)
    {
        var base64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(text));
        return urlSafe ? base64.Replace('+', '-').Replace('/', '_').TrimEnd('=') : base64;
    }

    [Fact]
    public void The_bare_token_and_every_shape_of_the_launch_payload_give_the_token()
    {
        Assert.Equal(Token, CampusVirtualToken.Parse(Token));
        Assert.Equal(Token, CampusVirtualToken.Parse($"  {Token} "));
        Assert.Equal(Token, CampusVirtualToken.Parse(Payload($"{SiteId}:::{Token}")));
        // The private token is dropped: never stored, never sent.
        Assert.Equal(Token, CampusVirtualToken.Parse(Payload($"{SiteId}:::{Token}:::PrivateTokenAbcXyz123")));
        Assert.Equal(Token, CampusVirtualToken.Parse(Payload($"{SiteId}:::{Token}:::PrivateTokenAbcXyz123", urlSafe: true)));
        Assert.Equal(Token, CampusVirtualToken.Parse("campuspulse://token=" + Uri.EscapeDataString(Payload($"{SiteId}:::{Token}"))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A1B2C3D4E5F60718293A4B5C6D7E8F90")] // Moodle's tokens are lowercase
    [InlineData("a1b2c3d40123456789abcdef0123456")]
    [InlineData("not base64 at all")]
    public void Anything_else_is_not_a_token(string input) => Assert.Null(CampusVirtualToken.Parse(input));

    [Theory]
    [InlineData("9f8e7d6c:::a1b2c3d4e5f60718293a4b5c6d7e8f90")]
    [InlineData("9f8e7d6c5b4a39281706f5e4d3c2b1a0:::a1b2c3d4")]
    [InlineData("9f8e7d6c5b4a39281706f5e4d3c2b1a0:::a1b2c3d4e5f60718293a4b5c6d7e8f90:::a:::b")]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f90")]
    public void A_malformed_payload_is_not_a_token(string decoded) => Assert.Null(CampusVirtualToken.Parse(Payload(decoded)));

    /// <summary>Exactly by email when Moodle gives the account's own (case-insensitive), whatever the username.</summary>
    [Theory]
    [InlineData("ana.pop", "Ana.Pop@Student.UPT.ro", "ana.pop@student.upt.ro", true)]
    [InlineData("x123", "ana.pop@student.upt.ro", "ana.pop@student.upt.ro", true)] // the username doesn't matter then
    [InlineData("ana.pop", "ana.pop@example.invalid", "ana.pop@example.invalid", true)]
    [InlineData("ana.pop", "ana.popa@student.upt.ro", "ana.pop@student.upt.ro", false)] // the username matches, the email doesn't
    [InlineData("ana.pop", "ana.pop@upt.ro", "ana.pop@student.upt.ro", false)]
    [InlineData("ana.pop", "ana.pop@student.upt.ro", null, false)]
    public void By_email_when_moodle_gives_one(string username, string moodleEmail, string? uptEmail, bool matches) =>
        Assert.Equal(matches, CampusVirtualToken.IsUptAccount(username, moodleEmail, uptEmail));

    /// <summary>Without an email from Moodle: the username is the UPT address's local part (cv.upt.ro), or the address.</summary>
    [Theory]
    [InlineData("ana.pop", "ana.pop@student.upt.ro", true)]
    [InlineData("Ana.Pop", "ana.pop@student.upt.ro", true)]
    [InlineData("ana.pop@student.upt.ro", "ana.pop@student.upt.ro", true)]
    [InlineData("ion.popescu", "ion.popescu@upt.ro", true)]
    [InlineData("ana.pop", "ana.popa@student.upt.ro", false)]
    [InlineData("ana.popa", "ana.pop@student.upt.ro", false)]
    [InlineData("ana.pop", "ana.pop@gmail.com", false)] // only UPT's own addresses count
    [InlineData("ana.pop", "ana.pop@student.upt.ro.example.com", false)]
    [InlineData("", "ana.pop@student.upt.ro", false)]
    [InlineData("ana.pop", null, false)]
    public void By_username_only_when_moodle_gives_no_email(string username, string? uptEmail, bool matches)
    {
        Assert.Equal(matches, CampusVirtualToken.IsUptAccount(username, null, uptEmail));
        Assert.Equal(matches, CampusVirtualToken.IsUptAccount(username, " ", uptEmail));
    }
}

/// <summary>The Moodle client: only the allow-listed functions go out, Moodle's answers are checked, and each call is
/// logged without the token.</summary>
public sealed class MoodleClientTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly MoodleSession Session = new(Guid.Parse("01938a4b-0000-7000-8000-000000000001"), Token);

    private static (MoodleClient Client, FakeMoodle Moodle, CollectingLoggerProvider Logs) Make()
    {
        var moodle = new FakeMoodle();
        moodle.Tokens[Token] = (3301, "ana.pop", "Pop Ana");
        var logs = new CollectingLoggerProvider();
        var client = new MoodleClient(new HttpClient(moodle) { BaseAddress = new Uri("https://cv.test/") },
            Options.Create(new CampusVirtualOptions()), new Logger<MoodleClient>(LoggerFactory.Create(b => b.AddProvider(logs))));
        return (client, moodle, logs);
    }

    [Theory]
    [InlineData("tool_mobile_call_external_functions")]
    [InlineData("tool_mobile_get_autologin_key")]
    [InlineData("core_user_get_users")]
    [InlineData("core_user_update_users")]
    [InlineData("mod_assign_view_assign")]
    [InlineData("mod_quiz_view_attempt_review")]
    public async Task An_unlisted_function_never_goes_out(string function)
    {
        var (client, moodle, _) = Make();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadAsync(Session, function, null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.WriteAsync(Session, function, new MoodleParams(), CancellationToken.None));

        Assert.Empty(moodle.Calls);
    }

    [Fact]
    public async Task A_write_is_never_sent_as_a_read_nor_a_read_as_a_write()
    {
        var (client, moodle, _) = Make();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadAsync(Session, MoodleFunctions.SaveSubmission, new MoodleParams().Add("assignmentid", 1), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.WriteAsync(Session, MoodleFunctions.SiteInfo, new MoodleParams(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadAsync(Session, MoodleFunctions.SiteInfo, new MoodleParams().Add("wsfunction", "core_user_update_users"), CancellationToken.None));

        Assert.Empty(moodle.Calls);
    }

    /// <summary>core_user_get_users_by_field reads the token's own record only: field=id, one id. Any other lookup (by
    /// email, username, several users) never goes out.</summary>
    [Fact]
    public async Task The_user_lookup_goes_out_only_for_one_id()
    {
        var (client, moodle, _) = Make();

        foreach (var parameters in new[]
                 {
                     new MoodleParams().Add("field", "email").Add("values[0]", "ana.pop@student.upt.ro"),
                     new MoodleParams().Add("field", "username").Add("values[0]", "ana.pop"),
                     new MoodleParams().Add("field", "id").AddList("values", [3301, 3302]),
                     new MoodleParams().Add("field", "id").Add("values[0]", "-1"),
                     new MoodleParams(),
                 })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.ReadAsync(Session, MoodleFunctions.OwnUser, parameters, CancellationToken.None));
        }

        Assert.Empty(moodle.Calls);
        Assert.Equal("ana.pop@student.upt.ro", await client.ReadOwnEmailAsync(Session, 3301, CancellationToken.None));
        moodle.Emails[3301] = null;
        Assert.Null(await client.ReadOwnEmailAsync(Session, 3301, CancellationToken.None));
        Assert.Null(await client.ReadOwnEmailAsync(Session, 9999, CancellationToken.None)); // not its own: nothing comes back
    }

    [Fact]
    public void The_lists_hold_nothing_that_is_never_allowed()
    {
        foreach (var function in MoodleFunctions.Read.Concat(MoodleFunctions.Write))
        {
            Assert.False(MoodleFunctions.IsNever(function), function);
        }

        // A function is a read or a write; the one on both is tool_mobile_get_content, whose every use is pinned as one or the
        // other (MobileContent.Check, MobileContentTests).
        Assert.Equal([MoodleFunctions.MobileContent], MoodleFunctions.Read.Intersect(MoodleFunctions.Write));
        Assert.True(MoodleFunctions.IsNever("tool_mobile_call_external_functions"));
        Assert.True(MoodleFunctions.IsNever("core_auth_confirm_user"));
        Assert.True(MoodleFunctions.IsNever("mod_resource_view_resource"));
    }

    [Fact]
    public async Task Moodle_errors_come_as_HTTP_200_and_are_failures()
    {
        var (client, moodle, _) = Make();

        moodle.Tokens.Clear();
        await Assert.ThrowsAsync<MoodleTokenRefusedException>(() => client.ReadAsync(Session, MoodleFunctions.SiteInfo, null, CancellationToken.None));

        moodle.Override = _ => FakeMoodle.Json(new { exception = "require_login_exception", errorcode = "requireloginerror", message = "Course or activity not accessible. (Not enrolled)" });
        var error = await Assert.ThrowsAsync<MoodleErrorException>(() =>
            client.ReadAsync(Session, MoodleFunctions.CompletionStatus, new MoodleParams().Add("courseid", 9), CancellationToken.None));
        Assert.Equal(("requireloginerror", "Course or activity not accessible. (Not enrolled)"), (error.ErrorCode, error.MoodleMessage));

        moodle.Override = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.Equal("HTTP 502", (await Assert.ThrowsAsync<MoodleUnavailableException>(() =>
            client.ReadAsync(Session, MoodleFunctions.SiteInfo, null, CancellationToken.None))).Reason);

        moodle.Override = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>maintenance</html>") };
        await Assert.ThrowsAsync<MoodleUnavailableException>(() => client.ReadAsync(Session, MoodleFunctions.SiteInfo, null, CancellationToken.None));
    }

    /// <summary>Moodle answers <c>accessexception</c> to an expired token (and deletes it: the next call says
    /// <c>invalidtoken</c>), but also when the web service is off or lacks the function: only the first is a dead token
    /// (api#157). For a read, a write, an upload and a download.</summary>
    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("upload")]
    [InlineData("download")]
    public async Task An_access_exception_means_a_dead_token_only_when_Moodle_no_longer_knows_it(string kind)
    {
        var (client, moodle, _) = Make();
        static HttpResponseMessage Refusal(string code) => FakeMoodle.Json(new { exception = "webservice_access_exception", errorcode = code, message = "Access control exception" });
        Task Call() => kind switch
        {
            "read" => client.ReadAsync(Session, MoodleFunctions.CompletionStatus, new MoodleParams().Add("courseid", 9), CancellationToken.None),
            "write" => client.WriteAsync(Session, MoodleFunctions.SaveSubmission, new MoodleParams().Add("assignmentid", 4), CancellationToken.None),
            "upload" => client.UploadDraftFileAsync(Session, 77, "a.txt", null, new MemoryStream([1]), 1, CancellationToken.None),
            _ => client.GetFileAsync(Session, "/webservice/pluginfile.php/5/mod_resource/content/0/a.pdf", null, null, CancellationToken.None),
        };
        int Asked() => moodle.CallsOf(MoodleFunctions.SiteInfo).Count();

        // The token works: this function isn't in the service.
        moodle.Override = call => call.Function == MoodleFunctions.SiteInfo ? null : Refusal("accessexception");
        Assert.Equal("accessexception", (await Assert.ThrowsAsync<MoodleErrorException>(Call)).ErrorCode);
        Assert.Equal(1, Asked());

        // The web service is off: nothing answers, the token included.
        moodle.Override = _ => Refusal("accessexception");
        await Assert.ThrowsAsync<MoodleUnavailableException>(Call);
        Assert.Equal(2, Asked()); // once, not again and again

        moodle.Override = call => call.Function == MoodleFunctions.SiteInfo ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Refusal("accessexception");
        await Assert.ThrowsAsync<MoodleUnavailableException>(Call);

        // It expired: deleted by the first call.
        moodle.Override = call => Refusal(call.Function == MoodleFunctions.SiteInfo ? "invalidtoken" : "accessexception");
        await Assert.ThrowsAsync<MoodleTokenRefusedException>(Call);
    }

    [Fact]
    public async Task A_write_with_warnings_or_status_false_did_not_happen()
    {
        var (client, moodle, _) = Make();

        moodle.Override = _ => FakeMoodle.Json(new[]
        {
            new { item = "The word limit for this assignment is 50 words. You are trying to submit 60 words.", itemid = 4, warningcode = "couldnotsavesubmission", message = "Could not save submission." },
        });
        var refused = await Assert.ThrowsAsync<MoodleWriteRefusedException>(() =>
            client.WriteAsync(Session, MoodleFunctions.SaveSubmission, new MoodleParams().Add("assignmentid", 4), CancellationToken.None));
        Assert.Equal(["The word limit for this assignment is 50 words. You are trying to submit 60 words."], refused.Reasons);

        moodle.Override = _ => FakeMoodle.Json(new[] { new { item = "User id: 3, Assignment id: 4 Notices:", itemid = 4, warningcode = "couldnotsubmitforgrading", message = "Could not submit &lt;b&gt;for&lt;/b&gt; grading" } });
        refused = await Assert.ThrowsAsync<MoodleWriteRefusedException>(() =>
            client.WriteAsync(Session, MoodleFunctions.SubmitForGrading, new MoodleParams().Add("assignmentid", 4), CancellationToken.None));
        Assert.Equal(["Could not submit for grading"], refused.Reasons);

        moodle.Override = _ => FakeMoodle.Json(new { status = false, warnings = Array.Empty<object>() });
        await Assert.ThrowsAsync<MoodleWriteRefusedException>(() =>
            client.WriteAsync(Session, MoodleFunctions.UpdateCompletionManually, new MoodleParams().Add("cmid", 1).Add("completed", true), CancellationToken.None));

        moodle.Override = _ => FakeMoodle.Json(Array.Empty<object>());
        await client.WriteAsync(Session, MoodleFunctions.SaveSubmission, new MoodleParams().Add("assignmentid", 4), CancellationToken.None);
    }

    [Fact]
    public async Task Every_call_is_logged_with_the_account_function_and_outcome_never_the_token()
    {
        var (client, moodle, logs) = Make();

        await client.ReadAsync(Session, MoodleFunctions.SiteInfo, null, CancellationToken.None);
        moodle.Tokens.Clear();
        await Assert.ThrowsAsync<MoodleTokenRefusedException>(() => client.ReadAsync(Session, MoodleFunctions.SiteInfo, null, CancellationToken.None));

        var lines = logs.Entries.Where(e => e.Category == typeof(MoodleClient).FullName).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line =>
        {
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.Contains(Session.UserId.ToString(), line.Message, StringComparison.Ordinal);
            Assert.Contains("core_webservice_get_site_info", line.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, line.Message, StringComparison.Ordinal);
        });
        Assert.Contains(": ok in ", lines[0].Message, StringComparison.Ordinal);
        Assert.Contains(": token-refused in ", lines[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, Session.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_goes_to_the_draft_area_with_exactly_its_declared_length()
    {
        var (client, moodle, _) = Make();
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n");

        await client.UploadDraftFileAsync(Session, 77, "Report.PDF", "application/pdf", new MemoryStream(bytes), bytes.Length, CancellationToken.None);

        var file = Assert.Single(moodle.Drafts[77]);
        Assert.Equal(("file_1", "Report.PDF"), (file.FieldName, file.FileName));
        Assert.Equal(bytes, file.Bytes);
        Assert.Equal(("draft", Token), (moodle.Calls[0].Fields["filearea"], moodle.Calls[0].Token));

        await Assert.ThrowsAsync<UploadTooShortException>(() =>
            client.UploadDraftFileAsync(Session, 78, "short.pdf", null, new MemoryStream(bytes), bytes.Length + 5, CancellationToken.None));
    }
}

/// <summary>The rules ported from mobile's <c>assign.ts</c> and <c>activities.ts</c>, on answers shaped as cv.upt.ro's.</summary>
public sealed class CampusVirtualRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static CampusVirtualAssignment Parse(JsonObject assignment) =>
        Assert.Single(Assignments.Parse(JsonSerializer.SerializeToElement(new JsonObject
        {
            ["courses"] = new JsonArray { new JsonObject { ["id"] = 7, ["fullname"] = "Mobile Systems &amp; Applications", ["shortname"] = "MSA", ["assignments"] = new JsonArray { assignment } } },
            ["warnings"] = new JsonArray(),
        })));

    private static SubmissionState State(string status = "new", bool canEdit = true, bool canSubmit = true, bool locked = false,
        long? extension = null) =>
        Assignments.ParseSubmission(JsonSerializer.SerializeToElement(new JsonObject
        {
            ["lastattempt"] = new JsonObject
            {
                ["submission"] = new JsonObject { ["status"] = status, ["timemodified"] = 1764100000, ["plugins"] = new JsonArray() },
                ["canedit"] = canEdit,
                ["cansubmit"] = canSubmit,
                ["locked"] = locked,
                ["graded"] = false,
                ["gradingstatus"] = "notgraded",
                ["extensionduedate"] = extension,
            },
        }));

    [Fact]
    public void An_assignment_is_read_with_its_rules()
    {
        var rules = Parse(FakeMoodle.Assignment(4, 40, 7, "Lab 3 &#39;report&#39;", onlineText: true, wordLimit: 50, files: true, maxFiles: 2,
            maxBytes: 1048576, fileTypes: ".pdf, document", drafts: true, statement: true, due: 1765000000));

        Assert.Equal((4L, 40L, 7L, "Mobile Systems & Applications", "Lab 3 'report'"), (rules.Id, rules.Cmid, rules.CourseId, rules.CourseName, rules.Name));
        Assert.Equal((50, true), (rules.OnlineText!.WordLimit, rules.Drafts));
        Assert.Equal((2, 1048576L, false), (rules.Files!.MaxFiles, rules.Files.MaxBytes, rules.Files.UnknownTypes));
        Assert.Contains(".docx", rules.Files.Types);
        Assert.Equal(".pdf", rules.Files.Types[0]);
        Assert.StartsWith("This submission is my own work", rules.Statement, StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765000000), rules.DueAt);
        Assert.Null(rules.OpensAt);
    }

    [Theory]
    [InlineData("*", 0, false)]
    [InlineData(".pdf .TXT", 2, false)]
    [InlineData("application/pdf image/png", 2, false)]
    [InlineData(".pdf some_new_group", 1, true)]
    public void Accepted_types_become_extensions_and_an_unknown_one_blocks_uploads(string list, int count, bool unknown)
    {
        var (types, isUnknown) = Assignments.FileTypes(list);
        Assert.Equal((count, unknown), (types.Count, isUnknown));
    }

    [Fact]
    public void What_the_student_may_do_follows_Moodle_and_the_dates()
    {
        var rules = Parse(FakeMoodle.Assignment(4, 40, 7, "A", onlineText: true, drafts: true));
        Assert.Equal(new CampusVirtualActions(true, false, null), Assignments.Allowed(rules, State(), Now));
        Assert.Equal(new CampusVirtualActions(true, true, null), Assignments.Allowed(rules, State("draft"), Now));
        Assert.Equal(CampusVirtualNotEditable.Locked, Assignments.Allowed(rules, State(locked: true), Now).Reason);
        Assert.Equal(CampusVirtualNotEditable.Submitted, Assignments.Allowed(rules, State("submitted", canEdit: false, canSubmit: false), Now).Reason);
        Assert.Equal(CampusVirtualNotEditable.NotAllowed, Assignments.Allowed(rules, State(canEdit: false), Now).Reason);

        var later = Parse(FakeMoodle.Assignment(5, 50, 7, "B", onlineText: true, opens: Now.AddDays(1).ToUnixTimeSeconds()));
        Assert.Equal(CampusVirtualNotEditable.NotOpen, Assignments.Allowed(later, State(), Now).Reason);

        var closed = Parse(FakeMoodle.Assignment(6, 60, 7, "C", onlineText: true, cutoff: Now.AddDays(-1).ToUnixTimeSeconds()));
        Assert.Equal(CampusVirtualNotEditable.Closed, Assignments.Allowed(closed, State(), Now).Reason);
        Assert.True(Assignments.Allowed(closed, State(extension: Now.AddDays(1).ToUnixTimeSeconds()), Now).Edit); // an extension
        Assert.Equal(CampusVirtualNotEditable.Closed, Assignments.Allowed(closed, State(extension: Now.AddHours(-1).ToUnixTimeSeconds()), Now).Reason);

        // An extension that ended before the cut-off: Moodle takes the work until the cut-off.
        var open = Parse(FakeMoodle.Assignment(8, 80, 7, "E", onlineText: true, cutoff: Now.AddDays(1).ToUnixTimeSeconds()));
        Assert.True(Assignments.Allowed(open, State(extension: Now.AddDays(-1).ToUnixTimeSeconds()), Now).Edit);

        var nothing = Parse(FakeMoodle.Assignment(7, 70, 7, "D"));
        Assert.Equal(CampusVirtualNotEditable.NothingToSubmit, Assignments.Allowed(nothing, State(), Now).Reason);
    }

    [Fact]
    public void A_group_assignment_is_changed_on_Campus_Virtual_only()
    {
        // Moodle allows it, but the student's own record says nothing about the group's work a save would replace (api#147).
        var rules = Parse(FakeMoodle.Assignment(4, 40, 7, "A", onlineText: true, files: true, drafts: true, group: true));
        Assert.True(rules.GroupWork);
        Assert.False(Parse(FakeMoodle.Assignment(4, 40, 7, "A", onlineText: true)).GroupWork);
        Assert.Equal(new CampusVirtualActions(false, false, CampusVirtualNotEditable.NeedsCampusVirtual), Assignments.Allowed(rules, State("draft"), Now));

        // What stops everyone is said first.
        Assert.Equal(CampusVirtualNotEditable.Locked, Assignments.Allowed(rules, State(locked: true), Now).Reason);
        Assert.Equal(CampusVirtualNotEditable.Submitted, Assignments.Allowed(rules, State("submitted", canEdit: false, canSubmit: false), Now).Reason);
        var closed = Parse(FakeMoodle.Assignment(6, 60, 7, "C", onlineText: true, cutoff: Now.AddDays(-1).ToUnixTimeSeconds(), group: true));
        Assert.Equal(CampusVirtualNotEditable.Closed, Assignments.Allowed(closed, State(), Now).Reason);
    }

    /// <summary>The numbers are Moodle's own: what its word limit's refusal said for each text on the lab (2026-12-23).</summary>
    [Theory]
    [InlineData("<p>See https://example.org/a/b/c?x=1&amp;y=2 e.g. i.e. U.S.A. for more-details</p>", 7)]
    [InlineData("<ul><li>• one</li><li>• two - three</li><li>– four</li></ul>", 7)]
    [InlineData("<p>one—two – three-four 5–6</p>", 5)]
    [InlineData("<p>a — b – c - d</p>", 5)]
    [InlineData("<p>f<strong>oo</strong>bar baz<br>qux<br />quux</p><p>next</p>", 5)]
    [InlineData("<table><tr><td>a</td><td>b</td></tr></table>", 2)]
    [InlineData("<p>one&nbsp;two three&#160;four</p>", 4)]
    [InlineData("<p>a &lt; b &amp;&amp; c &gt; d &lt;tag&gt;</p>", 8)]
    [InlineData("<p>if (a &lt;b) x_y = 1.5;</p>", 6)]
    [InlineData("<p>Ștergerea fișierelor, snake_case și numere 2,5 merg bine</p>", 8)]
    [InlineData("<p>da 😀 nu 👍🏽 ok</p>", 5)]
    [InlineData("<p>a\tb\n c</p>", 3)]
    [InlineData("<p>one\r\ntwo</p>\r\n<p>three</p>", 3)]
    [InlineData("<p>don't “stop” l'eau &#039;x&#039; &quot;y&quot;</p>", 5)]
    [InlineData("<p>a\u200bb c\u3000d\u2003e</p>", 4)]
    [InlineData("one two three\nfour", 4)]
    [InlineData("", 0)]
    public void Words_are_counted_as_Moodle_counts_them(string text, int words) => Assert.Equal(words, MoodleText.CountWords(text));

    [Theory]
    [InlineData("Lab 3 & 4's.txt", "Lab 3  4s.txt")] // measured on the lab
    [InlineData("Schiță & notă.png", "Schiță  notă.png")]
    [InlineData("a<b>\"c\"`|:d.pdf", "abcd.pdf")]
    [InlineData("notes\u0007.md", "notes.md")]
    [InlineData("raport (final) v2_ok-1.pdf", "raport (final) v2_ok-1.pdf")]
    [InlineData("..", "")]
    [InlineData("&", "")]
    public void File_names_are_kept_as_Moodle_keeps_them(string name, string kept) => Assert.Equal(kept, MoodleText.FileName(name));

    [Fact]
    public void Text_and_files_are_checked_against_the_rules()
    {
        var rules = Parse(FakeMoodle.Assignment(4, 40, 7, "A", onlineText: true, wordLimit: 3, files: true, maxFiles: 2, maxBytes: 100,
            fileTypes: ".pdf"));

        Assert.Null(Assignments.CheckText("one two three", rules));
        Assert.Equal(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooManyWords, Words: 4, Limit: 3),
            Assignments.CheckText("one two three four", rules));

        Assert.Empty(Assignments.CheckFiles([new PickedFile("Report.PDF", 100)], rules));
        var problems = Assignments.CheckFiles([new PickedFile("a.pdf", 1), new PickedFile("notes.txt", 101), new PickedFile("c.pdf", 1)], rules);
        Assert.Equal([CampusVirtualInputProblemKind.TooMany, CampusVirtualInputProblemKind.WrongType, CampusVirtualInputProblemKind.TooBig],
            problems.Select(p => p.Kind));

        var unknown = Parse(FakeMoodle.Assignment(5, 50, 7, "B", files: true, fileTypes: "some_new_group"));
        Assert.Equal(CampusVirtualInputProblemKind.TypesUnknown, Assert.Single(Assignments.CheckFiles([new PickedFile("a.pdf", 1)], unknown)).Kind);
    }

    [Theory]
    [InlineData("/webservice/pluginfile.php/74/mod_resource/content/0/slides.pptx?forcedownload=1", true)]
    [InlineData("/webservice/pluginfile.php/90/mod_assign/intro/Cerinte.docx", true)]
    [InlineData("/moodle/webservice/pluginfile.php/12/course/section/4/plan.docx", true)]
    [InlineData("/webservice/pluginfile.php/228/assignsubmission_file/submission_files/345/raport.docx", false)]
    [InlineData("/webservice/pluginfile.php/228/assignfeedback_file/feedback_files/9/nota.docx", false)]
    [InlineData("/webservice/pluginfile.php/143/question/response_attachments/7/1/99/eseu.docx", false)]
    [InlineData("/webservice/pluginfile.php/5/user/private/mod_resource/x.docx", false)]
    [InlineData("/webservice/pluginfile.php/5", false)]
    public void A_file_is_a_courses_or_a_students_by_its_part_of_Moodle(string path, bool course) =>
        Assert.Equal(course, CampusVirtualFiles.IsCourseContent(path));

    /// <summary>An image pasted into the online text, as Moodle's web service gives it (recorded on the lab).</summary>
    [Fact]
    public void A_texts_own_files_go_back_as_Moodle_stores_them()
    {
        const string given = "<p>My screenshot: <img src=\"http://localhost:8095/webservice/pluginfile.php/105/assignsubmission_onlinetext/"
            + "submissions_onlinetext/414/ecran%201.png\" alt=\"s\" /></p>";

        Assert.True(MoodleText.HasEmbeddedFiles(given));
        Assert.Equal("<p>My screenshot: <img src=\"@@PLUGINFILE@@/ecran%201.png\" alt=\"s\" /></p>", MoodleText.Stored(given, 414));
        Assert.Equal(given, MoodleText.Stored(given, 41)); // another submission's file stays a link to it
        Assert.Equal(given, MoodleText.Stored(given, null));
    }

    [Theory]
    [InlineData("<p>Just <strong>text</strong> and a <a href=\"https://example.com/a.png\">link</a></p>", false)]
    [InlineData("<p><img src=\"https://example.com/a.png\"></p>", true)]
    [InlineData("<p><video controls><source src=\"https://example.com/a.mp4\"></video></p>", true)]
    [InlineData("<p>a &lt;img b</p>", false)]
    public void Media_in_the_text_cant_be_kept_by_plain_text(string html, bool embedded) =>
        Assert.Equal(embedded, MoodleText.HasEmbeddedFiles(html));

    /// <summary>What an edit in the apps would lose, and what Moodle's editors add to plain text by themselves (which doesn't
    /// count).</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("just text", false)]
    [InlineData("<p>One</p><p>Two &lt;b&gt;<br>three &amp; four</p>", false)]
    [InlineData("<p dir=\"ltr\" style=\"text-align: left;\">One<br></p><div class=\"text_to_html\"><span lang=\"en\">two</span></div>", false)]
    [InlineData("<p>One <strong>two</strong></p>", true)]
    [InlineData("<ul><li>One</li></ul>", true)]
    [InlineData("<p>See <a href=\"https://example.com\">this</a></p>", true)]
    [InlineData("<p><span style=\"color: red;\">One</span></p>", true)]
    [InlineData("<p style=\"text-align: center;\">One</p>", true)]
    [InlineData("<p style=\"text-align: left; font-size: 20px\">One</p>", true)]
    [InlineData("<p align=\"right\">One</p>", true)]
    [InlineData("<p><img src=\"https://example.com/a.png\"></p>", true)]
    [InlineData("<h3>One</h3>", true)]
    public void Formatting_is_more_than_paragraphs_and_line_breaks(string html, bool formatted) =>
        Assert.Equal(formatted, MoodleText.HasFormatting(html));

    [Fact]
    public void Text_goes_to_Moodle_as_paragraphs_and_comes_back_as_lines()
    {
        var html = MoodleText.TextToHtml("Line <one> & \"two\"\r\n\n  \nLine two");
        Assert.Equal("<p>Line &lt;one&gt; &amp; &quot;two&quot;</p><p>Line two</p>", html);
        Assert.Equal("Line <one> & \"two\"\nLine two", MoodleText.HtmlToText(html));
        // Warnings come escaped twice: decoded twice, then their tags dropped.
        Assert.Equal("Could not save it", MoodleText.Plain("Could not save &amp;lt;b&amp;gt;it&amp;lt;/b&amp;gt;"));
    }

    [Fact]
    public void Deadlines_come_soonest_first_with_their_activity()
    {
        var events = JsonSerializer.SerializeToElement(new
        {
            events = new object[]
            {
                new { id = 2, name = "Quiz 2 closes", activityname = "Quiz 2", modulename = "quiz", instance = 900, eventtype = "close", timesort = 1765100000,
                    overdue = false, url = "https://cv.upt.ro/mod/quiz/view.php?id=480129", course = new { id = 1643, shortname = "SEF", fullname = "Software Engineering &amp; Fundamentals" },
                    action = new { name = "Attempt quiz now", url = "https://cv.upt.ro/mod/quiz/view.php?id=480129", itemcount = 1, actionable = true } },
                new { id = 1, name = "Lab 3 is due", activityname = "Lab &#39;3&#39;", modulename = "assign", instance = 447940, eventtype = "due", timesort = 1765000000,
                    overdue = true, url = "https://cv.upt.ro/mod/assign/view.php?id=447940", course = new { id = 7, shortname = "MSA", fullname = "MSA" },
                    action = new { name = "Add submission", url = "", itemcount = 1, actionable = true } },
            },
            firstid = 1,
            lastid = 2,
        });

        var deadlines = Activities.ParseDeadlines(events);

        Assert.Equal([1L, 2L], deadlines.Select(d => d.Id));
        Assert.Equal(("Lab '3'", 447940L, true, "Add submission"), (deadlines[0].ActivityName, deadlines[0].Cmid, deadlines[0].Overdue, deadlines[0].ActionName));
        Assert.Equal((480129L, "Software Engineering & Fundamentals"), (deadlines[1].Cmid, deadlines[1].Course!.FullName));
    }

    [Fact]
    public void Only_manual_untouched_completion_can_be_marked_by_hand()
    {
        var statuses = Activities.ParseCompletion(JsonSerializer.SerializeToElement(new
        {
            statuses = new object[]
            {
                new { cmid = 1, modname = "page", instance = 11, state = 0, timecompleted = 0, tracking = 1, overrideby = (int?)null, valueused = false,
                    hascompletion = true, isautomatic = false, istrackeduser = true, uservisible = true },
                new { cmid = 2, modname = "assign", instance = 12, state = 1, timecompleted = 1764000000, tracking = 2, overrideby = (int?)null, valueused = false,
                    hascompletion = true, isautomatic = true, istrackeduser = true, uservisible = true },
                new { cmid = 3, modname = "page", instance = 13, state = 3, timecompleted = 1764000000, tracking = 1, overrideby = (int?)42, valueused = false,
                    hascompletion = true, isautomatic = false, istrackeduser = true, uservisible = true },
            },
            warnings = Array.Empty<object>(),
        }));

        Assert.Equal([true, false, false], statuses.Select(s => s.CanMarkManually));
        Assert.Equal([false, true, true], statuses.Select(s => s.Done));
        Assert.Equal((CampusVirtualCompletionState.CompleteFail, CampusVirtualCompletionTracking.Manual, true), (statuses[2].State, statuses[2].Tracking, statuses[2].Overridden));
    }

    [Fact]
    public void A_connection_keeps_only_ciphertext()
    {
        var keys = CampusVirtualKeyRing.Ephemeral();
        var user = Guid.NewGuid();
        var row = new CampusVirtualConnection(user, keys.Protect(user, "0123456789abcdef0123456789abcdef"), new MoodleAccount(5, "ana", "Ana"),
            Now.AddDays(84), Now);
        Assert.Equal("0123456789abcdef0123456789abcdef", keys.Unprotect(user, row.Token!));
        Assert.False(row.Used(Now.AddMinutes(1)));
        Assert.True(row.Used(Now.AddMinutes(6)));

        // Refused: nothing of the token is left, the account it was stays; a new token clears the refusal.
        row.Refused(Now.AddDays(2));
        Assert.Null(row.Ciphertext);
        Assert.Null(row.Nonce);
        Assert.Null(row.KeyVersion);
        Assert.Null(row.ExpiresAt);
        Assert.Null(row.Token);
        Assert.Equal((Now.AddDays(2), "ana"), (row.RefusedAt!.Value, row.MoodleUsername));
        row.NewToken(keys.Protect(user, "fedcba9876543210fedcba9876543210"), new MoodleAccount(5, "ana", "Ana"), Now.AddDays(87), Now.AddDays(3));
        Assert.Null(row.RefusedAt);
        Assert.Equal(Now.AddDays(3), row.ConnectedAt);
    }
}

/// <summary>How the app sets the Moodle client up, without a database.</summary>
public sealed class CampusVirtualSetupTests
{
    /// <summary>The default proxy (<c>UseProxy</c> on, no <c>Proxy</c> of its own: on the Pi, <c>HTTPS_PROXY</c>), and at
    /// most <c>CampusVirtual:MaxConnections</c> connections to Campus Virtual for calls and as many for downloads (tinyproxy's
    /// <c>MaxClients</c> is sized for both), so one environment can't take every tunnel of the egress proxy stage and prod
    /// share.</summary>
    [Theory]
    [InlineData(nameof(MoodleClient))]
    [InlineData(MoodleClient.Downloads)]
    public void The_Moodle_client_keeps_the_default_proxy_and_caps_its_connections(string client)
    {
        using var app = new CampusPulseAppFactory();

        var handler = app.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(client);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Equal((true, (System.Net.IWebProxy?)null, 16), (sockets.UseProxy, sockets.Proxy, sockets.MaxConnectionsPerServer));
    }
}
