using System.Security.Cryptography;
using System.Text;

namespace PeripheralMonitor.Server.Services;

/// <summary>
/// Authenticated AES-256-GCM encryption for RDP credentials stored in the database
/// (with backward-compatible decryption of legacy AES-256-CBC ciphertexts).
/// Key is derived via SHA-256 from GuacamoleSecret configured in IConfiguration / environment.
/// </summary>
public static class CredentialEncryption
{
    private const string V2Prefix = "v2:";
    private const int GcmNonceSize = 12;
    private const int GcmTagSize   = 16;

    private static string? _configuredSecret;

    public static void Configure(IConfiguration config, bool isProduction = false)
    {
        var secret = config["GuacamoleSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            secret = Environment.GetEnvironmentVariable("GuacamoleSecret");
        if (string.IsNullOrWhiteSpace(secret))
            secret = Environment.GetEnvironmentVariable("GUACAMOLE_SECRET");

        if (isProduction && (string.IsNullOrWhiteSpace(secret) ||
                             secret.Contains("CHANGE_TO", StringComparison.OrdinalIgnoreCase) ||
                             secret.Length < 16))
        {
            throw new InvalidOperationException("GuacamoleSecret must be configured to a strong secret (>= 16 chars) in Production.");
        }

        _configuredSecret = string.IsNullOrWhiteSpace(secret) ? null : secret;
    }

    private static byte[] GetKey()
    {
        var secret = _configuredSecret;
        if (string.IsNullOrWhiteSpace(secret))
            secret = Environment.GetEnvironmentVariable("GuacamoleSecret");
        if (string.IsNullOrWhiteSpace(secret))
            secret = Environment.GetEnvironmentVariable("GUACAMOLE_SECRET");
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("GuacamoleSecret is not configured.");

        return SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    }

    public static string Encrypt(string plainText)
    {
        var key   = GetKey();
        var plain = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(GcmNonceSize);
        var cipher = new byte[plain.Length];
        var tag    = new byte[GcmTagSize];

        using var gcm = new AesGcm(key, GcmTagSize);
        gcm.Encrypt(nonce, plain, cipher, tag);

        var combined = new byte[GcmNonceSize + GcmTagSize + cipher.Length];
        nonce.CopyTo(combined, 0);
        tag.CopyTo(combined, GcmNonceSize);
        cipher.CopyTo(combined, GcmNonceSize + GcmTagSize);

        return V2Prefix + Convert.ToBase64String(combined);
    }

    public static string Decrypt(string encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted))
            throw new CryptographicException("Encrypted payload is empty.");

        var key = GetKey();

        if (encrypted.StartsWith(V2Prefix, StringComparison.Ordinal))
        {
            var raw = Convert.FromBase64String(encrypted[V2Prefix.Length..]);
            if (raw.Length < GcmNonceSize + GcmTagSize)
                throw new CryptographicException("Encrypted payload is truncated.");

            var nonce  = raw.AsSpan(0, GcmNonceSize);
            var tag    = raw.AsSpan(GcmNonceSize, GcmTagSize);
            var cipher = raw.AsSpan(GcmNonceSize + GcmTagSize);
            var plain  = new byte[cipher.Length];

            using var gcm = new AesGcm(key, GcmTagSize);
            gcm.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }

        // Legacy AES-256-CBC format: [16-byte IV][ciphertext]
        var data = Convert.FromBase64String(encrypted);
        if (data.Length < 32)
            throw new CryptographicException("Legacy encrypted payload is invalid.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV  = data[..16];

        using var dec = aes.CreateDecryptor();
        var legacyPlain = dec.TransformFinalBlock(data, 16, data.Length - 16);
        return Encoding.UTF8.GetString(legacyPlain);
    }
}
