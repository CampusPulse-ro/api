using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Tests;

/// <summary>Linking UPT is a second way into the account, so an account with an email of its own confirms it there, and hears of it (api#263).</summary>
public sealed class UptLinkCodeTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string Link = "/me/identities/upt-microsoft";

    private static string NewOid() => "oid-" + Guid.NewGuid().ToString("N");

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    /// <summary>An account signed in with an email code, and out of the time that code counts for.</summary>
    private static async Task<(TokenResponse Account, string Email)> SignedInEarlier(AccountsApp app, string? email = null)
    {
        email ??= AccountsApp.NewEmail();
        var account = await app.SignInByEmail(email);
        app.Clock.Advance(UptLinkEndpoints.CodeCounts);
        return (account, email);
    }

    private static Task<HttpResponseMessage> LinkTo(AccountsApp app, TokenResponse account, string oid) =>
        app.Post(Link, new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);

    private static Task<HttpResponseMessage> Verify(AccountsApp app, TokenResponse account, string oid, string code) =>
        app.Post(Link + "/link/verify", new { accessToken = TestAuth.Token(oid: oid), code }, account.AccessToken);

    private static async Task<string> StartAsync(AccountsApp app, TokenResponse account, string email, string language = "en")
    {
        var response = await app.Post(Link + "/link/start", new { language }, account.AccessToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((HttpStatusCode.Accepted, Emails.Mask(email), 600), (response.StatusCode, body.GetProperty("emailHint").GetString(), body.GetProperty("expiresInSeconds").GetInt32()));
        return app.Email.CodeFor(email);
    }

    private async Task<bool> IsLinked(TokenResponse account, string oid)
    {
        await using var db = factory.CreateDbContext();
        return await db.UserIdentities.AnyAsync(i => i.UserId == account.User.Id && i.Subject == oid);
    }

    [PostgresFact]
    public async Task An_account_with_its_own_email_links_with_a_code_sent_there_and_hears_of_it()
    {
        using var app = new AccountsApp(factory);
        var ((account, email), oid) = (await SignedInEarlier(app), NewOid());

        var refused = await LinkTo(app, account, oid);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((HttpStatusCode.Conflict, "link-code-required", Emails.Mask(email)),
            (refused.StatusCode, body.GetProperty("type").GetString(), body.GetProperty("emailHint").GetString()));

        var code = await StartAsync(app, account, email);
        Assert.Contains("asked to add a sign-in method", app.Email.Sent[^1].Text, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(await Verify(app, account, oid, Wrong(code))));
        Assert.False(await IsLinked(account, oid));

        var before = app.Email.Sent.Count;
        var linked = await Verify(app, account, oid, code);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.True((await linked.Content.ReadFromJsonAsync<MeResponse>(AccountsApp.Json))!.UptLinked);
        var notice = Assert.Single(app.Email.Sent.Skip(before));
        Assert.Equal((email, "A new way to sign in to your CampusPulse account"), (notice.To, notice.Subject));
        Assert.Contains(Emails.Mask($"{oid}@student.upt.ro"), notice.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(oid, notice.Text, StringComparison.Ordinal);
        Assert.DoesNotMatch("[0-9]{6}", notice.Text);

        // Again after a lost reply, with and without the code: linked, and nothing more is sent.
        Assert.Equal(HttpStatusCode.OK, (await Verify(app, account, oid, code)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LinkTo(app, account, oid)).StatusCode);
        Assert.Equal(before + 1, app.Email.Sent.Count);
    }

    /// <summary>Right after a sign-in with an email code, that code counts; a refreshed session keeps the time of its sign-in.</summary>
    [PostgresFact]
    public async Task Right_after_an_email_sign_in_no_code_is_needed()
    {
        using var app = new AccountsApp(factory, clockStart: DateTimeOffset.UtcNow.AddMinutes(-20)); // so that the tokens of the end aren't of later
        var (email, oid) = (AccountsApp.NewEmail(), NewOid());
        var account = await app.SignInByEmail(email);
        app.Clock.Advance(UptLinkEndpoints.CodeCounts - TimeSpan.FromMinutes(1));
        account = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = account.RefreshToken }));
        Assert.Equal((HttpStatusCode.Conflict, "link-code-not-needed"),
            await AccountsApp.Problem(await app.Post(Link + "/link/start", new { }, account.AccessToken)));

        app.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((HttpStatusCode.Conflict, "link-code-required"), await AccountsApp.Problem(await LinkTo(app, account, oid)));

        var fresh = await app.SignInByEmail(email);
        Assert.Equal(HttpStatusCode.OK, (await LinkTo(app, fresh, oid)).StatusCode);
        Assert.Equal((email, "A new way to sign in to your CampusPulse account"), (app.Email.Sent[^1].To, app.Email.Sent[^1].Subject));
        Assert.Equal((HttpStatusCode.Conflict, "link-code-not-needed"),
            await AccountsApp.Problem(await app.Post(Link + "/link/start", new { }, account.AccessToken))); // linked
    }

    /// <summary>The UPT account of the account's own address says no more than that address did.</summary>
    [PostgresFact]
    public async Task The_UPT_account_of_the_accounts_own_address_needs_no_code()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var (account, _) = await SignedInEarlier(app, $"{oid}@student.upt.ro");
        Assert.Equal((HttpStatusCode.Conflict, "link-code-required"), await AccountsApp.Problem(await LinkTo(app, account, NewOid())));
        Assert.Equal(HttpStatusCode.OK, (await LinkTo(app, account, oid)).StatusCode);
    }

    /// <summary>A link that is refused with the right code leaves the code usable; two requests at once are one link and one notice.</summary>
    [PostgresFact]
    public async Task The_code_is_used_with_the_link_only()
    {
        using var app = new AccountsApp(factory);
        var (taken, oid) = (NewOid(), NewOid());
        await app.SignInWithUpt(taken);
        var (account, email) = await SignedInEarlier(app);
        var code = await StartAsync(app, account, email, "ro");
        Assert.Contains("a cerut să adauge o metodă de conectare", app.Email.Sent[^1].Text, StringComparison.Ordinal);

        Assert.Equal((HttpStatusCode.Conflict, "identity-in-use"), await AccountsApp.Problem(await Verify(app, account, taken, code)));
        var before = app.Email.Sent.Count;
        var both = await Task.WhenAll(Verify(app, account, oid, code), Verify(app, account, oid, code));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.True(await IsLinked(account, oid));
        Assert.Equal(before + 1, app.Email.Sent.Count);
    }
}
