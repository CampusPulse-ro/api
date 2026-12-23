using System.Security.Cryptography;
using System.Text;

namespace CampusPulse.Domain.Users;

/// <summary>How a code check came out.</summary>
public enum CodeCheck
{
    Accepted,

    /// <summary>Wrong, expired or never sent: the attempt was counted (when there is a live code).</summary>
    Invalid,

    /// <summary>The code took its last attempt: ask for a new one.</summary>
    Burned,
}

/// <summary>
/// The one-time sign-in code of an email address: one live code per address (a new request replaces it), kept only as
/// a salted SHA-256, valid for <see cref="Lifetime"/> and <see cref="MaxAttempts"/> wrong tries. The row also remembers
/// when codes were sent in the last day, for the per-address limits (<see cref="SendRefusal"/>). Sends and wrong tries are counted
/// per network they came from (a mark the API makes of it, never its address), with a limit of the address's own on top: what one
/// network uses up, another still has. Not under
/// <c>users</c>: an address may have no account yet. Account deletion deletes its address's row.
/// </summary>
public sealed class EmailSignInCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxAttempts = 5;

    /// <summary>Wrong tries of one code from every network together: then it is gone for all.</summary>
    public const int MaxAttemptsInAll = 10;
    public const int CodeLength = 6;

    /// <summary>Codes one network may ask for an address: <see cref="ShortLimit"/> per <see cref="ShortWindow"/>,
    /// <see cref="DailyLimit"/> per <see cref="DailyWindow"/>; every network together, <see cref="DailyLimitInAll"/> a day.</summary>
    public static readonly TimeSpan ShortWindow = TimeSpan.FromMinutes(15);
    public const int ShortLimit = 3;
    public static readonly TimeSpan DailyWindow = TimeSpan.FromDays(1);
    public const int DailyLimit = 10;
    public const int DailyLimitInAll = 20;

    /// <summary>The longest network mark kept.</summary>
    public const int NetworkMaxLength = 16;

    private EmailSignInCode()
    {
    }

    public EmailSignInCode(string email) => Email = Emails.Normalize(email);

    public string Email { get; private set; } = "";

    /// <summary>SHA-256 of <see cref="Salt"/> + the code; null once used or burned.</summary>
    public byte[]? CodeHash { get; private set; }

    public byte[]? Salt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>Which network each of the <see cref="Attempts"/> came from.</summary>
    public List<string> AttemptNetworks { get; private set; } = [];

    /// <summary>When the current code was sent.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When codes were sent to this address in the last <see cref="DailyWindow"/>.</summary>
    public List<DateTimeOffset> Sends { get; private set; } = [];

    /// <summary>Which network asked for each of the <see cref="Sends"/>, in their order (the first ones may lack it: sent before it was
    /// kept).</summary>
    public List<string> SendNetworks { get; private set; } = [];

    /// <summary>A code as typed, without the spaces people put in it ("123 456").</summary>
    public static string Clean(string? code) => string.Concat((code ?? "").Where(c => !char.IsWhiteSpace(c)));

    /// <summary>A new random code of <see cref="CodeLength"/> digits.</summary>
    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>How long until the address may get another code asked for from <paramref name="network"/>, or null when it may
    /// now.</summary>
    public TimeSpan? SendRefusal(string network, DateTimeOffset now)
    {
        var all = RecentSends(now);
        var own = all.Where(s => s.Network == network).Select(s => s.At).ToList();
        TimeSpan? Wait(List<DateTimeOffset> sends, int limit, TimeSpan window) => sends.Count(s => now - s < window) >= limit
            ? sends[^limit] + window - now
            : null;
        return new[]
        {
            Wait(own, ShortLimit, ShortWindow), Wait(own, DailyLimit, DailyWindow), Wait([.. all.Select(s => s.At)], DailyLimitInAll, DailyWindow),
        }.Max();
    }

    private List<(DateTimeOffset At, string Network)> RecentSends(DateTimeOffset now)
    {
        var unmarked = Sends.Count - SendNetworks.Count;
        return [.. Sends.Select((at, i) => (At: at, Network: i < unmarked ? "" : SendNetworks[i - unmarked])).Where(s => now - s.At < DailyWindow).OrderBy(s => s.At)];
    }

    private void KeepSends(IReadOnlyList<(DateTimeOffset At, string Network)> sends) =>
        (Sends, SendNetworks) = ([.. sends.Select(s => s.At)], [.. sends.Select(s => s.Network)]);

    /// <summary>True when <paramref name="network"/> has used up its tries of the live code.</summary>
    private bool IsBurnedFor(string network) => AttemptNetworks.Count(n => n == network) >= MaxAttempts;

    /// <summary>The code an <see cref="Issue"/> replaced, to put back if the new one can't be sent.</summary>
    public sealed record Replaced(byte[]? CodeHash, byte[]? Salt, DateTimeOffset ExpiresAt, int Attempts, DateTimeOffset CreatedAt,
        List<string> AttemptNetworks);

    /// <summary>Replaces any live code with <paramref name="code"/>, valid from <paramref name="now"/>, and records the
    /// send, asked for from <paramref name="network"/>. Returns the code it replaced.</summary>
    public Replaced Issue(string code, string network, DateTimeOffset now)
    {
        var replaced = new Replaced(CodeHash, Salt, ExpiresAt, Attempts, CreatedAt, AttemptNetworks);
        now = Instants.Stored(now);
        Salt = RandomNumberGenerator.GetBytes(16);
        CodeHash = Hash(Salt, code);
        ExpiresAt = now + Lifetime;
        Attempts = 0;
        AttemptNetworks = [];
        CreatedAt = now;
        KeepSends([.. RecentSends(now), (now, network)]);
        return replaced;
    }

    /// <summary>Takes back the code issued at <paramref name="sentAt"/> and puts back the code it
    /// <paramref name="replaced"/>: a failed resend leaves the earlier email's code working. Its send is taken back too,
    /// since the email couldn't be delivered, unless <paramref name="delivered"/>: an email that went out (one of a pair
    /// whose other failed, #81) still counts against the address's limits, or failures elsewhere would let it be sent
    /// without end.</summary>
    public void Withdraw(DateTimeOffset sentAt, Replaced replaced, bool delivered = false)
    {
        sentAt = Instants.Stored(sentAt);
        (CodeHash, Salt, ExpiresAt, Attempts, CreatedAt, AttemptNetworks) =
            (replaced.CodeHash, replaced.Salt, replaced.ExpiresAt, replaced.Attempts, replaced.CreatedAt, replaced.AttemptNetworks);
        if (!delivered)
        {
            KeepSends([.. RecentSends(sentAt).Where(s => s.At != sentAt)]);
        }
    }

    /// <summary>True when the live code is the one issued at <paramref name="sentAt"/>.</summary>
    public bool IssuedAt(DateTimeOffset sentAt) => CodeHash is not null && CreatedAt == Instants.Stored(sentAt);

    /// <summary>True when <paramref name="code"/> is the live code, unexpired; changes nothing (no attempt counted, the code
    /// not used). For a change that needs several codes: each is used only when all of them are right.</summary>
    public bool Matches(string code, string network, DateTimeOffset now) => IsLive(now) && !IsBurnedFor(network) && CryptographicOperations.FixedTimeEquals(CodeHash!, Hash(Salt!, code));

    /// <summary>True while a code can still be accepted: one was sent, isn't used up or burned, and hasn't expired. When
    /// false, only a new code helps.</summary>
    public bool IsLive(DateTimeOffset now) => CodeHash is not null && Salt is not null && now < ExpiresAt;

    /// <summary>Checks <paramref name="code"/>, sent from <paramref name="network"/>: accepted once (the code is used up), counted when
    /// wrong, burned for the network at its last attempt, and for every one at the last of all.</summary>
    public CodeCheck Check(string code, string network, DateTimeOffset now)
    {
        if (CodeHash is null || Salt is null)
        {
            return Attempts >= MaxAttemptsInAll || IsBurnedFor(network) ? CodeCheck.Burned : CodeCheck.Invalid;
        }

        if (now >= ExpiresAt)
        {
            return CodeCheck.Invalid;
        }

        if (IsBurnedFor(network))
        {
            return CodeCheck.Burned; // the right code too: its tries are over
        }

        if (Matches(code, network, now))
        {
            CodeHash = null;
            Salt = null;
            return CodeCheck.Accepted;
        }

        Attempts++;
        AttemptNetworks = [.. AttemptNetworks, network];
        if (Attempts >= MaxAttemptsInAll)
        {
            CodeHash = null;
            Salt = null;
            return CodeCheck.Burned;
        }

        return IsBurnedFor(network) ? CodeCheck.Burned : CodeCheck.Invalid;
    }

    private static byte[] Hash(byte[] salt, string code) => SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(code)]);
}
