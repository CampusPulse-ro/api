using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CampusPulse.Api.Accounts.Email;

namespace CampusPulse.Api.Tests;

/// <summary>Stands in for Resend: keeps every message, and can be told to fail (<see cref="Refuse"/>,
/// <see cref="RefuseIf"/>), to throw (<see cref="Throw"/>), or to wait (<see cref="Before"/>).</summary>
public sealed partial class CapturingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public bool IsConfigured { get; set; } = true;

    public bool Refuse { get; set; }

    public bool Throw { get; set; }

    /// <summary>Refuses the messages it is true for (one address of several, say).</summary>
    public Func<EmailMessage, bool>? RefuseIf { get; set; }

    /// <summary>Awaited before each send: to hold sends, or to see whether two overlap.</summary>
    public Func<EmailMessage, Task>? Before { get; set; }

    public IReadOnlyList<EmailMessage> Sent => [.. _sent];

    public async Task<bool> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (Before is { } before)
        {
            await before(message);
        }

        if (Refuse || RefuseIf?.Invoke(message) == true)
        {
            return false;
        }

        if (Throw)
        {
            throw new InvalidOperationException("The email sender broke.");
        }

        _sent.Enqueue(message);
        return true;
    }

    /// <summary>The code of the latest message to <paramref name="email"/>.</summary>
    public string CodeFor(string email) => Code(_sent.Last(m => m.To == email.Trim().ToLowerInvariant()));

    public static string Code(EmailMessage message) => SixDigits().Match(message.Text).Value;

    [GeneratedRegex(@"\b\d{6}\b")]
    private static partial Regex SixDigits();
}
