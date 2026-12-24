using System.Net;
using System.Net.Http.Json;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Users;
using CampusPulse.Domain.Users;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace CampusPulse.Api.Tests;

/// <summary>Our tokens: the access token as a bearer, and the refresh token's rotation, reuse detection and sign-out.</summary>
public sealed class SessionTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    [PostgresFact]
    public async Task The_access_token_is_ours_and_says_how_the_student_signed_in()
    {
        using var app = new AccountsApp(factory);

        var tokens = await app.SignInByEmail(AccountsApp.NewEmail());

        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(tokens.AccessToken);
        Assert.Equal(("campuspulse", "HS256", tokens.User.Id.ToString()), (jwt.Issuer, jwt.Alg, jwt.Subject));
        Assert.Equal(["campuspulse-api"], jwt.Audiences);
        Assert.Equal(["email"], jwt.GetPayloadValue<string[]>("amr"));
    }

    [PostgresFact]
    public async Task A_refresh_rotates_both_tokens_and_the_old_refresh_token_stops_working()
    {
        using var app = new AccountsApp(factory);
        var first = await app.SignInByEmail(AccountsApp.NewEmail());

        var second = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));

        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Equal((first.User.Id, false), (second.User.Id, second.IsNew));
        Assert.Equal(HttpStatusCode.OK, (await app.Send(HttpMethod.Get, "/me", bearer: second.AccessToken)).StatusCode);
        Assert.Equal(["email"], new JsonWebTokenHandler().ReadJsonWebToken(second.AccessToken).GetPayloadValue<string[]>("amr"));
        await using var db = factory.CreateDbContext();
        var rows = await db.RefreshTokens.Where(t => t.UserId == first.User.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows.Select(r => r.FamilyId).Distinct());
        Assert.DoesNotContain(rows, r => r.TokenHash == first.RefreshToken || r.TokenHash == second.RefreshToken);
    }

    /// <summary>Showing a token that was already replaced (more than a minute ago, by one the client has) means it was copied:
    /// the whole session is revoked, the newest token too, and the other sessions of the account are not.</summary>
    [PostgresFact]
    public async Task Reusing_a_replaced_refresh_token_revokes_its_whole_session()
    {
        using var app = new AccountsApp(factory);
        var email = AccountsApp.NewEmail();
        var phone = await app.SignInByEmail(email);
        var laptop = await app.SignInByEmail(email);
        var rotated = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = phone.RefreshToken }));
        await Use(app, rotated);
        app.Clock.Advance(RefreshToken.RetryWindow + TimeSpan.FromSeconds(1));

        var reuse = await app.Post("/auth/refresh", new { refreshToken = phone.RefreshToken });
        var newest = await app.Post("/auth/refresh", new { refreshToken = rotated.RefreshToken });
        var other = await app.Post("/auth/refresh", new { refreshToken = laptop.RefreshToken });

        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"), await AccountsApp.Problem(reuse));
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"), await AccountsApp.Problem(newest));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    /// <summary>A refresh whose answer got lost can be sent again, as long as the token that answer held is unused: it gets that same token again, so the family keeps one live token. Once that token is used, the old
    /// one is a copy again.</summary>
    [PostgresFact]
    public async Task A_lost_refresh_answer_can_be_retried_and_gets_the_same_token()
    {
        using var app = new AccountsApp(factory);
        var first = await app.SignInByEmail(AccountsApp.NewEmail());
        var lost = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        app.Clock.Advance(TimeSpan.FromSeconds(30));

        var retried = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));

        Assert.Equal(lost.RefreshToken, retried.RefreshToken);
        await using (var db = factory.CreateDbContext())
        {
            var live = Assert.Single(await db.RefreshTokens.Where(t => t.UserId == first.User.Id && t.RevokedAt == null).ToListAsync());
            Assert.Equal(RefreshToken.HashOf(retried.RefreshToken), live.TokenHash);
        }

        var next = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = retried.RefreshToken }));
        Assert.Equal(first.User.Id, next.User.Id);
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken })));
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = next.RefreshToken })));
    }

    /// <summary>The app was closed before the refresh's answer came: whenever it is next opened, its old token gets the same
    /// replacement (CampusPulse-ro/api#149).</summary>
    [PostgresFact]
    public async Task An_answer_that_never_came_can_be_asked_for_days_later()
    {
        using var app = new AccountsApp(factory, clockStart: DateTimeOffset.UtcNow.AddDays(-9)); // access tokens are checked on the real clock
        var first = await app.SignInByEmail(AccountsApp.NewEmail());
        var lost = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        app.Clock.Advance(TimeSpan.FromDays(9));

        var retried = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));

        Assert.Equal(lost.RefreshToken, retried.RefreshToken);
        await Use(app, retried); // this answer came
        var next = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = retried.RefreshToken }));
        Assert.Equal(first.User.Id, next.User.Id);
    }

    /// <summary>Once the client has the replacement (it used its access token), showing the original token again more than a
    /// minute later is a reuse that ends the session, although the replacement itself was never refreshed.</summary>
    [PostgresFact]
    public async Task A_replaced_token_is_a_reuse_once_the_client_has_its_replacement()
    {
        using var app = new AccountsApp(factory);
        var first = await app.SignInByEmail(AccountsApp.NewEmail());
        var second = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        await Use(app, second);
        app.Clock.Advance(TimeSpan.FromSeconds(30));

        // Within the minute: two tabs that sent it at once, the second answered after the first's tokens were in use.
        var retried = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        Assert.Equal(second.RefreshToken, retried.RefreshToken);
        app.Clock.Advance(RefreshToken.RetryWindow);

        var reuse = await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken });
        var live = await app.Post("/auth/refresh", new { refreshToken = second.RefreshToken });

        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"), await AccountsApp.Problem(reuse));
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"), await AccountsApp.Problem(live));
    }

    /// <summary>One write per refresh: the first use of an access token notes that the client has the refresh token it came
    /// with, the older one's access token doesn't speak for the newer.</summary>
    [PostgresFact]
    public async Task Using_an_access_token_notes_the_refresh_token_it_came_with()
    {
        using var app = new AccountsApp(factory);
        var first = await app.SignInByEmail(AccountsApp.NewEmail());
        var second = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = first.RefreshToken }));
        async Task<(DateTimeOffset? First, DateTimeOffset? Second)> Received()
        {
            await using var db = factory.CreateDbContext();
            var rows = await db.RefreshTokens.Where(t => t.UserId == first.User.Id).ToDictionaryAsync(t => t.TokenHash, t => t.ReceivedAt);
            return (rows[RefreshToken.HashOf(first.RefreshToken)], rows[RefreshToken.HashOf(second.RefreshToken)]);
        }

        Assert.Equal((null, null), await Received());
        await Use(app, first); // still valid for a while: it says nothing about the second
        var (firstAt, secondAt) = await Received();
        Assert.NotNull(firstAt);
        Assert.Null(secondAt);
        await Use(app, second);
        (_, secondAt) = await Received();
        Assert.NotNull(secondAt);
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await Use(app, second);
        Assert.Equal((firstAt, secondAt), await Received());
    }

    private static async Task Use(AccountsApp app, CampusPulse.Api.Accounts.TokenResponse tokens) =>
        Assert.Equal(HttpStatusCode.OK, (await app.Send(HttpMethod.Get, "/me", bearer: tokens.AccessToken)).StatusCode);

    /// <summary>Two refreshes of one token at once (a client that timed out and retried while the first was still
    /// running) both answer with the same refresh token, whichever finishes first: the client keeps a live token either
    /// way.</summary>
    [PostgresFact]
    public async Task Two_refreshes_of_one_token_at_once_get_the_same_refresh_token()
    {
        using var app = new AccountsApp(factory);
        var first = await app.SignInByEmail(AccountsApp.NewEmail());

        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => app.Post("/auth/refresh", new { refreshToken = first.RefreshToken })));

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        var tokens = await Task.WhenAll(answers.Select(AccountsApp.Tokens));
        Assert.Equal(tokens[0].RefreshToken, tokens[1].RefreshToken);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Single(await db.RefreshTokens.Where(t => t.UserId == first.User.Id && t.RevokedAt == null).ToListAsync());
        }

        app.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(HttpStatusCode.OK, (await app.Post("/auth/refresh", new { refreshToken = tokens[0].RefreshToken })).StatusCode);
    }

    [PostgresFact]
    public async Task A_refresh_token_expires_after_60_days()
    {
        using var app = new AccountsApp(factory);
        var tokens = await app.SignInByEmail(AccountsApp.NewEmail());
        app.Clock.Advance(TimeSpan.FromDays(60));

        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = tokens.RefreshToken })));
    }

    [PostgresTheory]
    [InlineData("")]
    [InlineData("not-a-token")]
    public async Task An_unknown_refresh_token_is_refused(string token)
    {
        using var app = new AccountsApp(factory);

        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = token })));
    }

    [PostgresFact]
    public async Task Signing_out_ends_the_session_and_is_idempotent()
    {
        using var app = new AccountsApp(factory);
        var tokens = await app.SignInByEmail(AccountsApp.NewEmail());
        var rotated = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = tokens.RefreshToken }));

        var signOut = await app.Post("/auth/sign-out", new { refreshToken = rotated.RefreshToken });
        var again = await app.Post("/auth/sign-out", new { refreshToken = rotated.RefreshToken });
        var unknown = await app.Post("/auth/sign-out", new { refreshToken = "nothing-like-it" });
        var refresh = await app.Post("/auth/refresh", new { refreshToken = rotated.RefreshToken });

        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.NoContent),
            (signOut.StatusCode, again.StatusCode, unknown.StatusCode));
        Assert.Equal((HttpStatusCode.Unauthorized, "session-ended"), await AccountsApp.Problem(refresh));
        await using var db = factory.CreateDbContext();
        Assert.All(await db.RefreshTokens.Where(t => t.UserId == tokens.User.Id).ToListAsync(), t => Assert.NotNull(t.RevokedAt));
    }

    private static async Task<string> RegisterPhone(AccountsApp app, TokenResponse session)
    {
        var token = PushTesting.NewToken();
        Assert.Equal(HttpStatusCode.Created, (await app.Post("/me/devices", new { token, platform = "android" }, session.AccessToken)).StatusCode);
        return token;
    }

    private async Task<bool> IsRegistered(string pushToken)
    {
        await using var db = factory.CreateDbContext();
        return await db.PushDevices.AnyAsync(d => d.Token == pushToken);
    }

    private static async Task<HttpStatusCode> Me(AccountsApp app, TokenResponse session) =>
        (await app.Send(HttpMethod.Get, "/me", bearer: session.AccessToken)).StatusCode;

    [PostgresFact]
    public async Task Signing_out_other_devices_ends_their_sessions_at_once_and_keeps_this_one()
    {
        using var app = new AccountsApp(factory);
        var email = AccountsApp.NewEmail();
        var (here, lost, lab) = (await app.SignInByEmail(email), await app.SignInByEmail(email), await app.SignInByEmail(email));
        var refreshed = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = lost.RefreshToken })); // both its access tokens live
        var someone = await app.SignInByEmail(AccountsApp.NewEmail());
        var (thisPhone, lostPhone, theirs) = (await RegisterPhone(app, here), await RegisterPhone(app, refreshed), await RegisterPhone(app, someone));

        var response = await app.Post("/me/sessions/sign-out-others", new { }, here.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<SignOutOthersResponse>(AccountsApp.Json))!.SignedOut);
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized],
            [await Me(app, lost), await Me(app, refreshed), await Me(app, lab)]);
        // A client there can tell that from a session that ran out (api#265), also with the token before its last one.
        foreach (var token in (string[])[refreshed.RefreshToken, lost.RefreshToken, lab.RefreshToken, refreshed.RefreshToken])
        {
            Assert.Equal((HttpStatusCode.Unauthorized, "session-ended"), await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = token })));
        }

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await Me(app, here), await Me(app, someone)));
        Assert.Equal((true, false, true), (await IsRegistered(thisPhone), await IsRegistered(lostPhone), await IsRegistered(theirs)));

        // Again: none left. This session goes on refreshing.
        var after = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = here.RefreshToken }));
        Assert.Equal(0, (await (await app.Post("/me/sessions/sign-out-others", new { }, after.AccessToken)).Content
            .ReadFromJsonAsync<SignOutOthersResponse>(AccountsApp.Json))!.SignedOut);
        Assert.Equal(HttpStatusCode.OK, await Me(app, after));
        Assert.True(await IsRegistered(thisPhone));
    }

    [PostgresFact]
    public async Task Signing_out_other_devices_needs_a_token_that_says_its_session()
    {
        using var app = new AccountsApp(factory);
        var email = AccountsApp.NewEmail();
        var (first, second) = (await app.SignInByEmail(email), await app.SignInByEmail(email));

        Assert.Equal((HttpStatusCode.Conflict, "session-unknown"), await AccountsApp.Problem(
            await app.Post("/me/sessions/sign-out-others", new { }, TestAuth.OwnToken(first.User.Id))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Post("/me/sessions/sign-out-others", new { })).StatusCode);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await Me(app, first), await Me(app, second)));
    }

    /// <summary>A refresh on the other device at the same moment doesn't get it a token that outlives the sign-out.</summary>
    [PostgresFact]
    public async Task A_refresh_at_the_same_moment_doesnt_survive_signing_out_the_others()
    {
        for (var i = 0; i < 8; i++)
        {
            using var app = new AccountsApp(factory);
            var email = AccountsApp.NewEmail();
            var (here, other) = (await app.SignInByEmail(email), await app.SignInByEmail(email));

            var refresh = app.Post("/auth/refresh", new { refreshToken = other.RefreshToken });
            var signOut = app.Post("/me/sessions/sign-out-others", new { }, here.AccessToken);
            await Task.WhenAll(refresh, signOut);

            Assert.Equal(HttpStatusCode.OK, (await signOut).StatusCode);
            await using var db = factory.CreateDbContext();
            var session = await db.RefreshTokens.Where(t => t.TokenHash == RefreshToken.HashOf(here.RefreshToken)).Select(t => t.FamilyId).SingleAsync();
            Assert.Equal([session], await db.RefreshTokens.Where(t => t.UserId == here.User.Id && t.RevokedAt == null).Select(t => t.FamilyId).ToListAsync());
            if ((await refresh).StatusCode == HttpStatusCode.OK)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await Me(app, await AccountsApp.Tokens(await refresh)));
            }
        }
    }

    /// <summary>A push device goes with the session that registered it, however that ends: signed out, its token copied, or
    /// expired unused.</summary>
    [PostgresFact]
    public async Task A_push_device_goes_with_its_session()
    {
        using var app = new AccountsApp(factory, clockStart: DateTimeOffset.UtcNow.AddMinutes(-5));
        var signedOut = await app.SignInByEmail(AccountsApp.NewEmail());
        var phone = await RegisterPhone(app, signedOut);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Post("/auth/sign-out", new { refreshToken = signedOut.RefreshToken })).StatusCode);
        Assert.False(await IsRegistered(phone));
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(app, signedOut)); // its access token too

        var copied = await app.SignInByEmail(AccountsApp.NewEmail());
        var next = await AccountsApp.Tokens(await app.Post("/auth/refresh", new { refreshToken = copied.RefreshToken }));
        phone = await RegisterPhone(app, next);
        app.Clock.Advance(TimeSpan.FromMinutes(2)); // the client has the new token: the old one is a reuse now
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = copied.RefreshToken })));
        Assert.False(await IsRegistered(phone));

        // The phone's next student has it: the session of the one before takes nothing with it.
        var (before, now) = (await app.SignInByEmail(AccountsApp.NewEmail()), await app.SignInByEmail(AccountsApp.NewEmail()));
        phone = await RegisterPhone(app, before);
        Assert.Equal(HttpStatusCode.OK, (await app.Post("/me/devices", new { token = phone, platform = "android" }, now.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Post("/auth/sign-out", new { refreshToken = before.RefreshToken })).StatusCode);
        Assert.True(await IsRegistered(phone));

        // Expired unused: the hourly cleanup.
        var cleanup = app.App.Services.GetRequiredService<SignInCleanup>();
        await cleanup.RunOnceAsync(CancellationToken.None);
        Assert.True(await IsRegistered(phone));
        app.Clock.Advance(TimeSpan.FromDays(61));
        await cleanup.RunOnceAsync(CancellationToken.None);
        Assert.False(await IsRegistered(phone));
    }

    public static TheoryData<string, string> BadTokens => new()
    {
        { "expired", TestAuth.OwnToken(Guid.NewGuid(), expired: true) },
        { "another key", TestAuth.OwnToken(Guid.NewGuid(), key: new byte[32]) },
        { "another audience", TestAuth.OwnToken(Guid.NewGuid(), audience: "someone-else") },
        { "no account id", TestAuth.OwnToken(Guid.NewGuid(), subject: "not-a-guid") },
    };

    [PostgresTheory]
    [MemberData(nameof(BadTokens))]
    public async Task Our_bearer_refuses_a_bad_token(string what, string token)
    {
        using var app = new AccountsApp(factory);

        var response = await app.Send(HttpMethod.Get, "/me", bearer: token);

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, what);
    }

    /// <summary>A valid token of an account that is gone (deleted from another device) finds no account.</summary>
    [PostgresFact]
    public async Task A_token_of_a_deleted_account_finds_none()
    {
        using var app = new AccountsApp(factory);
        var tokens = await app.SignInByEmail(AccountsApp.NewEmail());

        Assert.Equal(HttpStatusCode.NoContent, (await app.Send(HttpMethod.Delete, "/me", bearer: tokens.AccessToken)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await app.Send(HttpMethod.Get, "/me", bearer: tokens.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Post("/me", new { }, tokens.AccessToken)).StatusCode);
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = tokens.RefreshToken })));
    }

    [PostgresFact]
    public async Task Without_a_signing_key_no_session_is_issued()
    {
        using var app = new AccountsApp(factory, new Dictionary<string, string> { ["Auth:SigningKey"] = "" });

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "sign-in-unavailable"), await AccountsApp.Problem(await app.StartEmail(AccountsApp.NewEmail())));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "sign-in-unavailable"),
            await AccountsApp.Problem(await app.Post("/auth/refresh", new { refreshToken = "x" })));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Send(HttpMethod.Get, "/me", bearer: TestAuth.OwnToken(Guid.NewGuid()))).StatusCode);
    }

    [Fact]
    public void A_signing_key_must_be_base64_of_at_least_32_bytes()
    {
        using var tooShort = new KeyFactory(Convert.ToBase64String(new byte[16]));
        using var notBase64 = new KeyFactory("not base64!");

        Assert.Contains("at least 32 bytes", Assert.ThrowsAny<Exception>(() => tooShort.CreateClient()).ToString());
        Assert.Contains("must be base64", Assert.ThrowsAny<Exception>(() => notBase64.CreateClient()).ToString());
    }

    private sealed class KeyFactory(string key) : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=2");
            builder.UseSetting("Auth:SigningKey", key);
        }
    }
}
