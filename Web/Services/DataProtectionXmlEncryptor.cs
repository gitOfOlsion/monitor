using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace PeripheralMonitor.Web.Services;

/// <summary>
/// Encrypts ASP.NET Core Data Protection XML keys at rest using AES-256-GCM
/// derived from the configured InternalApiKey (no external certificate needed).
/// </summary>
public sealed class AesGcmXmlEncryptor : IXmlEncryptor
{
    private readonly byte[] _key;

    public AesGcmXmlEncryptor(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("DataProtection encryption secret is required.");
        _key = DeriveKey(secret);
    }

    internal static byte[] DeriveKey(string secret) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("pm-dp-xml-v1:" + secret));

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plain  = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var nonce  = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag    = new byte[16];

        using var gcm = new AesGcm(_key, 16);
        gcm.Encrypt(nonce, plain, cipher, tag);

        var combined = new byte[nonce.Length + tag.Length + cipher.Length];
        nonce.CopyTo(combined, 0);
        tag.CopyTo(combined, nonce.Length);
        cipher.CopyTo(combined, nonce.Length + tag.Length);

        var el = new XElement("encryptedKey",
            new XElement("value", Convert.ToBase64String(combined)));
        return new EncryptedXmlInfo(el, typeof(AesGcmXmlDecryptor));
    }
}

public sealed class AesGcmXmlDecryptor : IXmlDecryptor
{
    private readonly byte[] _key;

    public AesGcmXmlDecryptor(IServiceProvider services)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var secret = config["InternalApiKey"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("InternalApiKey is required for DataProtection key decryption.");
        _key = AesGcmXmlEncryptor.DeriveKey(secret);
    }

    public XElement Decrypt(XElement encryptedElement)
    {
        var b64 = encryptedElement.Element("value")?.Value
            ?? throw new CryptographicException("Missing encrypted key value.");
        var raw = Convert.FromBase64String(b64);
        if (raw.Length < 28)
            throw new CryptographicException("Encrypted key payload is truncated.");

        var nonce  = raw.AsSpan(0, 12);
        var tag    = raw.AsSpan(12, 16);
        var cipher = raw.AsSpan(28);
        var plain  = new byte[cipher.Length];

        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(nonce, cipher, tag, plain);
        return XElement.Parse(Encoding.UTF8.GetString(plain));
    }
}
