using System.Net.Http.Headers;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Accounts.Email;

public static class EmailSetup
{
    /// <summary>The sender: Resend when <c>Email:ResendApiKey</c> is set; else the logging sender in Development and
    /// none elsewhere.</summary>
    public static WebApplicationBuilder AddCampusPulseEmail(this WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<EmailOptions>()
            .Bind(builder.Configuration.GetSection(EmailOptions.Section))
            .Validate(o => string.IsNullOrWhiteSpace(o.ReplyTo) || IsOneAddress(o.ReplyTo),
                "Email:ReplyTo must be one plain email address, like campuspulse@thorsp.net, or empty for none.")
            .ValidateOnStart();
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Email:ResendApiKey"]))
        {
            builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>((provider, client) =>
            {
                client.BaseAddress = ResendEmailSender.BaseAddress;
                client.Timeout = ResendEmailSender.Timeout;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                    provider.GetRequiredService<IOptions<EmailOptions>>().Value.ResendApiKey!.Trim());
            });
        }
        else if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddSingleton<IEmailSender, LoggingEmailSender>();
        }
        else
        {
            builder.Services.AddSingleton<IEmailSender, UnavailableEmailSender>();
        }

        return builder;
    }

    /// <summary>One plain address with a dotted domain: Resend refuses an email whose Reply-To it can't parse, so a typo
    /// here would fail every sign-in code quietly. Checked at startup instead.</summary>
    public static bool IsOneAddress(string value)
    {
        var trimmed = value.Trim();
        return MailAddress.TryCreate(trimmed, out var address)
            && address.Address == trimmed
            && address.Host.Contains('.', StringComparison.Ordinal)
            && !address.Host.EndsWith('.');
    }
}
