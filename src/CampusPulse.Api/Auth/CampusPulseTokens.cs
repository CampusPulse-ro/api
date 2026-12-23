using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CampusPulse.Api.Auth;

/// <summary>
/// The API's own access tokens: JWTs it signs with <c>Auth:SigningKey</c> (HS256, at least 32 bytes, base64), issuer
/// <see cref="Issuer"/>, audience <see cref="Audience"/>, <c>sub</c> = the account id, <c>amr</c> = how the student
/// signed in, <see cref="RefreshTokenClaim"/> = the refresh token it came with (its stored hash), valid
/// <see cref="AccessTokenLifetime"/>. Stateless to check: the refresh token (stored, revocable) is what
/// keeps a session. Without a key (and outside Development) no token is issued or accepted, and sign-in answers 503.
/// </summary>
public sealed class CampusPulseTokens(SymmetricSecurityKey? key, TimeProvider time)
{
    public const string Scheme = "CampusPulse";
    public const string Issuer = "campuspulse";
    public const string Audience = "campuspulse-api";

    /// <summary>The stored hash of the refresh token handed out with this access token: using one says the client got the
    /// other (<see cref="SessionReceipts"/>).</summary>
    public const string RefreshTokenClaim = "rth";
    public const int MinimumKeyBytes = 32;
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);

    public bool IsConfigured => key is not null;

    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>A mark of a client's network (<paramref name="address"/>) to count by, which says nothing of the address without the
    /// signing key: 16 hex digits of an HMAC under a key derived from it (no key: one of this process's).</summary>
    public string NetworkMark(string address) => Convert.ToHexStringLower(HMACSHA256.HashData(
        key is null ? ProcessKey : HMACSHA256.HashData(key.Key, "campuspulse network mark v1"u8), System.Text.Encoding.UTF8.GetBytes(address)).AsSpan(0, 8));

    /// <summary>The refresh token that replaces <paramref name="presented"/>: an HMAC of it under a key derived from the
    /// signing key, so it is unguessable without the server's key yet the same every time. A retry of a refresh whose
    /// answer got lost therefore gets the very token that answer held: one live token per family, whichever answer the
    /// client ends up keeping.</summary>
    public string NextRefreshToken(string presented)
    {
        if (key is null)
        {
            throw new InvalidOperationException("Auth__SigningKey is not set: no refresh token can be issued.");
        }

        var rotationKey = HMACSHA256.HashData(key.Key, "campuspulse refresh-token rotation v1"u8);
        var next = HMACSHA256.HashData(rotationKey, System.Text.Encoding.UTF8.GetBytes(presented));
        return Convert.ToBase64String(next).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>A new access token for <paramref name="userId"/>, signed in by <paramref name="method"/>, handed out with the
    /// refresh token stored as <paramref name="refreshTokenHash"/>.</summary>
    public (string Token, DateTimeOffset ExpiresAt) Issue(Guid userId, string method, string refreshTokenHash)
    {
        if (key is null)
        {
            throw new InvalidOperationException("Auth__SigningKey is not set: no access token can be issued.");
        }

        var now = time.GetUtcNow();
        var expires = now + AccessTokenLifetime;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = userId.ToString(), ["amr"] = new[] { method }, [RefreshTokenClaim] = refreshTokenHash },
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }

    /// <summary>How the <see cref="Scheme"/> bearer checks a token: this issuer, audience and key, HS256 only, not
    /// expired (a minute of skew).</summary>
    public static TokenValidationParameters ValidationParameters(SecurityKey key) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = Issuer,
        ValidateAudience = true,
        ValidAudience = Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = key,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromMinutes(1),
        NameClaimType = "sub",
    };

    /// <summary>The account id of a principal signed in with one of our tokens; null for a UPT Entra token.</summary>
    public static Guid? UserIdOf(ClaimsPrincipal principal) =>
        principal.FindFirst("iss")?.Value == Issuer && Guid.TryParse(principal.FindFirst("sub")?.Value, out var id) ? id : null;

    /// <summary>The hash of the refresh token a principal's access token came with; null for a UPT Entra token, or one of ours
    /// issued before it said so.</summary>
    public static string? RefreshTokenOf(ClaimsPrincipal principal) =>
        principal.FindFirst("iss")?.Value == Issuer && principal.FindFirst(RefreshTokenClaim)?.Value is { Length: 64 } hash ? hash : null;

    /// <summary>The key from <c>Auth:SigningKey</c>. Unset: in Development a random one for this process (tokens die
    /// with it; <paramref name="ephemeral"/>), else null. Set but not base64 of at least 32 bytes: the start fails.</summary>
    public static SymmetricSecurityKey? KeyFrom(IConfiguration configuration, IHostEnvironment environment, out bool ephemeral)
    {
        ephemeral = false;
        var text = configuration["Auth:SigningKey"];
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!environment.IsDevelopment())
            {
                return null;
            }

            ephemeral = true;
            return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(MinimumKeyBytes));
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Auth__SigningKey must be base64.");
        }

        return bytes.Length >= MinimumKeyBytes
            ? new SymmetricSecurityKey(bytes)
            : throw new InvalidOperationException($"Auth__SigningKey must be at least {MinimumKeyBytes} bytes (base64 of `openssl rand 32`).");
    }
}
