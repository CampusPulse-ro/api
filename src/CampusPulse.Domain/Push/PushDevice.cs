using System.Text.RegularExpressions;
using CampusPulse.Domain.Users;

namespace CampusPulse.Domain.Push;

/// <summary>Which push service a device token belongs to. Expo hides the difference when sending;
/// it's kept for statistics and for a later switch to sending through FCM/APNs directly.</summary>
public enum PushPlatform
{
    Android,
    Ios,
}

/// <summary>
/// A phone that receives the student's notifications, identified by its Expo push token. A token
/// belongs to one install of the app, so it is unique across students: when another student signs
/// in on the same phone and registers it, the device moves to them.
/// </summary>
public sealed partial class PushDevice
{
    /// <summary>Expo tokens are about 40 characters; the limit only keeps junk out of the column.</summary>
    public const int TokenMaxLength = 200;

    /// <summary>A student's devices beyond this many drop the least recently registered.</summary>
    public const int MaxPerUser = 10;

    private PushDevice()
    {
    }

    public PushDevice(Guid userId, string token, PushPlatform platform, DateTimeOffset now, IEnumerable<string?>? channels = null,
        Guid? sessionId = null, AppLanguage? language = null)
    {
        if (!IsExpoToken(token))
        {
            throw new ArgumentException("Not an Expo push token.", nameof(token));
        }

        Id = Guid.CreateVersion7(now);
        UserId = userId;
        Token = token;
        Platform = platform;
        Channels = PushChannels.Known(channels);
        SessionId = sessionId;
        Language = language;
        CreatedAt = now;
        LastRegisteredAt = now;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public string Token { get; private set; } = "";

    public PushPlatform Platform { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset LastRegisteredAt { get; private set; }

    /// <summary>The sign-in that registered it (a refresh token's <c>FamilyId</c>), as of its last registration: the device goes
    /// when that session ends. Null when the caller's token didn't say (an app from before).</summary>
    public Guid? SessionId { get; private set; }

    /// <summary>The app's language, as of its last registration: pushes to this phone come in it. Null when it didn't say (an app from
    /// before): the student's (<see cref="User.Language"/>).</summary>
    public AppLanguage? Language { get; private set; }

    /// <summary>The notification channels the app said it created (<see cref="PushChannels"/>), as of its last registration:
    /// none for an app from before they existed. A push names one only when it is here.</summary>
    public List<string> Channels { get; private set; } = [];

    /// <summary><paramref name="channel"/> for a push to this device, or null when its app didn't make it (Android shows
    /// nothing on a channel that isn't there).</summary>
    public string? ChannelFor(string channel) => Channels.Contains(channel) ? channel : null;

    /// <summary>The app registered this token again, possibly for another student (who signed in on
    /// this phone): it belongs to <paramref name="userId"/> from now on. <paramref name="channels"/> replaces
    /// what it listed before.</summary>
    public void Register(Guid userId, PushPlatform platform, DateTimeOffset now, IEnumerable<string?>? channels = null, Guid? sessionId = null,
        AppLanguage? language = null)
    {
        UserId = userId;
        Platform = platform;
        Channels = PushChannels.Known(channels);
        SessionId = sessionId;
        Language = language;
        LastRegisteredAt = now;
    }

    /// <summary><c>ExponentPushToken[…]</c> or <c>ExpoPushToken[…]</c>, letters, digits, <c>_</c> and
    /// <c>-</c> inside. Anchored with <c>\z</c>, not <c>$</c>, which would also accept a trailing newline.</summary>
    public static bool IsExpoToken(string? token) =>
        token is { Length: > 0 and <= TokenMaxLength } && ExpoTokenPattern().IsMatch(token);

    [GeneratedRegex(@"^Expo(nent)?PushToken\[[A-Za-z0-9_-]+\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExpoTokenPattern();
}
