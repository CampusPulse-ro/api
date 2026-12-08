using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A link to one Campus Virtual file that works without a bearer until <see cref="ExpiresAt"/>.
/// <see cref="Url"/> is relative to the API's base URL; add <c>&amp;download=true</c> for an attachment.</summary>
public sealed record CampusVirtualFileLink(Guid FileId, string Url, DateTimeOffset ExpiresAt);

/// <summary>The files to link: ids from the student's own listings, at most <see cref="CampusVirtualFileLinks.MaxBatch"/>.</summary>
public sealed record CampusVirtualFileLinksRequest(IReadOnlyList<Guid> FileIds);

/// <summary>A link for each requested file the student has; an id they weren't given is left out.</summary>
public sealed record CampusVirtualFileLinkList(IReadOnlyList<CampusVirtualFileLink> Links);

/// <summary>What a link's signature and expiry say.</summary>
public enum CampusVirtualLinkCheck
{
    Valid,
    Expired,
    Invalid,
}

/// <summary>
/// Short-lived file links (CampusPulse-ro/api#86): <c>/campus-virtual/files/{fileId}?user=&amp;exp=&amp;sig=</c>, and for an
/// office file's PDF preview <c>/campus-virtual/files/{fileId}/preview?…</c> (the same signature: both show the same file), which work
/// without a bearer until <c>exp</c>, so a page can use a file where it can't attach a token (<c>&lt;img&gt;</c>,
/// <c>&lt;video&gt;</c> with seeking, a download link, pdf.js). <c>sig</c> is an HMAC-SHA256 over the account id
/// (<c>user</c>), the file id and <c>exp</c> (Unix seconds), base64url, with a key derived from the Campus Virtual key file
/// (so it needs no secret of its own and rotates with it: links signed with an older key verify while that key is in the
/// file). Checked in constant time. Only ever made for a file the student's own listings named, and the file is served as
/// the bearer route serves it, with the same student's connection.
/// <para>The account id is in the link so the signature can be checked without the database: before anything else, and
/// by the rate limiter, which counts a link's requests as its student's (<see cref="SignedUserOf"/>).</para>
/// </summary>
public sealed class CampusVirtualFileLinks
{
    public const int MaxBatch = 100;

    public const string PathPrefix = "/campus-virtual/files";

    private const string Purpose = "campus-virtual file links v1";
    private static readonly object SignedUserItem = new();
    private const int MacBytes = 32;

    private readonly IReadOnlyDictionary<int, byte[]>? _keys;
    private readonly int _current;
    private readonly long _lifetimeSeconds;
    private readonly TimeProvider _time;

    public CampusVirtualFileLinks(CampusVirtualConfiguration configuration, IOptions<CampusVirtualOptions> options, TimeProvider time)
    {
        _keys = configuration.Keys?.DeriveKeys(Purpose);
        _current = configuration.Keys?.CurrentVersion ?? 0;
        _lifetimeSeconds = options.Value.FileLinkMinutes * 60L;
        _time = time;
    }

    public const string PreviewSuffix = "/preview";

    public static string PathOf(Guid fileId) => $"{PathPrefix}/{fileId}";

    /// <summary>A link for the student's file (<paramref name="preview"/>: its PDF preview), signed with the current key. Only
    /// when Campus Virtual is configured.</summary>
    public CampusVirtualFileLink Create(Guid userId, Guid fileId, bool preview = false)
    {
        var keys = _keys ?? throw new InvalidOperationException("Campus Virtual has no key here.");
        var exp = _time.GetUtcNow().ToUnixTimeSeconds() + _lifetimeSeconds;
        var sig = Base64Url.EncodeToString(Mac(keys[_current], userId, fileId, exp));
        return new CampusVirtualFileLink(fileId,
            $"{PathOf(fileId)}{(preview ? PreviewSuffix : "")}?user={userId:D}&exp={exp.ToString(CultureInfo.InvariantCulture)}&sig={sig}",
            DateTimeOffset.FromUnixTimeSeconds(exp));
    }

    /// <summary>Whether <paramref name="sig"/> is this server's signature of the student's file and <paramref name="exp"/>,
    /// and if so whether it is still valid. A signature is checked before the expiry, so an altered <c>exp</c> is
    /// <see cref="CampusVirtualLinkCheck.Invalid"/>, never "expired".</summary>
    public CampusVirtualLinkCheck Check(Guid userId, Guid fileId, long exp, string? sig)
    {
        if (_keys is null || sig is null || !Base64Url.IsValid(sig, out var length) || length != MacBytes)
        {
            return CampusVirtualLinkCheck.Invalid;
        }

        var given = Base64Url.DecodeFromChars(sig);
        var valid = false;
        foreach (var key in _keys.Values)
        {
            valid |= CryptographicOperations.FixedTimeEquals(Mac(key, userId, fileId, exp), given);
        }

        return !valid ? CampusVirtualLinkCheck.Invalid
            : _time.GetUtcNow().ToUnixTimeSeconds() >= exp ? CampusVirtualLinkCheck.Expired
            : CampusVirtualLinkCheck.Valid;
    }

    /// <summary>Reads a link's <c>user</c>, <c>exp</c> and <c>sig</c> and checks them: <see cref="CampusVirtualLinkCheck.Invalid"/>
    /// for any of them missing or malformed.</summary>
    public CampusVirtualLinkCheck Check(Guid fileId, string? user, string? exp, string? sig, out Guid userId) =>
        Guid.TryParseExact(user, "D", out userId)
        && long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiry)
            ? Check(userId, fileId, expiry, sig)
            : CampusVirtualLinkCheck.Invalid;

    /// <summary>The student a request to a file link counts as: its <c>user</c> when the signature is valid (expired or
    /// not), else null (not a link's request, or one whose signature fails). Worked out once per request.</summary>
    public static Guid? SignedUserOf(HttpContext context)
    {
        if (context.Items.TryGetValue(SignedUserItem, out var known))
        {
            return (Guid?)known;
        }

        Guid? user = null;
        if (context.Request.Path.StartsWithSegments(PathPrefix, StringComparison.Ordinal, out var rest)
            && rest.Value is { Length: > 1 } id && Guid.TryParse(FileIdOf(id.AsSpan(1)), out var fileId)
            && context.RequestServices.GetService<CampusVirtualFileLinks>() is { } links)
        {
            var query = context.Request.Query;
            if (links.Check(fileId, query["user"], query["exp"], query["sig"], out var userId) != CampusVirtualLinkCheck.Invalid)
            {
                user = userId;
            }
        }

        context.Items[SignedUserItem] = user;
        return user;
    }

    /// <summary>The file id of a link's path after the prefix: <c>{fileId}</c> or <c>{fileId}/preview</c>.</summary>
    private static ReadOnlySpan<char> FileIdOf(ReadOnlySpan<char> path) =>
        path.EndsWith(PreviewSuffix, StringComparison.Ordinal) ? path[..^PreviewSuffix.Length] : path;

    private static byte[] Mac(byte[] key, Guid userId, Guid fileId, long exp) => HMACSHA256.HashData(key,
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{userId:D}\n{fileId:D}\n{exp}")));
}
