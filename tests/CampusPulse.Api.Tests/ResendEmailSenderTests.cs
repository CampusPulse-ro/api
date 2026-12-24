using System.Net;
using System.Text.Json;
using CampusPulse.Api.Accounts.Email;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>The Resend sender against a stand-in for Resend's API.</summary>
public sealed class ResendEmailSenderTests
{
    private sealed class StubResend(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, JsonElement Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request, JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone()));
            return new HttpResponseMessage(status) { Content = new StringContent("""{ "id": "e-1" }""") };
        }
    }

    private static ResendEmailSender Sender(HttpMessageHandler handler, EmailOptions? options = null)
    {
        var client = new HttpClient(handler) { BaseAddress = ResendEmailSender.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "re_test");
        return new ResendEmailSender(client, Options.Create(options ?? new EmailOptions()), NullLogger<ResendEmailSender>.Instance);
    }

    [Fact]
    public async Task It_posts_the_message_to_Resend_from_CampusPulse()
    {
        var resend = new StubResend(HttpStatusCode.OK);

        var sent = await Sender(resend).SendAsync(SignInEmail.Compose("ana@example.com", "123456", SignInLanguage.En), default);

        Assert.True(sent);
        var (request, body) = Assert.Single(resend.Calls);
        Assert.Equal((HttpMethod.Post, "https://api.resend.com/emails"), (request.Method, request.RequestUri!.ToString()));
        Assert.Equal("Bearer re_test", request.Headers.Authorization!.ToString());
        Assert.Equal("CampusPulse <no-reply@campuspulse.thorsp.net>", body.GetProperty("from").GetString());
        Assert.Equal(["ana@example.com"], body.GetProperty("to").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("campuspulse@thorsp.net", body.GetProperty("reply_to").GetString());
        Assert.Equal("Your CampusPulse sign-in code", body.GetProperty("subject").GetString());
        Assert.Contains("123456", body.GetProperty("text").GetString());
        Assert.Contains("123456", body.GetProperty("html").GetString());
    }

    [Fact]
    public async Task An_empty_reply_to_sends_none()
    {
        var resend = new StubResend(HttpStatusCode.OK);

        await Sender(resend, new EmailOptions { ReplyTo = " " }).SendAsync(SignInEmail.Compose("ana@example.com", "123456", SignInLanguage.En), default);

        Assert.False(Assert.Single(resend.Calls).Body.TryGetProperty("reply_to", out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refusal_is_not_sent(HttpStatusCode status) =>
        Assert.False(await Sender(new StubResend(status)).SendAsync(SignInEmail.Compose("ana@example.com", "123456", SignInLanguage.Ro), default));

    private sealed class Refusal(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(body) });
    }

    private sealed class Lines : ILogger<ResendEmailSender>
    {
        public List<(LogLevel Level, EventId Event, string Text)> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            All.Add((logLevel, eventId, formatter(state, exception)));
    }

    /// <summary>One warning under a name of its own, which the Pi's watch goes by (api#267), with Resend's name for the error and nothing else of its
    /// answer.</summary>
    [Theory]
    [InlineData("""{ "statusCode": 429, "name": "daily_quota_exceeded", "message": "You have reached your daily quota (ana@example.com)" }""", "daily_quota_exceeded")]
    [InlineData("""{ "statusCode": 429, "name": "ana@example.com" }""", "unknown")]
    [InlineData("""{ "name": { "a": 1 } }""", "unknown")]
    [InlineData("<html>Too many</html>", "unknown")]
    [InlineData("", "unknown")]
    public async Task A_refusal_is_one_warning_that_can_be_watched(string body, string error)
    {
        var log = new Lines();
        var client = new HttpClient(new Refusal(body)) { BaseAddress = ResendEmailSender.BaseAddress };
        Assert.False(await new ResendEmailSender(client, Options.Create(new EmailOptions()), log)
            .SendAsync(SignInEmail.Compose("ana@example.com", "123456", SignInLanguage.En), default));
        var line = Assert.Single(log.All);
        Assert.Equal((LogLevel.Warning, 90, "EmailRefused", $"Resend refused an email: HTTP 429, {error}"), (line.Level, line.Event.Id, line.Event.Name, line.Text));
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }

    [Fact]
    public async Task An_unreachable_Resend_is_not_sent() =>
        Assert.False(await Sender(new Unreachable()).SendAsync(SignInEmail.Compose("ana@example.com", "123456", SignInLanguage.En), default));
}

/// <summary>Which sender the app picks, and how it sets Resend's client up, without a database.</summary>
public sealed class EmailSetupTests
{
    /// <summary>Like the push client, the Resend client keeps the default proxy (<c>HTTPS_PROXY</c> on Linux): that's
    /// how it reaches Resend through the Pi's egress proxy.</summary>
    [Fact]
    public void With_a_key_it_sends_through_Resend_by_the_default_proxy()
    {
        using var factory = new CampusPulseAppFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Email:ResendApiKey", " re_test_key "));

        Assert.IsType<ResendEmailSender>(app.Services.CreateScope().ServiceProvider.GetRequiredService<IEmailSender>());
        var handler = app.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(IEmailSender));
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        var (useProxy, proxy) = handler switch
        {
            HttpClientHandler h => (h.UseProxy, h.Proxy),
            SocketsHttpHandler s => (s.UseProxy, s.Proxy),
            _ => throw new InvalidOperationException($"Unexpected primary handler {handler.GetType()}"),
        };
        Assert.True(useProxy);
        Assert.Null(proxy);

        var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IEmailSender));
        Assert.Equal(ResendEmailSender.Timeout, client.Timeout);
        Assert.Equal(ResendEmailSender.BaseAddress, client.BaseAddress);
        Assert.Equal("Bearer re_test_key", client.DefaultRequestHeaders.Authorization!.ToString());
    }

    [Theory]
    [InlineData("Testing", typeof(UnavailableEmailSender))]
    [InlineData("Production", typeof(UnavailableEmailSender))]
    [InlineData("Development", typeof(LoggingEmailSender))]
    public void Without_a_key_only_Development_has_a_sender(string environment, Type expected)
    {
        using var factory = new CampusPulseAppFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));

        var sender = app.Services.CreateScope().ServiceProvider.GetRequiredService<IEmailSender>();

        Assert.IsType(expected, sender);
        Assert.Equal(expected == typeof(LoggingEmailSender), sender.IsConfigured);
    }
    [Theory]
    [InlineData("campuspulse@thorsp.net", true)]
    [InlineData(" campuspulse@thorsp.net ", true)]
    [InlineData("campuspulse@thorsp", false)]
    [InlineData("campuspulse@thorsp.", false)]
    [InlineData("campuspulse.thorsp.net", false)]
    [InlineData("CampusPulse <campuspulse@thorsp.net>", false)]
    [InlineData("a@thorsp.net, b@thorsp.net", false)]
    public void A_reply_to_must_be_one_plain_address(string value, bool valid) =>
        Assert.Equal(valid, EmailSetup.IsOneAddress(value));

    /// <summary>Resend refuses an email with a Reply-To it can't parse, so a typo would make every code email fail while
    /// the API looked healthy: it stops the start instead.</summary>
    [Fact]
    public void A_bad_reply_to_stops_the_start()
    {
        using var factory = new CampusPulseAppFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Email:ReplyTo", "campuspulse@thorsp"));

        var e = Record.Exception(() => app.Services);

        Assert.NotNull(e);
        var chain = new List<Exception>();
        for (var x = e; x is not null; x = x.InnerException)
        {
            chain.Add(x);
        }

        Assert.Contains(chain, x => x is OptionsValidationException && x.Message.Contains("Email:ReplyTo", StringComparison.Ordinal));
    }

    /// <summary>The README's "empty: none" holds: an empty setting replaces the default rather than being skipped.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("replies@campuspulse.example")]
    public void An_empty_or_plain_reply_to_starts_and_is_used(string value)
    {
        using var factory = new CampusPulseAppFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Email:ReplyTo", value));

        Assert.Equal(value, app.Services.GetRequiredService<IOptions<EmailOptions>>().Value.ReplyTo ?? "");
    }
}

/// <summary>What every code email says and doesn't (#73: Outlook at UPT filed them as phishing).</summary>
public sealed class SignInEmailTests
{
    public static TheoryData<SignInLanguage, CodePurpose> Kinds()
    {
        var kinds = new TheoryData<SignInLanguage, CodePurpose>();
        foreach (var language in Enum.GetValues<SignInLanguage>())
        {
            foreach (var purpose in Enum.GetValues<CodePurpose>())
            {
                kinds.Add(language, purpose);
            }
        }

        return kinds;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void No_code_in_the_subject_no_organisation_named_and_one_link_to_the_site(SignInLanguage language, CodePurpose purpose)
    {
        var message = SignInEmail.Compose("ana@student.example", "482913", language, purpose);

        Assert.DoesNotContain("482913", message.Subject);
        Assert.DoesNotMatch(@"\d", message.Subject);
        Assert.Contains("CampusPulse", message.Subject);
        Assert.Contains("482913", message.Text);
        Assert.Contains("482913", message.Html);
        Assert.DoesNotContain("UPT", message.Subject + message.Text + message.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(language == SignInLanguage.Ro ? "o aplicație de campus făcută de studenți" : "a student-made campus app", message.Text);
        Assert.Contains(language == SignInLanguage.Ro ? "ignoră acest email" : "ignore this email", message.Text);
        Assert.Equal(["https://campuspulse.thorsp.net"], System.Text.RegularExpressions.Regex.Matches(message.Text, @"https?://\S+").Select(m => m.Value));
        Assert.Equal(["https://campuspulse.thorsp.net"],
            System.Text.RegularExpressions.Regex.Matches(message.Html, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public void Each_purpose_has_its_own_subject_in_each_language()
    {
        var subjects = Kinds().Select(k => SignInEmail.Compose("ana@student.example", "482913", (SignInLanguage)k[0], (CodePurpose)k[1]).Subject).ToList();

        Assert.Equal(subjects.Count, subjects.Distinct().Count());
        Assert.Contains("Your CampusPulse sign-in code", subjects);
        Assert.Contains("Codul tău de conectare CampusPulse", subjects);
    }
    /// <summary>The email states the code's real lifetime, the one the API answers as <c>expiresInSeconds</c>.</summary>
    [Fact]
    public void The_expiry_comes_from_the_code_lifetime()
    {
        var minutes = (int)CampusPulse.Domain.Users.EmailSignInCode.Lifetime.TotalMinutes;

        Assert.Contains($"It expires in {SignInEmail.EnMinutes(minutes)}.", SignInEmail.Compose("a@b.example", "482913", SignInLanguage.En).Text);
        Assert.Contains($"Codul expiră în {SignInEmail.RoMinutes(minutes)}.", SignInEmail.Compose("a@b.example", "482913", SignInLanguage.Ro).Text);
    }

    /// <summary>The code to the current address when a change needs it (#75): names the new address masked (escaped in
    /// the HTML), never in full.</summary>
    [Theory]
    [InlineData(SignInLanguage.En, "Confirm the new email of your CampusPulse account")]
    [InlineData(SignInLanguage.Ro, "Confirmă noua adresă de email a contului tău CampusPulse")]
    public void The_current_address_code_names_the_new_address_masked(SignInLanguage language, string subject)
    {
        var message = SignInEmail.Compose("ana@example.com", "482913", language, CodePurpose.ConfirmEmailChange, "&nna.pop@gmail.com");

        Assert.Equal(subject, message.Subject);
        Assert.Contains("&***@gmail.com", message.Text);
        Assert.Contains("&amp;***@gmail.com", message.Html);
        Assert.DoesNotContain("nna.pop", message.Text + message.Html);
        Assert.Contains("482913", message.Text);
    }

    /// <summary>The notice to the old address after a change (#75): the same rules as the code emails, the new address
    /// masked (escaped in the HTML), and no code.</summary>
    [Theory]
    [InlineData(SignInLanguage.En, "Your CampusPulse email was changed", "a student-made campus app")]
    [InlineData(SignInLanguage.Ro, "Adresa de email a contului tău CampusPulse a fost schimbată", "o aplicație de campus făcută de studenți")]
    public void The_email_changed_notice_names_the_new_address_masked(SignInLanguage language, string subject, string who)
    {
        var message = SignInEmail.EmailChanged("ana@student.upt.ro", "&nna.pop@gmail.com", language);

        Assert.Equal(("ana@student.upt.ro", subject), (message.To, message.Subject));
        Assert.Contains(who, message.Text);
        Assert.Contains("&***@gmail.com", message.Text);
        Assert.Contains("&amp;***@gmail.com", message.Html);
        Assert.DoesNotContain("nna.pop", message.Text + message.Html);
        Assert.DoesNotContain("UPT", message.Subject + message.Text + message.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"\d{6}", message.Text);
        Assert.Equal(["https://campuspulse.thorsp.net"], System.Text.RegularExpressions.Regex.Matches(message.Text, @"https?://\S+").Select(m => m.Value));
        Assert.Equal(["https://campuspulse.thorsp.net"],
            System.Text.RegularExpressions.Regex.Matches(message.Html, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
    }

    [Theory]
    [InlineData(1, "1 minute", "1 minut")]
    [InlineData(10, "10 minutes", "10 minute")]
    [InlineData(19, "19 minutes", "19 minute")]
    [InlineData(20, "20 minutes", "20 de minute")]
    [InlineData(100, "100 minutes", "100 de minute")]
    [InlineData(101, "101 minutes", "101 minute")]
    [InlineData(120, "120 minutes", "120 de minute")]
    public void Minutes_read_right_in_both_languages(int n, string en, string ro)
    {
        Assert.Equal(en, SignInEmail.EnMinutes(n));
        Assert.Equal(ro, SignInEmail.RoMinutes(n));
    }
}
