using System.Text;
using System.Text.RegularExpressions;
using CampusPulse.Domain.Users;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Reading what a client posts to <c>PUT /me/campus-virtual</c>, and whose Campus Virtual account it is.</summary>
public static partial class CampusVirtualToken
{
    /// <summary>
    /// The web service token in <paramref name="input"/>: the bare token (32 lowercase hex characters, as Moodle makes
    /// them), or the payload of Moodle's launch redirect (<c>&lt;scheme&gt;://token=&lt;payload&gt;</c>, the whole redirect
    /// or only the payload): base64, standard or URL-safe, of <c>siteid:::token[:::privatetoken]</c>. The private token is dropped there and then: it turns the token
    /// into a browser session, and the API never needs it. The site id can only be checked with the launch's passport,
    /// which the client keeps: the client checks it. Null when it is neither.
    /// </summary>
    public static string? Parse(string? input)
    {
        var text = input?.Trim() ?? "";
        // The whole redirect is fine too: what follows "token=", percent-decoded.
        var marker = text.IndexOf("token=", StringComparison.Ordinal);
        if (marker >= 0)
        {
            text = Uri.UnescapeDataString(text[(marker + "token=".Length)..]).TrimEnd('/');
        }

        if (Hex32().IsMatch(text))
        {
            return text;
        }

        if (text.Length is 0 or > 512 || Base64(text) is not { } decoded)
        {
            return null;
        }

        var parts = decoded.Split(":::");
        return parts.Length is 2 or 3 && Hex32().IsMatch(parts[0]) && Hex32().IsMatch(parts[1]) ? parts[1] : null;
    }

    private static string? Base64(string text)
    {
        var standard = text.Replace('-', '+').Replace('_', '/').TrimEnd('=');
        standard = standard.PadRight(standard.Length + ((4 - (standard.Length % 4)) % 4), '=');
        var bytes = new byte[standard.Length];
        return Convert.TryFromBase64String(standard, bytes, out var written) ? Encoding.Latin1.GetString(bytes, 0, written) : null;
    }

    /// <summary>
    /// Whether the Moodle account is the UPT account whose address is <paramref name="uptEmail"/> (the account's linked UPT
    /// identity). Exactly by email when Moodle gives the account's email (<paramref name="moodleEmail"/>, its own record:
    /// on cv.upt.ro the UPT address, measured 2026-12-07), compared case-insensitively. Only when it gives none, by
    /// username: Campus Virtual's username for a student is their UPT address's local part (the account of
    /// <c>first.last@student.upt.ro</c> is <c>first.last</c>), or the whole address; then only a UPT address
    /// (<c>upt.ro</c> or a subdomain) counts, the addresses UPT itself runs.
    /// </summary>
    public static bool IsUptAccount(string moodleUsername, string? moodleEmail, string? uptEmail)
    {
        if (uptEmail is null)
        {
            return false;
        }

        var email = Emails.Normalize(uptEmail);
        if (!string.IsNullOrWhiteSpace(moodleEmail))
        {
            return Emails.Normalize(moodleEmail) == email;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || !Emails.IsUpt(email))
        {
            return false;
        }

        var username = moodleUsername.Trim().ToLowerInvariant();
        return username.Length > 0 && (username == email || username == email[..at]);
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Hex32();
}
