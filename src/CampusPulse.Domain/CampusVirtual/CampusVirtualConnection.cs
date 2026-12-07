namespace CampusPulse.Domain.CampusVirtual;

/// <summary>
/// A student's Campus Virtual (cv.upt.ro, Moodle) connection (CampusPulse-ro/api#86): their <c>moodle_mobile_app</c>
/// web service token, which the API keeps so it can call Campus Virtual for every client. One per account, deleted with
/// it, when UPT is unlinked and when the student disconnects.
/// <para>The token is never stored in the clear: <see cref="Ciphertext"/> is AES-256-GCM (the 16-byte tag at its end)
/// under the key <see cref="KeyVersion"/> of the API's key file, with a random <see cref="Nonce"/> and the account id
/// as associated data, so a row copied to another account doesn't decrypt. The key is in no database and no backup.</para>
/// <para>When Campus Virtual refuses the token (it expired), or it can't be decrypted any more, the token goes and the
/// row stays as a marker (<see cref="RefusedAt"/>, no ciphertext, nonce or key version), so the apps can tell the student
/// "your access expired, connect again" rather than "connect".</para>
/// </summary>
public sealed class CampusVirtualConnection
{
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int UsernameMaxLength = 100;
    public const int FullNameMaxLength = 256;

    /// <summary>How stale <see cref="LastUsedAt"/> may get before a call refreshes it, so using Campus Virtual doesn't
    /// mean a database write every time.</summary>
    public static readonly TimeSpan UsedGranularity = TimeSpan.FromMinutes(5);

    private CampusVirtualConnection()
    {
    }

    public CampusVirtualConnection(Guid userId, ProtectedToken token, MoodleAccount account, DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        UserId = userId;
        NewToken(token, account, expiresAt, now);
    }

    public Guid UserId { get; private set; }

    /// <summary>The encrypted token followed by the GCM tag; null once the token was refused.</summary>
    public byte[]? Ciphertext { get; private set; }

    /// <summary>The GCM nonce, random per encryption (so a row's nonce also tells one encryption from another); null once
    /// the token was refused.</summary>
    public byte[]? Nonce { get; private set; }

    /// <summary>The version of the key it was encrypted with (the key file holds every version still needed); null once
    /// the token was refused.</summary>
    public int? KeyVersion { get; private set; }

    /// <summary>The Moodle account the token belongs to (<c>core_webservice_get_site_info</c>): its id, username and
    /// name. Not secret; kept after a refusal, to say whose access expired.</summary>
    public long MoodleUserId { get; private set; }

    public string MoodleUsername { get; private set; } = "";

    public string MoodleFullName { get; private set; } = "";

    /// <summary>When this connection was made (a new token replaces the time; the same token again keeps it).</summary>
    public DateTimeOffset ConnectedAt { get; private set; }

    /// <summary>The latest the token can expire, when known: Moodle doesn't tell, so this is when the API first saw
    /// this token plus the site's token lifetime. It may die sooner (the official Moodle app shares the token and may
    /// have minted it earlier).</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset LastUsedAt { get; private set; }

    /// <summary>When Campus Virtual refused the token (or it couldn't be decrypted): the token is gone and the student has
    /// to connect again. Null while the connection works.</summary>
    public DateTimeOffset? RefusedAt { get; private set; }

    /// <summary>The token stored here, encrypted; null once it was refused.</summary>
    public ProtectedToken? Token => Ciphertext is { } ciphertext && Nonce is { } nonce && KeyVersion is { } version
        ? new ProtectedToken(ciphertext, nonce, version)
        : null;

    /// <summary>The same token connected again: its time of connection and expiry stay, the rest is refreshed.</summary>
    public void Reconnected(ProtectedToken token, MoodleAccount account, DateTimeOffset now)
    {
        SetToken(token);
        SetAccount(account);
        LastUsedAt = now;
    }

    /// <summary>A token that isn't the stored one (or none was stored): it starts its own connection.</summary>
    public void NewToken(ProtectedToken token, MoodleAccount account, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        SetToken(token);
        SetAccount(account);
        ExpiresAt = expiresAt;
        ConnectedAt = now;
        LastUsedAt = now;
    }

    /// <summary>The same token encrypted again under the current key (a key rotation).</summary>
    public void Reencrypted(ProtectedToken token) => SetToken(token);

    /// <summary>Campus Virtual refused the token, or it can't be decrypted: it goes, the Moodle account stays.</summary>
    public void Refused(DateTimeOffset now)
    {
        Ciphertext = null;
        Nonce = null;
        KeyVersion = null;
        ExpiresAt = null;
        RefusedAt = now;
    }

    /// <summary>Records a use; true when <see cref="LastUsedAt"/> was old enough to be written again.</summary>
    public bool Used(DateTimeOffset now)
    {
        if (now - LastUsedAt < UsedGranularity)
        {
            return false;
        }

        LastUsedAt = now;
        return true;
    }

    private void SetAccount(MoodleAccount account)
    {
        MoodleUserId = account.UserId;
        MoodleUsername = Clamp(account.Username, UsernameMaxLength);
        MoodleFullName = Clamp(account.FullName, FullNameMaxLength);
    }

    private void SetToken(ProtectedToken token)
    {
        if (token.Nonce.Length != NonceBytes || token.Ciphertext.Length <= TagBytes || token.KeyVersion < 1)
        {
            throw new ArgumentException("Not an AES-GCM encrypted token.", nameof(token));
        }

        Ciphertext = token.Ciphertext;
        Nonce = token.Nonce;
        KeyVersion = token.KeyVersion;
        RefusedAt = null;
    }

    private static string Clamp(string? value, int max)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}

/// <summary>An encrypted token: <see cref="Ciphertext"/> (with the tag), its <see cref="Nonce"/>, and the version of the
/// key that encrypted it.</summary>
public sealed record ProtectedToken(byte[] Ciphertext, byte[] Nonce, int KeyVersion);

/// <summary>The Moodle account a token belongs to.</summary>
public sealed record MoodleAccount(long UserId, string Username, string FullName);
