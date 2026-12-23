using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CampusPulse.Api.Tests;

/// <summary>
/// Every error a browser can get from <c>/auth/*</c> carries the CORS headers: without them the web app sees a CORS block
/// instead of the status, and can't tell a 401 (sign in again) from a 429 (wait) from a 503 (try later)
/// (CampusPulse-ro/api#108). On a real Kestrel server, which enforces the body limit, with a database that can't be reached:
/// a call that needs it fails with a real exception.
/// </summary>
public sealed class AuthCorsTests
{
    public const string Origin = "https://feat-x.campuspulse-web.pages.dev";

    private sealed class Factory(bool signIn, IReadOnlyDictionary<string, string>? settings = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres",
                "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=2");
            builder.UseSetting("Reminders:Enabled", "false");
            builder.UseSetting("Limits:MaxRequestBodyBytes", "1024");
            builder.UseSetting("Cors:AllowedOrigins:0", "https://*.campuspulse-web.pages.dev");
            if (signIn)
            {
                TestAuth.Configure(builder);
            }

            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }
        }
    }

    private static HttpClient Start(Factory factory)
    {
        factory.UseKestrel(0);
        factory.StartServer();
        return factory.CreateClient();
    }

    private static HttpRequestMessage Post(string path, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", Origin);
        return request;
    }

    /// <summary>The origin echoed, and the headers a client reads from an error exposed: the request id (for a report) and
    /// Retry-After (a 429, a 503).</summary>
    public static async Task<(HttpStatusCode Status, string? Type)> Checked(HttpResponseMessage response)
    {
        var status = response.StatusCode;
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origin), $"{(int)status}: no Access-Control-Allow-Origin");
        Assert.Equal(Origin, origin.Single());
        var exposed = response.Headers.GetValues("Access-Control-Expose-Headers").SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries)).ToHashSet();
        Assert.Superset(new HashSet<string>(["X-Request-Id", "Retry-After"]), exposed);
        var text = await response.Content.ReadAsStringAsync();
        return (status, text.Length > 0 && JsonSerializer.Deserialize<JsonElement>(text).TryGetProperty("type", out var type) ? type.GetString() : null);
    }

    [Fact]
    public async Task Every_error_of_auth_carries_the_cors_headers()
    {
        using var factory = new Factory(signIn: true);
        var client = Start(factory);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-request"), await Checked(await client.SendAsync(Post("/auth/refresh", "not json"))));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "body-too-large"), await Checked(await client.SendAsync(Post("/auth/refresh",
            $$"""{ "refreshToken": "{{new string('x', 2048)}}" }"""))));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-email"), await Checked(await client.SendAsync(Post("/auth/email/start",
            """{ "email": "not an address", "language": "en" }"""))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "microsoft-token-invalid"), await Checked(await client.SendAsync(Post("/auth/microsoft",
            """{ "accessToken": "not a token" }"""))));
        // A path that isn't one: the authorization fallback's 401 (empty), before routing could say 404.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Checked(await client.SendAsync(Post("/auth/nothing-here", "{}")))).Status);

        // The database can't be reached: the refresh fails with an exception, answered by the exception handler.
        var failed = await client.SendAsync(Post("/auth/refresh", """{ "refreshToken": "a-token-the-database-would-look-up" }"""));
        Assert.Equal(HttpStatusCode.InternalServerError, (await Checked(failed)).Status);
    }

    [Fact]
    public async Task Sign_in_not_configured_and_the_rate_limit_carry_them_too()
    {
        using (var unconfigured = new Factory(signIn: false))
        {
            var client = Start(unconfigured);
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "sign-in-unavailable"), await Checked(await client.SendAsync(Post("/auth/refresh",
                """{ "refreshToken": "x" }"""))));
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "sign-in-unavailable"), await Checked(await client.SendAsync(Post("/auth/microsoft",
                """{ "accessToken": "x" }"""))));
        }

        using var limited = new Factory(signIn: true, new Dictionary<string, string>
        {
            ["RateLimits:Anonymous:Burst"] = "1",
            ["RateLimits:Anonymous:PerMinute"] = "1",
        });
        var limitedClient = Start(limited);
        await limitedClient.SendAsync(Post("/auth/refresh", "not json"));
        var refused = await limitedClient.SendAsync(Post("/auth/refresh", "not json"));
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited"), await Checked(refused));
        Assert.True(refused.Headers.RetryAfter is not null);
    }
}

/// <summary>A second tab refreshing with the token the first one already replaced: within the retry window it gets the
/// same new token, after it the session is over. Both answers carry the CORS headers (CampusPulse-ro/api#108).</summary>
public sealed class AuthCorsSessionTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static HttpRequestMessage Refresh(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth/refresh") { Content = JsonContent.Create(new { refreshToken = token }) };
        request.Headers.Add("Origin", AuthCorsTests.Origin);
        return request;
    }

    [PostgresFact]
    public async Task A_second_tabs_refresh_carries_the_cors_headers_whatever_it_gets()
    {
        using var app = new AccountsApp(factory, new Dictionary<string, string> { ["Cors:AllowedOrigins:0"] = "https://*.campuspulse-web.pages.dev" });
        var session = await app.SignInByEmail(AccountsApp.NewEmail());

        Assert.Equal(HttpStatusCode.OK, (await AuthCorsTests.Checked(await app.Client.SendAsync(Refresh(session.RefreshToken)))).Status);
        var again = await app.Client.SendAsync(Refresh(session.RefreshToken)); // the second tab
        var tokens = await again.Content.ReadFromJsonAsync<CampusPulse.Api.Accounts.TokenResponse>(AccountsApp.Json);
        Assert.Equal(HttpStatusCode.OK, (await AuthCorsTests.Checked(again)).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.Send(HttpMethod.Get, "/me", bearer: tokens!.AccessToken)).StatusCode);
        app.Clock.Advance(CampusPulse.Domain.Users.RefreshToken.RetryWindow + TimeSpan.FromSeconds(1));
        Assert.Equal((HttpStatusCode.Unauthorized, "refresh-invalid"), await AuthCorsTests.Checked(await app.Client.SendAsync(Refresh(session.RefreshToken))));
    }
}
