using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CampusPulse.Domain.CampusVirtual;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The keys Campus Virtual tokens are encrypted with (CampusPulse-ro/api#86), read once at startup from
/// <c>CampusVirtual:KeyFile</c>: one line per key, <c>&lt;version&gt;=&lt;base64 of 32 random bytes&gt;</c> (blank lines
/// and <c># comments</c> ignored). The highest version encrypts; every version listed decrypts. Rotating is adding a
/// line with the next version and restarting: rows move to the new key as they are used, and an old line can go once no
/// row uses it (tokens die within 12 weeks anyway). Losing the file only means every student connects again.
/// <para>On the Pi the file is a systemd credential (<c>LoadCredential=</c>), readable by the service's user only, and
/// is in no backup (deploy/pi/README.md).</para>
/// </summary>
public sealed class CampusVirtualKeyRing
{
    public const int KeyBytes = 32;

    private readonly Dictionary<int, byte[]> _keys;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<int, byte[]>> _derived = new(StringComparer.Ordinal);

    private CampusVirtualKeyRing(Dictionary<int, byte[]> keys)
    {
        _keys = keys;
        CurrentVersion = keys.Keys.Max();
    }

    /// <summary>The version new encryptions use: the highest in the file.</summary>
    public int CurrentVersion { get; }

    public IReadOnlyCollection<int> Versions => _keys.Keys;

    /// <summary>One key, version 1: Development without a key file, and tests.</summary>
    public static CampusVirtualKeyRing Ephemeral() => new(new Dictionary<int, byte[]> { [1] = RandomNumberGenerator.GetBytes(KeyBytes) });

    /// <summary>Reads a key file; anything wrong with it fails (the start), naming the line but never a key.</summary>
    public static CampusVirtualKeyRing Load(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"CampusVirtual__KeyFile ({path}) can't be read: {e.GetType().Name}.", e);
        }

        return Parse(lines, path);
    }

    public static CampusVirtualKeyRing Parse(IReadOnlyList<string> lines, string source)
    {
        var keys = new Dictionary<int, byte[]>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            byte[]? key = null;
            if (equals <= 0
                || !int.TryParse(line[..equals].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version < 1
                || !TryBase64(line[(equals + 1)..].Trim(), out key) || key.Length != KeyBytes)
            {
                throw new InvalidOperationException($"{source}, line {i + 1}: not \"<version>=<base64 of {KeyBytes} random bytes>\" "
                    + "(make one with: printf '1=%s\\n' \"$(openssl rand -base64 32)\").");
            }

            if (!keys.TryAdd(version, key!))
            {
                throw new InvalidOperationException($"{source}, line {i + 1}: version {version} is listed twice.");
            }
        }

        if (keys.Count == 0)
        {
            throw new InvalidOperationException($"{source} has no key.");
        }

        return new CampusVirtualKeyRing(keys);
    }

    private static bool TryBase64(string text, out byte[] bytes)
    {
        bytes = new byte[KeyBytes + 3];
        if (Convert.TryFromBase64String(text, bytes, out var written))
        {
            bytes = bytes[..written];
            return true;
        }

        bytes = [];
        return false;
    }

    /// <summary>Encrypts a student's token under the current key: AES-256-GCM, a random 96-bit nonce, and the account id
    /// as associated data.</summary>
    public ProtectedToken Protect(Guid userId, string token)
    {
        var plain = Encoding.UTF8.GetBytes(token);
        var nonce = RandomNumberGenerator.GetBytes(CampusVirtualConnection.NonceBytes);
        var output = new byte[plain.Length + CampusVirtualConnection.TagBytes];
        using var aes = new AesGcm(_keys[CurrentVersion], CampusVirtualConnection.TagBytes);
        aes.Encrypt(nonce, plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length), AssociatedData(userId));
        return new ProtectedToken(output, nonce, CurrentVersion);
    }

    /// <summary>The token, or null when it can't be decrypted here: its key version isn't in the file any more, or it
    /// was encrypted for another account (or altered).</summary>
    public string? Unprotect(Guid userId, ProtectedToken token)
    {
        if (!_keys.TryGetValue(token.KeyVersion, out var key)
            || token.Nonce.Length != CampusVirtualConnection.NonceBytes || token.Ciphertext.Length <= CampusVirtualConnection.TagBytes)
        {
            return null;
        }

        var length = token.Ciphertext.Length - CampusVirtualConnection.TagBytes;
        var plain = new byte[length];
        try
        {
            using var aes = new AesGcm(key, CampusVirtualConnection.TagBytes);
            aes.Decrypt(token.Nonce, token.Ciphertext.AsSpan(0, length), token.Ciphertext.AsSpan(length), plain, AssociatedData(userId));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>A key of its own for <paramref name="purpose"/> from each key in the file (HKDF-SHA256, the purpose as
    /// <c>info</c>), by version: what one purpose signs tells nothing about another's keys or the tokens'.</summary>
    public IReadOnlyDictionary<int, byte[]> DeriveKeys(string purpose)
    {
        var info = Encoding.UTF8.GetBytes("CampusPulse " + purpose);
        return _keys.ToDictionary(k => k.Key, k => HKDF.DeriveKey(HashAlgorithmName.SHA256, k.Value, KeyBytes, salt: [], info));
    }

    /// <summary>Encrypts a secret that isn't a token (a quiz password) under <paramref name="purpose"/>'s own key
    /// (<see cref="DeriveKeys"/> of the current version), AES-256-GCM with a random nonce and
    /// <paramref name="associatedData"/> (what the secret belongs to: it decrypts nowhere else).</summary>
    public ProtectedToken Seal(string purpose, string associatedData, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var nonce = RandomNumberGenerator.GetBytes(CampusVirtualConnection.NonceBytes);
        var output = new byte[plain.Length + CampusVirtualConnection.TagBytes];
        using var aes = new AesGcm(Derived(purpose)[CurrentVersion], CampusVirtualConnection.TagBytes);
        aes.Encrypt(nonce, plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length), Encoding.UTF8.GetBytes(associatedData));
        return new ProtectedToken(output, nonce, CurrentVersion);
    }

    /// <summary>A secret <see cref="Seal"/> encrypted, or null when it can't be decrypted here (its key version left the file,
    /// another purpose or owner, or altered).</summary>
    public string? Open(string purpose, string associatedData, ProtectedToken sealedSecret)
    {
        if (!Derived(purpose).TryGetValue(sealedSecret.KeyVersion, out var key) || sealedSecret.Nonce.Length != CampusVirtualConnection.NonceBytes
            || sealedSecret.Ciphertext.Length < CampusVirtualConnection.TagBytes)
        {
            return null;
        }

        var length = sealedSecret.Ciphertext.Length - CampusVirtualConnection.TagBytes;
        var plain = new byte[length];
        try
        {
            using var aes = new AesGcm(key, CampusVirtualConnection.TagBytes);
            aes.Decrypt(sealedSecret.Nonce, sealedSecret.Ciphertext.AsSpan(0, length), sealedSecret.Ciphertext.AsSpan(length), plain,
                Encoding.UTF8.GetBytes(associatedData));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return Encoding.UTF8.GetString(plain);
    }

    private IReadOnlyDictionary<int, byte[]> Derived(string purpose) => _derived.GetOrAdd(purpose, DeriveKeys);

    /// <summary>The account id as text (<c>D</c> format), UTF-8: the same in any language that reads these rows.</summary>
    private static byte[] AssociatedData(Guid userId) => Encoding.UTF8.GetBytes(userId.ToString("D"));
}
