using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CampusPulse.Api.Tests;

/// <summary>Adding a verified email to an account that has none (<c>/me/email/*</c>, #65), and spaces in codes.</summary>
public sealed class AccountEmailTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static string NewOid() => "oid-" + Guid.NewGuid().ToString("N");

    /// <summary>A UPT account that gives no address has none; it adds one, and can unlink UPT two weeks later: there is no earlier
    /// address to send a code to (api#151).</summary>
    [PostgresFact]
    public async Task An_account_without_an_email_adds_one_and_can_then_unlink_UPT()
    {
        using var app = new AccountsApp(factory);
        var account = await app.SignInWithUpt(NewOid(), email: null);
        var email = AccountsApp.NewEmail();
        Assert.Null(account.User.Email);

        var started = await app.Post("/me/email/start", new { email }, account.AccessToken);
        var verified = await app.Post("/me/email/verify", new { email = email.ToUpperInvariant(), code = app.Email.CodeFor(email) }, account.AccessToken);
        var again = await app.Post("/me/email/verify", new { email, code = "000000" }, account.AccessToken);
        var tooSoon = await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);
        var problem = await tooSoon.Content.ReadFromJsonAsync<JsonElement>();
        app.Clock.Advance(problem.GetProperty("availableAt").GetDateTimeOffset() - app.Clock.GetUtcNow());
        var unlinked = await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "unlink-too-soon"), (tooSoon.StatusCode, problem.GetProperty("type").GetString()));
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Contains("add this address", app.Email.Sent.Single(m => m.To == email).Text);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        Assert.Equal(email, (await verified.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString());
        Assert.Equal(HttpStatusCode.OK, again.StatusCode); // the same address again: a retry, not an error
        Assert.Equal(HttpStatusCode.NoContent, unlinked.StatusCode);
        Assert.Equal(account.User.Id, (await app.SignInByEmail(email)).User.Id);
    }

    [PostgresFact]
    public async Task An_address_another_account_has_is_refused()
    {
        using var app = new AccountsApp(factory);
        var taken = AccountsApp.NewEmail();
        await app.SignInByEmail(taken);
        var account = await app.SignInWithUpt(NewOid(), email: null);

        var start = await app.Post("/me/email/start", new { email = taken }, account.AccessToken);
        var verify = await app.Post("/me/email/verify", new { email = taken, code = "123456" }, account.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "email-in-use"), await AccountsApp.Problem(start));
        Assert.Equal((HttpStatusCode.Conflict, "email-in-use"), await AccountsApp.Problem(verify));
    }

    [PostgresFact]
    public async Task An_account_with_an_email_cant_add_another()
    {
        using var app = new AccountsApp(factory);
        var account = await app.SignInByEmail(AccountsApp.NewEmail());

        var start = await app.Post("/me/email/start", new { email = AccountsApp.NewEmail() }, account.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "email-already-verified"), await AccountsApp.Problem(start));
    }

    [PostgresFact]
    public async Task A_wrong_code_or_address_is_refused()
    {
        using var app = new AccountsApp(factory);
        var account = await app.SignInWithUpt(NewOid(), email: null);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/start", new { email }, account.AccessToken);
        var right = app.Email.CodeFor(email);

        var wrong = await app.Post("/me/email/verify", new { email, code = right == "000000" ? "111111" : "000000" }, account.AccessToken);
        var invalid = await app.Post("/me/email/start", new { email = "not an address" }, account.AccessToken);
        var other = await app.Post("/me/email/verify", new { email = AccountsApp.NewEmail(), code = right }, account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(wrong));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-email"), await AccountsApp.Problem(invalid));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(other));
    }

    [PostgresFact]
    public async Task Adding_an_email_needs_an_account()
    {
        using var app = new AccountsApp(factory);

        var response = await app.Post("/me/email/start", new { email = AccountsApp.NewEmail() }, TestAuth.OwnToken(Guid.NewGuid()));

        Assert.Equal((HttpStatusCode.NotFound, "account-gone"), await AccountsApp.Problem(response));
    }

    /// <summary>People type codes as they read them: "123 456" is the code 123456, at sign-in too.</summary>
    [PostgresFact]
    public async Task Spaces_inside_a_code_are_ignored()
    {
        using var app = new AccountsApp(factory);
        var email = AccountsApp.NewEmail();
        await app.StartEmail(email);
        var code = app.Email.CodeFor(email);

        var signedIn = await app.VerifyEmail(email, $" {code[..3]} {code[3..]} ");

        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }
}
