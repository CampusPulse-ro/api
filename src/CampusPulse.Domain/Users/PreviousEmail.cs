namespace CampusPulse.Domain.Users;

/// <summary>
/// An address an account's email was changed away from (#75). It stays the account's in one way: an email code to it
/// answers that the account signs in with another email now, rather than making a second, empty account for it, and a
/// UPT sign-in with it (a UPT address) links to that account as it did before the change. One row per account and
/// address; changing back to it removes the row; deleted with the account.
/// </summary>
public sealed class PreviousEmail
{
    private PreviousEmail()
    {
    }

    public PreviousEmail(Guid userId, string email, DateTimeOffset changedAt)
    {
        UserId = userId;
        Email = Emails.Normalize(email);
        ChangedAt = changedAt;
    }

    public Guid UserId { get; private set; }

    /// <summary>Normalized (<see cref="Emails.Normalize"/>).</summary>
    public string Email { get; private set; } = "";

    /// <summary>When the account last moved away from it: of several accounts that had it, the latest answers.</summary>
    public DateTimeOffset ChangedAt { get; private set; }

    public void Again(DateTimeOffset changedAt) => ChangedAt = changedAt;
}
