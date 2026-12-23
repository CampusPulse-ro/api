using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CampusPulse.Api.Accounts;
using CampusPulse.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Tests;

/// <summary>
/// Changing an account's email (<c>/me/email/change/*</c>, #75): codes to UPT's Outlook land in Junk, so a student
/// replaces their UPT address with a personal one, and every code goes there from then on.
/// </summary>
public sealed class ChangeEmailTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static string NewOid() => "oid-" + Guid.NewGuid().ToString("N");

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    /// <summary>Starts a change to <paramref name="email"/> and confirms it with the code sent there, and the one sent to
    /// the current address when the start asks for it.</summary>
    private static async Task<HttpResponseMessage> Change(AccountsApp app, string bearer, string email, string language = "en")
    {
        var current = (await Body(await app.Send(HttpMethod.Get, "/me", bearer: bearer))).GetProperty("email").GetString()!;
        var start = await app.Post("/me/email/change/start", new { email, language }, bearer);
        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        var currentCode = (await Body(start)).GetProperty("currentCodeRequired").GetBoolean() ? app.Email.CodeFor(current) : null;
        return await app.Post("/me/email/change/verify", new { email, code = app.Email.CodeFor(email), currentCode, language }, bearer);
    }

    /// <summary>Unlinks UPT with the code from the address the account had before (its email changed recently).</summary>
    private static async Task<HttpResponseMessage> UnlinkWithCode(AccountsApp app, string bearer, string earlier)
    {
        Assert.Equal(Emails.Mask(earlier),
            (await Body(await app.Post("/me/identities/upt-microsoft/unlink/start", new { language = "en" }, bearer))).GetProperty("emailHint").GetString());
        return await app.Post("/me/identities/upt-microsoft/unlink/verify", new { code = app.Email.CodeFor(earlier) }, bearer);
    }

    /// <summary>An account made by email (no UPT linked), with a change to a fresh address started: its two codes.</summary>
    private static async Task<(TokenResponse Account, string Current, string New, string Code, string CurrentCode)> StartedWithoutUpt(AccountsApp app)
    {
        var (current, next) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());
        var account = await app.SignInByEmail(current);
        var start = await Body(await app.Post("/me/email/change/start", new { email = next }, account.AccessToken));
        Assert.True(start.GetProperty("currentCodeRequired").GetBoolean());
        return (account, current, next, app.Email.CodeFor(next), app.Email.CodeFor(current));
    }

    /// <summary>A changed email signs the account's other devices out; the one that changed it stays.</summary>
    [PostgresFact]
    public async Task Changing_the_email_signs_the_other_devices_out()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var (here, other) = (await app.SignInWithUpt(oid), await app.SignInWithUpt(oid));

        await Body(await Change(app, here.AccessToken, AccountsApp.NewEmail()));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized),
            ((await app.Send(HttpMethod.Get, "/me", bearer: here.AccessToken)).StatusCode, (await app.Send(HttpMethod.Get, "/me", bearer: other.AccessToken)).StatusCode));
        await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = here.RefreshToken }));
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = other.RefreshToken })));
    }

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    /// <summary>The status, type and <c>wrongCodes</c> of a refused verify, the latter as <c>field</c>,
    /// <c>field(burned)</c> or <c>field(expired)</c>, comma-joined.</summary>
    private static async Task<(HttpStatusCode Status, string? Type, string WrongCodes)> Refusal(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.GetProperty("type").GetString(),
            body.TryGetProperty("wrongCodes", out var wrong)
                ? string.Join(",", wrong.EnumerateArray().Select(w =>
                    w.GetProperty("field").GetString()
                    + (w.GetProperty("burned").GetBoolean() ? "(burned)" : "") + (w.GetProperty("expired").GetBoolean() ? "(expired)" : "")))
                : "");
    }

    /// <summary>The status, type, <c>emailHint</c> and <c>uptLinked</c> of an email sign-in's 409.</summary>
    private static async Task<(HttpStatusCode Status, string? Type, string? EmailHint, bool UptLinked)> UsesAnother(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.GetProperty("type").GetString(), body.GetProperty("emailHint").GetString(),
            body.GetProperty("uptLinked").GetBoolean());
    }

    /// <summary>Without UPT linked, a session someone took could move the account for good, so the current address must
    /// confirm too: start sends it a code (naming the new address, masked) and says so; verify needs it.</summary>
    [PostgresFact]
    public async Task An_account_without_UPT_needs_a_code_from_its_current_address_too()
    {
        using var app = new AccountsApp(factory);
        var (account, current, next, code, currentCode) = await StartedWithoutUpt(app);
        var confirm = app.Email.Sent.Last(m => m.To == current);

        var without = await app.Post("/me/email/change/verify", new { email = next, code }, account.AccessToken);
        var unchanged = await Body(await app.Send(HttpMethod.Get, "/me", bearer: account.AccessToken));
        var with = await Body(await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken));

        Assert.Equal("Confirm the new email of your CampusPulse account", confirm.Subject);
        Assert.Contains(Emails.Mask(next), confirm.Text);
        Assert.Equal((HttpStatusCode.BadRequest, "current-code-required"), await AccountsApp.Problem(without));
        Assert.Equal(current, unchanged.GetProperty("email").GetString());
        Assert.Equal(next, with.GetProperty("email").GetString());
    }

    /// <summary>With UPT linked, the owner can get back in through UPT: the new address's code is enough, and nothing goes
    /// to the current (UPT) address but the notice.</summary>
    [PostgresFact]
    public async Task A_UPT_linked_account_needs_only_the_new_address_code()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        var email = AccountsApp.NewEmail();

        var start = await Body(await app.Post("/me/email/change/start", new { email }, account.AccessToken));
        var sentToCurrent = app.Email.Sent.Count(m => m.To == upt);
        var verified = await Body(await app.Post("/me/email/change/verify", new { email, code = app.Email.CodeFor(email) }, account.AccessToken));

        Assert.False(start.GetProperty("currentCodeRequired").GetBoolean());
        Assert.Equal(0, sentToCurrent);
        Assert.Equal(email, verified.GetProperty("email").GetString());
    }

    /// <summary>A wrong code from the current address is refused, and costs only itself: the right code from the new
    /// address isn't used up, so the retry with both works.</summary>
    [PostgresFact]
    public async Task A_wrong_current_code_leaves_the_right_new_code_usable()
    {
        using var app = new AccountsApp(factory);
        var (account, _, next, code, currentCode) = await StartedWithoutUpt(app);

        var wrong = await app.Post("/me/email/change/verify", new { email = next, code, currentCode = Wrong(currentCode) }, account.AccessToken);
        var retried = await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-current-code", "currentCode"), await Refusal(wrong));
        Assert.Equal(next, (await Body(retried)).GetProperty("email").GetString());
    }

    [PostgresFact]
    public async Task A_wrong_new_code_leaves_the_right_current_code_usable()
    {
        using var app = new AccountsApp(factory);
        var (account, _, next, code, currentCode) = await StartedWithoutUpt(app);

        var wrong = await app.Post("/me/email/change/verify", new { email = next, code = Wrong(code), currentCode }, account.AccessToken);
        var retried = await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code", "code"), await Refusal(wrong));
        Assert.Equal(next, (await Body(retried)).GetProperty("email").GetString());
    }

    [PostgresFact]
    public async Task Both_codes_wrong_names_both()
    {
        using var app = new AccountsApp(factory);
        var (account, current, next, code, currentCode) = await StartedWithoutUpt(app);

        var wrong = await app.Post("/me/email/change/verify", new { email = next, code = Wrong(code), currentCode = Wrong(currentCode) },
            account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code", "code,currentCode"), await Refusal(wrong));
        Assert.Equal(current, (await Body(await app.Send(HttpMethod.Get, "/me", bearer: account.AccessToken))).GetProperty("email").GetString());
    }

    /// <summary>A burned code from the new address is named as such, next to a right or a mistyped current code.</summary>
    [PostgresFact]
    public async Task Five_wrong_new_codes_burn_it()
    {
        using var app = new AccountsApp(factory);
        var (account, _, next, code, currentCode) = await StartedWithoutUpt(app);
        for (var i = 0; i < EmailSignInCode.MaxAttempts; i++)
        {
            await app.Post("/me/email/change/verify", new { email = next, code = Wrong(code), currentCode }, account.AccessToken);
        }

        var withTheRightCurrentCode = await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken);
        var withAWrongCurrentCode = await app.Post("/me/email/change/verify", new { email = next, code, currentCode = Wrong(currentCode) },
            account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "code-burned", "code(burned)"), await Refusal(withTheRightCurrentCode));
        Assert.Equal((HttpStatusCode.BadRequest, "code-burned", "code(burned),currentCode"), await Refusal(withAWrongCurrentCode));
    }

    /// <summary>Codes typed right after they expired: neither can work any more, so <c>wrongCodes</c> says expired (send
    /// new codes), not just wrong (#77).</summary>
    [PostgresFact]
    public async Task Expired_codes_say_so()
    {
        using var app = new AccountsApp(factory);
        var (account, _, next, code, currentCode) = await StartedWithoutUpt(app);
        app.Clock.Advance(EmailSignInCode.Lifetime + TimeSpan.FromSeconds(1)); // the access token lives 15 minutes, the codes 10

        var late = await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code", "code(expired),currentCode(expired)"), await Refusal(late));
    }

    /// <summary>The current address's code burns like any code: the 5th wrong try says so, and only new codes help.
    /// <c>wrongCodes</c> says which code is burned, whatever the type names.</summary>
    [PostgresFact]
    public async Task Five_wrong_current_codes_burn_it()
    {
        using var app = new AccountsApp(factory);
        var (account, _, next, code, currentCode) = await StartedWithoutUpt(app);
        var answers = new List<string?>();

        for (var i = 0; i < EmailSignInCode.MaxAttempts; i++)
        {
            answers.Add((await Refusal(await app.Post("/me/email/change/verify", new { email = next, code, currentCode = Wrong(currentCode) },
                account.AccessToken))).Type);
        }

        var afterwards = await app.Post("/me/email/change/verify", new { email = next, code, currentCode }, account.AccessToken);
        var withAWrongNewCode = await app.Post("/me/email/change/verify", new { email = next, code = Wrong(code), currentCode },
            account.AccessToken);

        string?[] expected = [.. Enumerable.Repeat("invalid-current-code", EmailSignInCode.MaxAttempts - 1), "current-code-burned"];
        Assert.Equal(expected, answers);
        Assert.Equal((HttpStatusCode.BadRequest, "current-code-burned", "currentCode(burned)"), await Refusal(afterwards));
        // The type names the first wrong code (the new one, mistyped); wrongCodes says the other is burned (#77).
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code", "code,currentCode(burned)"), await Refusal(withAWrongNewCode));
    }

    /// <summary>A UPT account linked to an email account a moment ago doesn't replace the current address's code; two weeks
    /// later, or when it is the account's own address, it does (api#151).</summary>
    [PostgresFact]
    public async Task A_recent_UPT_link_doesnt_replace_the_code_from_the_current_address()
    {
        using var app = new AccountsApp(factory, clockStart: DateTimeOffset.UtcNow.AddDays(-14).AddMinutes(-5)); // access tokens are checked on the real clock
        var current = AccountsApp.NewEmail();
        await app.SignInByEmail(current);
        var next = AccountsApp.NewEmail();
        async Task<bool> CurrentCodeRequired(TokenResponse account, string email) =>
            (await Body(await app.Post("/me/email/change/start", new { email }, account.AccessToken))).GetProperty("currentCodeRequired").GetBoolean();
        async Task Link(string bearer, string upt) =>
            await Body(await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: NewOid(), email: upt) }, bearer));

        await using (var db = factory.CreateDbContext())
        {
            var id = await db.Users.Where(u => u.Email == current).Select(u => u.Id).SingleAsync();
            db.UserIdentities.Add(new UserIdentity(id, UserIdentity.UptMicrosoft, NewOid(), AccountsApp.NewUptEmail(), app.Clock.GetUtcNow().AddMinutes(1)));
            await db.SaveChangesAsync();
        }

        app.Clock.Advance(TimeSpan.FromDays(14) + TimeSpan.FromMinutes(1)); // now: the link is two weeks old
        var twoWeeksLater = await app.SignInByEmail(current);
        Assert.False(await CurrentCodeRequired(twoWeeksLater, next));

        var fresh = await app.SignInByEmail(AccountsApp.NewEmail());
        app.Clock.Advance(TimeSpan.FromMinutes(1)); // linked after the account was made, not with it
        await Link(fresh.AccessToken, AccountsApp.NewUptEmail());
        Assert.True(await CurrentCodeRequired(fresh, AccountsApp.NewEmail()));
        var without = await app.Post("/me/email/change/verify", new { email = next, code = app.Email.CodeFor(next) }, fresh.AccessToken);
        Assert.Equal((HttpStatusCode.BadRequest, "current-code-required"), await AccountsApp.Problem(without));

        var upt = AccountsApp.NewUptEmail();
        var own = await app.SignInByEmail(upt);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        await Link(own.AccessToken, upt);
        Assert.False(await CurrentCodeRequired(own, AccountsApp.NewEmail()));
    }

    /// <summary>After a change, unlinking UPT needs a code from the address before it, whichever changes followed; the wrong
    /// code or none leaves UPT linked.</summary>
    [PostgresFact]
    public async Task Unlinking_UPT_after_a_change_needs_a_code_from_the_earlier_address()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        await Body(await Change(app, account.AccessToken, AccountsApp.NewEmail()));
        await Body(await Change(app, account.AccessToken, AccountsApp.NewEmail()));

        var plain = await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);
        var body = await plain.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((HttpStatusCode.Conflict, "unlink-code-required", Emails.Mask(upt)),
            (plain.StatusCode, body.GetProperty("type").GetString(), body.GetProperty("emailHint").GetString()));

        await Body(await app.Post("/me/identities/upt-microsoft/unlink/start", new { language = "en" }, account.AccessToken));
        var sent = app.Email.Sent.Last();
        Assert.Equal((upt, "Confirm a change to your CampusPulse account"), (sent.To, sent.Subject));
        var code = app.Email.CodeFor(upt);
        var wrong = await app.Post("/me/identities/upt-microsoft/unlink/verify", new { code = Wrong(code) }, account.AccessToken);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(wrong));
        Assert.True((await Body(await app.Send(HttpMethod.Get, "/me", bearer: account.AccessToken))).GetProperty("uptLinked").GetBoolean());

        // A double tap: both are answered as done.
        var taps = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            app.Post("/me/identities/upt-microsoft/unlink/verify", new { code }, account.AccessToken)));
        Assert.All(taps, tap => Assert.Equal(HttpStatusCode.NoContent, tap.StatusCode));
        Assert.False((await Body(await app.Send(HttpMethod.Get, "/me", bearer: account.AccessToken))).GetProperty("uptLinked").GetBoolean());
        Assert.Equal((HttpStatusCode.Conflict, "unlink-code-not-needed"),
            await AccountsApp.Problem(await app.Post("/me/identities/upt-microsoft/unlink/start", new { language = "en" }, account.AccessToken)));
    }

    /// <summary>Without a recent change nothing is asked, as before; a change that was undone isn't one.</summary>
    [PostgresFact]
    public async Task Unlinking_UPT_needs_no_code_without_a_recent_change()
    {
        using var app = new AccountsApp(factory);
        var (first, second) = (AccountsApp.NewUptEmail(), AccountsApp.NewEmail());
        var account = await app.SignInWithUpt(NewOid(), first);
        Assert.Equal((HttpStatusCode.Conflict, "unlink-code-not-needed"),
            await AccountsApp.Problem(await app.Post("/me/identities/upt-microsoft/unlink/start", new { language = "ro" }, account.AccessToken)));
        await Body(await Change(app, account.AccessToken, second));
        await Body(await Change(app, account.AccessToken, first));

        Assert.Equal(HttpStatusCode.NoContent, (await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken)).StatusCode);
    }

    /// <summary>An email added to a UPT-only account: the code goes to the UPT address.</summary>
    [PostgresFact]
    public async Task Unlinking_UPT_after_adding_an_email_needs_a_code_from_the_UPT_address()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        await app.SignInWithUpt(NewOid(), upt); // another account has the address, so the next is made without an email
        var account = await app.SignInWithUpt(NewOid(), upt);
        Assert.Null(account.User.Email);
        var added = AccountsApp.NewEmail();
        await app.Post("/me/email/start", new { email = added }, account.AccessToken);
        await Body(await app.Post("/me/email/verify", new { email = added, code = app.Email.CodeFor(added) }, account.AccessToken));

        Assert.Equal((HttpStatusCode.Conflict, "unlink-code-required"),
            await AccountsApp.Problem(await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken)));
        Assert.Equal(HttpStatusCode.NoContent, (await UnlinkWithCode(app, account.AccessToken, upt)).StatusCode);
    }

    /// <summary>A change and an unlink at the same moment run one after the other: never both without a code.</summary>
    [PostgresFact]
    public async Task A_change_and_an_unlink_at_once_cant_both_go_through()
    {
        using var app = new AccountsApp(factory);
        for (var round = 0; round < 8; round++)
        {
            var upt = AccountsApp.NewUptEmail();
            var account = await app.SignInWithUpt(NewOid(), upt);
            var email = AccountsApp.NewEmail();
            await app.Post("/me/email/change/start", new { email }, account.AccessToken);
            var change = app.Post("/me/email/change/verify", new { email, code = app.Email.CodeFor(email) }, account.AccessToken);
            var unlink = app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);

            var statuses = ((await change).StatusCode, (await unlink).StatusCode);

            Assert.NotEqual((HttpStatusCode.OK, HttpStatusCode.NoContent), statuses);
        }
    }

    [PostgresFact]
    public async Task A_UPT_account_moves_to_a_personal_email_and_every_code_goes_there()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var upt = AccountsApp.NewUptEmail();
        var personal = AccountsApp.NewEmail();
        var account = await app.SignInWithUpt(oid, upt);
        Assert.Equal((upt, true), (account.User.Email, account.User.EmailIsUpt));

        var changed = await Body(await Change(app, account.AccessToken, personal.ToUpperInvariant()));

        Assert.Equal(personal, changed.GetProperty("email").GetString());
        Assert.False(changed.GetProperty("emailIsUpt").GetBoolean());
        Assert.Equal("Confirm your new email for CampusPulse", app.Email.Sent.Single(m => m.To == personal).Subject);
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Users.AsNoTracking().SingleAsync(u => u.Id == account.User.Id);
            Assert.Equal((personal, personal), (row.Email, row.LegacyEmail)); // the previous release's column follows
        }

        // Email sign-in uses the new address; UPT still signs in, and doesn't bring the UPT address back.
        Assert.Equal(account.User.Id, (await app.SignInByEmail(personal)).User.Id);
        var byUpt = await app.SignInWithUpt(oid, upt);
        Assert.Equal((account.User.Id, personal, false), (byUpt.User.Id, byUpt.User.Email, byUpt.User.EmailIsUpt));
        var me = await Body(await app.Send(HttpMethod.Get, "/me", bearer: byUpt.AccessToken));
        Assert.Equal(personal, me.GetProperty("email").GetString());
    }

    /// <summary>The old address hears about it: a change needs only a session and the new address, so this is how the owner
    /// learns of one they didn't make. It carries the new address masked, and no code.</summary>
    [PostgresTheory]
    [InlineData("en", "Your CampusPulse email was changed")]
    [InlineData("ro", "Adresa de email a contului tău CampusPulse a fost schimbată")]
    public async Task The_old_address_gets_a_notice_in_the_language_asked(string language, string subject)
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var personal = AccountsApp.NewEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        var before = app.Email.Sent.Count(m => m.To == upt);

        await Body(await Change(app, account.AccessToken, personal, language));

        var notice = app.Email.Sent.Where(m => m.To == upt).Skip(before).Single();
        Assert.Equal(subject, notice.Subject);
        Assert.Contains(Emails.Mask(personal), notice.Text);
        Assert.DoesNotContain(personal, notice.Text + notice.Html);
        Assert.Equal("", CapturingEmailSender.Code(notice));
    }

    /// <summary>Codes after the change: reconnecting UPT (after an unlink) sends its code to the new address.</summary>
    [PostgresFact]
    public async Task Reconnecting_UPT_sends_the_code_to_the_new_address()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var personal = AccountsApp.NewEmail();
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt(oid, upt);
        await Body(await Change(app, account.AccessToken, personal));
        Assert.Equal(HttpStatusCode.NoContent, (await UnlinkWithCode(app, account.AccessToken, upt)).StatusCode);

        var signIn = await app.Post("/auth/microsoft", new { accessToken = TestAuth.Token(oid: oid) });
        var started = await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: oid) });
        var reconnected = await AccountsApp.Tokens(await app.Post("/auth/microsoft/reconnect/verify",
            new { accessToken = TestAuth.Token(oid: oid), code = app.Email.CodeFor(personal) }));

        Assert.Equal((HttpStatusCode.Conflict, "upt-previously-linked"), await AccountsApp.Problem(signIn));
        Assert.Equal(Emails.Mask(personal), (await Body(started)).GetProperty("emailHint").GetString());
        Assert.Equal(account.User.Id, reconnected.User.Id);
    }

    /// <summary>With UPT unlinked after the change, the UPT address still makes no second account by an email code.</summary>
    [PostgresFact]
    public async Task After_unlinking_UPT_the_old_UPT_address_still_makes_no_second_account()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var personal = AccountsApp.NewEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        await Body(await Change(app, account.AccessToken, personal));
        Assert.Equal(HttpStatusCode.NoContent, (await UnlinkWithCode(app, account.AccessToken, upt)).StatusCode);

        await app.StartEmail(upt);
        var byCode = await app.VerifyEmail(upt, app.Email.CodeFor(upt));

        // UPT is unlinked, so the app offers only the email (#77).
        Assert.Equal((HttpStatusCode.Conflict, "account-uses-another-email", Emails.Mask(personal), false), await UsesAnother(byCode));
    }

    /// <summary>The old UPT address opens the account only through UPT: an email code to it gets the account's (masked)
    /// email back, not a session and not a second account. The account remembers it.</summary>
    [PostgresFact]
    public async Task An_email_code_to_the_old_UPT_address_answers_where_the_account_signs_in_now()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var personal = AccountsApp.NewEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        await Body(await Change(app, account.AccessToken, personal));

        Assert.Equal(HttpStatusCode.Accepted, (await app.StartEmail(upt)).StatusCode);
        var response = await app.VerifyEmail(upt, app.Email.CodeFor(upt));

        // UPT is linked: the app offers "or Continue with UPT" too (#77).
        Assert.Equal((HttpStatusCode.Conflict, "account-uses-another-email", Emails.Mask(personal), true), await UsesAnother(response));
        await using var db = factory.CreateDbContext();
        Assert.False(await db.Users.AnyAsync(u => u.Email == upt));
        Assert.True(await db.PreviousEmails.AnyAsync(p => p.UserId == account.User.Id && p.Email == upt));
    }

    /// <summary>Only a change makes an address "the account's old one": an account made with a personal email that linked
    /// UPT later still signs in by an email code to its UPT address, as before #75.</summary>
    [PostgresFact]
    public async Task An_email_account_that_linked_UPT_still_signs_in_by_its_UPT_address()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInByEmail(AccountsApp.NewEmail());
        Assert.False(account.User.EmailIsUpt);
        await Body(await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: NewOid(), email: upt) }, account.AccessToken));

        var byUptAddress = await app.SignInByEmail(upt);

        Assert.Equal((account.User.Id, false), (byUptAddress.User.Id, byUptAddress.IsNew));
    }

    /// <summary>An account made by an email code to a UPT address, UPT never linked: after a change its old address still
    /// leads to it, never to a second account. An email code answers where it signs in now; "Continue with UPT" with that
    /// address links to it, as it would have before the change.</summary>
    [PostgresFact]
    public async Task An_email_made_account_keeps_its_old_UPT_address_through_UPT()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();
        var upt = AccountsApp.NewUptEmail();
        var personal = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(upt);
        Assert.Equal((false, true), (account.User.UptLinked, account.User.EmailIsUpt));
        await Body(await Change(app, account.AccessToken, personal));

        await app.StartEmail(upt);
        var byCode = await app.VerifyEmail(upt, app.Email.CodeFor(upt));
        var byUpt = await app.SignInWithUpt(oid, upt);

        Assert.Equal((HttpStatusCode.Conflict, "account-uses-another-email", Emails.Mask(personal), false), await UsesAnother(byCode));
        Assert.Equal((account.User.Id, false, personal, true), (byUpt.User.Id, byUpt.IsNew, byUpt.User.Email, byUpt.User.UptLinked));
    }

    /// <summary>From a personal address to another: a code to the old one makes no second, empty account either.</summary>
    [PostgresFact]
    public async Task A_code_to_an_old_personal_address_makes_no_second_account()
    {
        using var app = new AccountsApp(factory);
        var (first, second) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());
        var account = await app.SignInByEmail(first);
        await Body(await Change(app, account.AccessToken, second));

        await app.StartEmail(first);
        var byOld = await app.VerifyEmail(first, app.Email.CodeFor(first));

        Assert.Equal((HttpStatusCode.Conflict, "account-uses-another-email", Emails.Mask(second), false), await UsesAnother(byOld));
        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.Users.CountAsync(u => u.Email == first || u.Email == second));
    }

    /// <summary>Changing back to an old address makes it the account's again, and the one it left becomes the old
    /// one.</summary>
    [PostgresFact]
    public async Task Changing_back_makes_the_old_address_current_again()
    {
        using var app = new AccountsApp(factory);
        var (first, second) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());
        var account = await app.SignInByEmail(first);
        await Body(await Change(app, account.AccessToken, second));

        // first has had 3 codes now (sign-in, confirming the change, the change back): its 15-minute limit.
        var back = await Body(await Change(app, account.AccessToken, first));
        await app.StartEmail(second);
        var bySecond = await app.VerifyEmail(second, app.Email.CodeFor(second));

        Assert.Equal(first, back.GetProperty("email").GetString());
        Assert.Equal((HttpStatusCode.Conflict, "account-uses-another-email"), await AccountsApp.Problem(bySecond));
        await using var db = factory.CreateDbContext();
        Assert.Equal([second], await db.PreviousEmails.Where(p => p.UserId == account.User.Id).Select(p => p.Email).ToListAsync());
    }

    /// <summary>Deleting the account deletes the addresses it moved away from, and their code rows.</summary>
    [PostgresFact]
    public async Task Deleting_the_account_deletes_its_old_addresses()
    {
        using var app = new AccountsApp(factory);
        var (first, second) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());
        var account = await app.SignInByEmail(first);
        await Body(await Change(app, account.AccessToken, second));

        Assert.Equal(HttpStatusCode.NoContent, (await app.Send(HttpMethod.Delete, "/me", bearer: account.AccessToken)).StatusCode);

        await using var db = factory.CreateDbContext();
        Assert.False(await db.PreviousEmails.AnyAsync(p => p.UserId == account.User.Id));
        Assert.False(await db.EmailSignInCodes.AnyAsync(c => c.Email == first || c.Email == second));
    }

    /// <summary>A UPT account without an email (its address was another account's) still gets that address by an email
    /// code once the other account has moved off it.</summary>
    [PostgresFact]
    public async Task A_UPT_address_freed_by_a_change_goes_to_the_UPT_account_that_has_it()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var owner = await app.SignInByEmail(upt);
        await Body(await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: NewOid(), email: upt) }, owner.AccessToken));
        var uptAccount = await app.SignInWithUpt(NewOid(), upt);
        Assert.Null(uptAccount.User.Email);
        await Body(await Change(app, owner.AccessToken, AccountsApp.NewEmail()));

        var byCode = await app.SignInByEmail(upt);

        Assert.Equal((uptAccount.User.Id, upt, true), (byCode.User.Id, byCode.User.Email, byCode.User.EmailIsUpt));
    }

    /// <summary>An email account's name is its address's local part: after a change it is the new one's. A UPT account's
    /// (Microsoft) name stays (#81).</summary>
    [PostgresFact]
    public async Task A_name_made_from_the_address_follows_it_and_a_real_one_stays()
    {
        using var app = new AccountsApp(factory);
        var byEmail = await app.SignInByEmail(AccountsApp.NewEmail());
        var byUpt = await app.SignInWithUpt(NewOid(), AccountsApp.NewUptEmail());
        var (next, other) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());

        var renamed = await Body(await Change(app, byEmail.AccessToken, next));
        var kept = await Body(await Change(app, byUpt.AccessToken, other));

        Assert.Equal(next[..next.IndexOf('@', StringComparison.Ordinal)], renamed.GetProperty("displayName").GetString());
        Assert.Equal("Ana Pop", kept.GetProperty("displayName").GetString());
    }

    /// <summary>With two codes, both emails go out at once (#81): each send waits for the other to start, so sending one
    /// after the other would time out.</summary>
    [PostgresFact]
    public async Task The_two_codes_are_sent_at_once()
    {
        using var app = new AccountsApp(factory);
        var current = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(current);
        var next = AccountsApp.NewEmail();
        var started = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Email.Before = async _ =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                both.TrySetResult();
            }

            await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };

        var start = await app.Post("/me/email/change/start", new { email = next }, account.AccessToken);

        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        Assert.Contains(app.Email.Sent, m => m.To == current && m.Subject == "Confirm the new email of your CampusPulse account");
        Assert.Contains(app.Email.Sent, m => m.To == next);
    }

    /// <summary>All or nothing: when one of the two emails can't be sent, neither code is left (the delivered one is
    /// withdrawn too). The failed one doesn't count against its address's limit; the delivered one does, or a failing
    /// address could be paired with someone else's to mail them without end.</summary>
    [PostgresFact]
    public async Task A_failed_send_withdraws_both_codes()
    {
        using var app = new AccountsApp(factory);
        var current = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(current);
        var next = AccountsApp.NewEmail();
        app.Email.RefuseIf = m => m.To == next;
        app.Clock.Advance(TimeSpan.FromSeconds(1)); // sends are told apart by their instant: not the sign-in's

        var start = await app.Post("/me/email/change/start", new { email = next }, account.AccessToken);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "email-unavailable"), await AccountsApp.Problem(start));
        Assert.Contains(app.Email.Sent, m => m.To == current && m.Subject == "Confirm the new email of your CampusPulse account");
        await using var db = factory.CreateDbContext();
        var rows = await db.EmailSignInCodes.AsNoTracking().Where(c => c.Email == current || c.Email == next).ToListAsync();
        Assert.All(rows, r => Assert.Null(r.CodeHash));
        Assert.Equal(2, rows.Single(r => r.Email == current).Sends.Count); // the sign-in's and the delivered confirmation
        Assert.Empty(rows.Single(r => r.Email == next).Sends);
    }

    /// <summary>Both addresses past their limits: Retry-After is the longer wait, so a retry then works.</summary>
    [PostgresFact]
    public async Task A_429_at_both_addresses_says_the_longer_wait()
    {
        using var app = new AccountsApp(factory);
        var current = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(current); // the current address's 1st code, at T0
        var next = AccountsApp.NewEmail();
        await app.StartEmail(current);
        await app.StartEmail(current); // its 3rd at T0: free again at T0 + 15 min
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        for (var i = 0; i < EmailSignInCode.ShortLimit; i++)
        {
            await app.StartEmail(next); // the new address's 3 at T0 + 5: free again at T0 + 20 min
        }

        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var start = await app.Post("/me/email/change/start", new { email = next }, account.AccessToken);

        Assert.Equal((HttpStatusCode.TooManyRequests, "too-many-codes"), await AccountsApp.Problem(start));
        Assert.Equal("840", start.Headers.RetryAfter?.ToString()); // 14 minutes, the new address's; not the current's 9
    }

    /// <summary>All or nothing: an address past its code limit gets a 429, and the other address gets no code either.</summary>
    [PostgresFact]
    public async Task A_429_at_either_address_sends_neither_code()
    {
        using var app = new AccountsApp(factory);
        var current = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(current);
        var next = AccountsApp.NewEmail();
        for (var i = 0; i < EmailSignInCode.ShortLimit; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await app.StartEmail(next)).StatusCode);
        }

        var sentToCurrent = app.Email.Sent.Count(m => m.To == current);
        var start = await app.Post("/me/email/change/start", new { email = next }, account.AccessToken);

        Assert.Equal((HttpStatusCode.TooManyRequests, "too-many-codes"), await AccountsApp.Problem(start));
        Assert.Equal(sentToCurrent, app.Email.Sent.Count(m => m.To == current));
        await using var db = factory.CreateDbContext();
        Assert.Null((await db.EmailSignInCodes.AsNoTracking().SingleAsync(c => c.Email == current)).CodeHash);
    }

    [PostgresFact]
    public async Task An_address_another_account_has_is_refused()
    {
        using var app = new AccountsApp(factory);
        var taken = AccountsApp.NewEmail();
        await app.SignInByEmail(taken);
        var account = await app.SignInWithUpt(NewOid(), AccountsApp.NewUptEmail());

        var start = await app.Post("/me/email/change/start", new { email = taken }, account.AccessToken);
        var verify = await app.Post("/me/email/change/verify", new { email = taken, code = "123456" }, account.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "email-in-use"), await AccountsApp.Problem(start));
        Assert.Equal((HttpStatusCode.Conflict, "email-in-use"), await AccountsApp.Problem(verify));
    }

    /// <summary>The account's own address: a clear 409 at start (no code sent), and a 200 at verify, so a retry after a
    /// lost answer is safe.</summary>
    [PostgresFact]
    public async Task The_accounts_own_address_is_a_409_to_start_and_a_200_to_verify()
    {
        using var app = new AccountsApp(factory);
        var email = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(email);
        var sent = app.Email.Sent.Count;

        var start = await app.Post("/me/email/change/start", new { email = email.ToUpperInvariant() }, account.AccessToken);
        var verify = await app.Post("/me/email/change/verify", new { email, code = "000000" }, account.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "email-unchanged"), await AccountsApp.Problem(start));
        Assert.Equal(email, (await Body(verify)).GetProperty("email").GetString());
        Assert.Equal(sent, app.Email.Sent.Count);
    }

    /// <summary>Changing needs an email to change (else it is adding one), and adding needs none (else it is
    /// changing).</summary>
    [PostgresFact]
    public async Task Changing_needs_an_email_and_adding_needs_none()
    {
        using var app = new AccountsApp(factory);
        var none = await app.SignInWithUpt(NewOid(), email: null);
        var some = await app.SignInByEmail(AccountsApp.NewEmail());

        var change = await app.Post("/me/email/change/start", new { email = AccountsApp.NewEmail() }, none.AccessToken);
        var add = await app.Post("/me/email/start", new { email = AccountsApp.NewEmail() }, some.AccessToken);

        Assert.Equal((HttpStatusCode.Conflict, "no-email"), await AccountsApp.Problem(change));
        Assert.Equal((HttpStatusCode.Conflict, "email-already-verified"), await AccountsApp.Problem(add));
        Assert.False(none.User.EmailIsUpt);
    }

    [PostgresFact]
    public async Task A_wrong_code_changes_nothing()
    {
        using var app = new AccountsApp(factory);
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt(NewOid(), upt);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/change/start", new { email }, account.AccessToken);
        var right = app.Email.CodeFor(email);
        var sent = app.Email.Sent.Count;

        var wrong = await app.Post("/me/email/change/verify", new { email, code = right == "000000" ? "111111" : "000000" }, account.AccessToken);
        var otherAddress = await app.Post("/me/email/change/verify", new { email = AccountsApp.NewEmail(), code = right }, account.AccessToken);
        var invalid = await app.Post("/me/email/change/start", new { email = "not an address" }, account.AccessToken);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(wrong));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-code"), await AccountsApp.Problem(otherAddress));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-email"), await AccountsApp.Problem(invalid));
        Assert.Equal(upt, (await Body(await app.Send(HttpMethod.Get, "/me", bearer: account.AccessToken))).GetProperty("email").GetString());
        Assert.Equal(sent, app.Email.Sent.Count); // no notice
    }

    /// <summary>The notice is best effort: when it can't be sent, the change stands.</summary>
    [PostgresTheory]
    [InlineData("refused")]
    [InlineData("thrown")]
    public async Task The_change_stands_when_the_notice_cant_be_sent(string failure)
    {
        using var app = new AccountsApp(factory);
        var account = await app.SignInWithUpt(NewOid(), AccountsApp.NewUptEmail());
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/change/start", new { email }, account.AccessToken);
        var code = app.Email.CodeFor(email);
        app.Email.Refuse = failure == "refused";
        app.Email.Throw = failure == "thrown";

        var verified = await app.Post("/me/email/change/verify", new { email, code }, account.AccessToken);

        Assert.Equal(email, (await Body(verified)).GetProperty("email").GetString());
    }

    [PostgresFact]
    public async Task Changing_an_email_needs_an_account()
    {
        using var app = new AccountsApp(factory);

        var response = await app.Post("/me/email/change/start", new { email = AccountsApp.NewEmail() }, TestAuth.OwnToken(Guid.NewGuid()));

        Assert.Equal((HttpStatusCode.NotFound, "account-gone"), await AccountsApp.Problem(response));
    }

    /// <summary>The app offers the change after any sign-in whose account has a UPT email: <c>user.emailIsUpt</c>.</summary>
    [PostgresFact]
    public async Task Every_sign_in_says_whether_the_email_is_a_UPT_address()
    {
        using var app = new AccountsApp(factory);
        var oid = NewOid();

        var first = await app.SignInWithUpt(oid, AccountsApp.NewUptEmail());
        var refreshed = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        var byEmail = await app.SignInByEmail(AccountsApp.NewEmail());

        Assert.Equal((true, true), (first.IsNew, first.User.EmailIsUpt));
        Assert.True(refreshed.User.EmailIsUpt);
        Assert.False(byEmail.User.EmailIsUpt);
    }
}
