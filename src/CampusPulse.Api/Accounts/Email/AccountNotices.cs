namespace CampusPulse.Api.Accounts.Email;

/// <summary>Emails that tell an account's address of a change to the account, with no code in them. Best effort, after the change has committed and
/// whether or not the client still waits: a failure is logged (never the address) and the change stands.</summary>
internal static partial class AccountNotices
{
    /// <param name="what">The change, for the log.</param>
    public static async Task SendAsync(IEmailSender sender, EmailMessage message, string what, ILogger logger)
    {
        bool sent;
        try
        {
            sent = sender.IsConfigured && await sender.SendAsync(message, CancellationToken.None);
        }
        catch (Exception e)
        {
            LogNotSent(logger, what, e.GetType().Name);
            return;
        }

        if (!sent)
        {
            LogNotSent(logger, what, "not sent");
        }
    }

    [LoggerMessage(EventId = 112, Level = LogLevel.Warning, Message = "The notice to an account's address wasn't sent ({What}): {Reason}")]
    private static partial void LogNotSent(ILogger logger, string what, string reason);
}
