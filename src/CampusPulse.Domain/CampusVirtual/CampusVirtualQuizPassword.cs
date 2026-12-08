namespace CampusPulse.Domain.CampusVirtual;

/// <summary>
/// The password of a quiz a student is taking in the app (CampusPulse-ro/api#86, UX spec 06 §6.4): Moodle asks for it on
/// every call of the attempt, so the API keeps it, encrypted, for the attempt's life, and drops it when the attempt ends
/// (finished, abandoned, or seen ended), when it stops working, when Campus Virtual is disconnected (the row hangs off the
/// connection) and at <see cref="ExpiresAt"/>.
/// <para>As the token: AES-256-GCM under a key derived from the Campus Virtual key file for this purpose alone, a random
/// nonce, and the account and attempt as associated data, so a row moved to another account or attempt doesn't decrypt.
/// Never logged, never returned.</para>
/// </summary>
public sealed class CampusVirtualQuizPassword
{
    private CampusVirtualQuizPassword()
    {
    }

    public CampusVirtualQuizPassword(Guid userId, long attemptId, ProtectedToken password, DateTimeOffset now, DateTimeOffset expiresAt)
    {
        if (password.Nonce.Length != CampusVirtualConnection.NonceBytes || password.Ciphertext.Length <= CampusVirtualConnection.TagBytes
            || password.KeyVersion < 1)
        {
            throw new ArgumentException("Not an AES-GCM encrypted password.", nameof(password));
        }

        UserId = userId;
        AttemptId = attemptId;
        Ciphertext = password.Ciphertext;
        Nonce = password.Nonce;
        KeyVersion = password.KeyVersion;
        CreatedAt = now;
        ExpiresAt = expiresAt;
    }

    public Guid UserId { get; private set; }

    /// <summary>Moodle's id of the attempt.</summary>
    public long AttemptId { get; private set; }

    public byte[] Ciphertext { get; private set; } = [];

    public byte[] Nonce { get; private set; } = [];

    public int KeyVersion { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When it goes even if the attempt never ended here: the attempt's end with its grace period and a margin, or,
    /// for an attempt nothing ends, a while after it was last given.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    public ProtectedToken Password => new(Ciphertext, Nonce, KeyVersion);
}
