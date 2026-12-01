using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CampusPulse.Api.Accounts;
using CampusPulse.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Tests;

/// <summary>
/// Sebastian's rule for a UPT account the student unlinked (#65): it is never linked to an account by itself again.
/// Signing in with it answers 409 <c>upt-previously-linked</c>; the student reconnects it to that account with a code
/// emailed there, or makes a new account. Deleting that account frees it.
/// </summary>
public sealed class UptRelinkTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static string NewOid() => "oid-" + Guid.NewGuid().ToString("N");

    /// <summary>An account whose email is the UPT address links UPT, then unlinks it: the UPT account is left
    /// unlinked.</summary>
    private static async Task<(TokenResponse Account, string Oid)> UnlinkedAsync(AccountsApp app, string? email = null)
    {
        var oid = NewOid();
        var account = await app.SignInByEmail(email ?? $"{oid}@student.upt.ro");
        Assert.Equal(HttpStatusCode.OK,
            (await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken)).StatusCode);
        return (account, oid);
    }

    private static async Task AssertPreviouslyLinked(HttpResponseMessage response, string email)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((HttpStatusCode.Conflict, "upt-previously-linked"), (response.StatusCode, body.GetProperty("type").GetString()));
        Assert.Equal(Emails.Mask(email), body.GetProperty("emailHint").GetString());
    }

    /// <summary>Before #65 this re-linked by the matching address; now it asks the student, in both sign-ins.</summary>
    [PostgresFact]
    public async Task A_UPT_account_the_student_unlinked_is_not_linked_again_by_itself()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app);

        var signIn = await app.Post("/auth/microsoft", new { accessToken = TestAuth.Token(oid: oid) });
        var legacy = await app.Send(HttpMethod.Post, "/me", bearer: TestAuth.Token(oid: oid));

        await AssertPreviouslyLinked(signIn, account.User.Email!);
        await AssertPreviouslyLinked(legacy, account.User.Email!);
        Assert.StartsWith("o***@", Emails.Mask(account.User.Email!));
        await using var db = factory.CreateDbContext();
        Assert.False(await db.UserIdentities.AnyAsync(i => i.Subject == oid));
        Assert.Equal(1, await db.Users.CountAsync(u => u.Email == account.User.Email));
    }

    [PostgresFact]
    public async Task Choosing_a_new_account_makes_one_with_UPT_and_the_address_only_if_free()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app);

        var fresh = await AccountsApp.Tokens(await app.Post("/auth/microsoft", new { accessToken = TestAuth.Token(oid: oid), createNew = true }));
        var again = await app.SignInWithUpt(oid);

        Assert.True(fresh.IsNew);
        Assert.NotEqual(account.User.Id, fresh.User.Id);
        Assert.Equal(((string?)null, true), (fresh.User.Email, fresh.User.UptLinked)); // the old account holds the address
        Assert.Equal((fresh.User.Id, false), (again.User.Id, again.IsNew));
    }

    [PostgresFact]
    public async Task Reconnecting_emails_a_code_to_the_old_account_and_signs_in_as_it()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app, AccountsApp.NewEmail());

        var started = await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: oid), language = "ro" });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var body = await started.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((600, Emails.Mask(account.User.Email!)), (body.GetProperty("expiresInSeconds").GetInt32(), body.GetProperty("emailHint").GetString()));
        Assert.StartsWith("Codul", app.Email.Sent[^1].Subject);
        Assert.Contains("reconectezi o metodă de conectare la contul pe care îl folosești în CampusPulse", app.Email.Sent[^1].Text);
        Assert.DoesNotContain("UPT", app.Email.Sent[^1].Text + app.Email.Sent[^1].Subject + app.Email.Sent[^1].Html);
        var code = app.Email.CodeFor(account.User.Email!);

        var reconnected = await AccountsApp.Tokens(await app.Post("/auth/microsoft/reconnect/verify",
            new { accessToken = TestAuth.Token(oid: oid), code = $"{code[..3]} {code[3..]}" }));
        var signIn = await app.SignInWithUpt(oid);

        Assert.Equal((account.User.Id, false, true), (reconnected.User.Id, reconnected.IsNew, reconnected.User.UptLinked));
        Assert.Equal(account.User.Id, signIn.User.Id);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.UnlinkedIdentities.AnyAsync(u => u.Subject == oid));
    }

    [PostgresFact]
    public async Task A_reconnect_code_follows_the_email_code_rules()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app, AccountsApp.NewEmail());
        var token = TestAuth.Token(oid: oid);
        await app.Post("/auth/microsoft/reconnect/start", new { accessToken = token });
        var right = app.Email.CodeFor(account.User.Email!);
        var wrong = right == "000000" ? "111111" : "000000";

        var answers = new List<(HttpStatusCode, string?)>();
        for (var i = 0; i < EmailSignInCode.MaxAttempts; i++)
        {
            answers.Add(await AccountsApp.Problem(await app.Post("/auth/microsoft/reconnect/verify", new { accessToken = token, code = wrong })));
        }

        var afterBurn = await app.Post("/auth/microsoft/reconnect/verify", new { accessToken = token, code = right });

        Assert.All(answers.Take(answers.Count - 1), a => Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), a));
        Assert.Equal((HttpStatusCode.BadRequest, "code-burned"), answers[^1]);
        Assert.Equal((HttpStatusCode.BadRequest, "code-burned"), await AccountsApp.Problem(afterBurn));
        await AssertPreviouslyLinked(await app.Post("/auth/microsoft", new { accessToken = token }), account.User.Email!);
    }

    [PostgresFact]
    public async Task There_is_nothing_to_reconnect_for_a_linked_or_never_linked_UPT_account()
    {
        using var app = new AccountsApp(factory);
        var linked = NewOid();
        await app.SignInWithUpt(linked);

        var never = await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: NewOid()) });
        var stillLinked = await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: linked) });
        var badToken = await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(expired: true) });

        Assert.Equal((HttpStatusCode.Conflict, "nothing-to-reconnect"), await AccountsApp.Problem(never));
        Assert.Equal((HttpStatusCode.Conflict, "nothing-to-reconnect"), await AccountsApp.Problem(stillLinked));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "microsoft-token-invalid"), await AccountsApp.Problem(badToken));
    }

    /// <summary>The old account linked another UPT account since: reconnecting can't give it a second one.</summary>
    [PostgresFact]
    public async Task Reconnecting_to_an_account_that_has_another_UPT_account_is_already_linked()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app, AccountsApp.NewEmail());
        await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: NewOid()) }, account.AccessToken);
        await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: oid) });

        var verify = await app.Post("/auth/microsoft/reconnect/verify",
            new { accessToken = TestAuth.Token(oid: oid), code = app.Email.CodeFor(account.User.Email!) });

        Assert.Equal((HttpStatusCode.Conflict, "already-linked"), await AccountsApp.Problem(verify));
    }

    /// <summary>The unlink goes with the account: once it is deleted, the UPT account is free and signs in as new.</summary>
    [PostgresFact]
    public async Task Deleting_the_old_account_frees_the_UPT_account()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Send(HttpMethod.Delete, "/me", bearer: account.AccessToken)).StatusCode);

        var signIn = await app.SignInWithUpt(oid);

        Assert.True(signIn.IsNew);
        Assert.Equal(account.User.Email, signIn.User.Email);
    }

    /// <summary>Linking it again from the account (signed in) forgets the unlink; unlinking again remembers it again.</summary>
    [PostgresFact]
    public async Task Linking_again_from_the_account_forgets_the_unlink()
    {
        using var app = new AccountsApp(factory);
        var (account, oid) = await UnlinkedAsync(app);

        var linked = await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);
        var signIn = await app.SignInWithUpt(oid);

        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal(account.User.Id, signIn.User.Id);
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.UnlinkedIdentities.AnyAsync(u => u.Subject == oid));
        }

        await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);
        await AssertPreviouslyLinked(await app.Post("/auth/microsoft", new { accessToken = TestAuth.Token(oid: oid) }), account.User.Email!);
    }

    /// <summary><c>createNew</c> means something only after a <c>409 upt-previously-linked</c>: sent otherwise, it doesn't
    /// split the student into a second account.</summary>
    [PostgresFact]
    public async Task CreateNew_without_a_previous_link_still_links_by_the_address()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var account = await app.SignInByEmail($"{oid}@student.upt.ro");

        var signIn = await AccountsApp.Tokens(await app.Post("/auth/microsoft", new { accessToken = TestAuth.Token(oid: oid), createNew = true }));

        Assert.Equal((account.User.Id, false), (signIn.User.Id, signIn.IsNew));
    }

    /// <summary>A UPT account never unlinked from anything still links by its verified address (unchanged, case b).</summary>
    [PostgresFact]
    public async Task A_UPT_account_never_linked_still_links_by_its_verified_address()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var account = await app.SignInByEmail($"{oid}@student.upt.ro");

        var signIn = await app.SignInWithUpt(oid);

        Assert.Equal((account.User.Id, false, true), (signIn.User.Id, signIn.IsNew, signIn.User.UptLinked));
    }
}
