namespace CampusPulse.Domain.Users;

/// <summary>
/// A provider account the student unlinked from their CampusPulse account (Sebastian's rule, CampusPulse-ro/api#65:
/// "if a user chose to cut it off then I see no point in trying to link it again until they decide"). While a row
/// exists, signing in with that provider account never links it to an account by itself: the client asks the student
/// to reconnect it to <see cref="UserId"/> (with a code to that account's email) or to make a new account. Linking it
/// again removes the row; deleted with the account, after which the provider account is free again.
/// </summary>
public sealed class UnlinkedIdentity
{
    private UnlinkedIdentity()
    {
    }

    public UnlinkedIdentity(string provider, string subject, Guid userId, DateTimeOffset now)
    {
        Provider = provider;
        Subject = subject;
        UserId = userId;
        UnlinkedAt = now;
    }

    public string Provider { get; private set; } = "";

    public string Subject { get; private set; } = "";

    public Guid UserId { get; private set; }

    public DateTimeOffset UnlinkedAt { get; private set; }

    /// <summary>Unlinked again: the latest unlink is what a sign-in offers to reconnect to.</summary>
    public void Again(DateTimeOffset now) => UnlinkedAt = now;
}
