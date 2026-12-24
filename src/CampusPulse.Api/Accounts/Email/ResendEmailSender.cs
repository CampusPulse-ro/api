using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Accounts.Email;

/// <summary>The <c>Email</c> configuration section.</summary>
public sealed class EmailOptions
{
    public const string Section = "Email";

    /// <summary>Resend's API key; sent as a bearer token. Unset: no emails (sign-in by email answers 503), except the
    /// logging sender in Development.</summary>
    public string? ResendApiKey { get; set; }

    /// <summary>The sender, with a name; its domain must be verified at Resend.</summary>
    public string From { get; set; } = "CampusPulse <no-reply@campuspulse.thorsp.net>";

    /// <summary>Where a reply goes: a real, read address (a no-reply sender with nowhere to answer looks like phishing,
    /// #73). Empty: none.</summary>
    public string? ReplyTo { get; set; } = "campuspulse@thorsp.net";
}

/// <summary>
/// Sends through Resend (<c>POST https://api.resend.com/emails</c>), a typed HttpClient with a 15 s timeout. Like the
/// push client it sets no proxy of its own, so on the Pi it goes through the egress proxy (<c>api.resend.com</c> is on
/// its allow-list). Logs the outcome only, never the address, the subject or Resend's answer (which may quote them) but its error's name. The
/// Pi's watch goes by the event names <c>EmailRefused</c> and <c>EmailProviderUnreachable</c>: keep them (api#267).
/// </summary>
public sealed partial class ResendEmailSender(HttpClient http, IOptions<EmailOptions> options, ILogger<ResendEmailSender> logger) : IEmailSender
{
    public static readonly Uri BaseAddress = new("https://api.resend.com/");
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public bool IsConfigured => true;

    public async Task<bool> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("emails",
                new ResendEmail(options.Value.From, [message.To], message.Subject, message.Text, message.Html,
                    string.IsNullOrWhiteSpace(options.Value.ReplyTo) ? null : options.Value.ReplyTo.Trim()), cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            LogRefused(logger, (int)response.StatusCode, await ErrorAsync(response, cancellationToken));
            return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, e.GetType().Name);
            return false;
        }
    }

    /// <summary>The name of Resend's error (<c>daily_quota_exceeded</c>, <c>rate_limit_exceeded</c>, <c>validation_error</c>…); "unknown" for anything
    /// that isn't such a name.</summary>
    private static async Task<string> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 and <= 40 } text && text.All(c => c is (>= 'a' and <= 'z') or '_') ? text : "unknown";
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException or InvalidOperationException)
        {
            return "unknown";
        }
    }

    private sealed record ResendEmail(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] IReadOnlyList<string> To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("reply_to"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplyTo);

    [LoggerMessage(EventId = 90, EventName = "EmailRefused", Level = LogLevel.Warning, Message = "Resend refused an email: HTTP {Status}, {Error}")]
    private static partial void LogRefused(ILogger logger, int status, string error);

    [LoggerMessage(EventId = 91, EventName = "EmailProviderUnreachable", Level = LogLevel.Warning, Message = "Resend couldn't be reached: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string reason);
}
