using System.Security.Cryptography;
using System.Text;
using Mcop.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Mcop.Infrastructure;

public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly byte[] key;

    public AesGcmSecretProtector(IConfiguration configuration, IHostEnvironment environment)
    {
        var keyFile = configuration["MCOP_DATA_PROTECTION_KEY_FILE"];
        if (!string.IsNullOrWhiteSpace(keyFile))
        {
            var fullPath = Path.GetFullPath(keyFile);
            if (!File.Exists(fullPath))
            {
                throw new InvalidOperationException("MCOP_DATA_PROTECTION_KEY_FILE verwijst niet naar een bestaand bestand.");
            }

            key = DecodeKey(File.ReadAllText(fullPath).Trim());
        }
        else
        {
            var profile = configuration["MCOP_PROFILE"] ?? "live";
            if (!environment.IsDevelopment()
                && environment.EnvironmentName != "Testing"
                && !string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "MCOP_DATA_PROTECTION_KEY_FILE is vereist buiten Development, Testing en mockmode.");
            }

            key = RandomNumberGenerator.GetBytes(32);
        }

        var digest = Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant();
        CurrentKeyId = $"aesgcm-{digest[..16]}";
    }

    public string CurrentKeyId { get; }

    public byte[] Protect(string purpose, ReadOnlySpan<byte> plaintext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(purpose));

        var result = new byte[1 + NonceLength + TagLength + ciphertext.Length];
        result[0] = 1;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + NonceLength);
        ciphertext.CopyTo(result, 1 + NonceLength + TagLength);
        return result;
    }

    public byte[] Unprotect(
        string purpose,
        ReadOnlySpan<byte> protectedPayload,
        string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (!string.Equals(keyId, CurrentKeyId, StringComparison.Ordinal)
            || protectedPayload.Length < 1 + NonceLength + TagLength
            || protectedPayload[0] != 1)
        {
            throw new CryptographicException("Protected payload key or format is not available.");
        }

        var nonce = protectedPayload.Slice(1, NonceLength);
        var tag = protectedPayload.Slice(1 + NonceLength, TagLength);
        var ciphertext = protectedPayload[(1 + NonceLength + TagLength)..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData(purpose));
        return plaintext;
    }

    private byte[] AssociatedData(string purpose) =>
        Encoding.UTF8.GetBytes($"mcop:v1:{CurrentKeyId}:{purpose}");

    private static byte[] DecodeKey(string encoded)
    {
        byte[] value;
        try
        {
            value = encoded.Length == 64 && encoded.All(Uri.IsHexDigit)
                ? Convert.FromHexString(encoded)
                : Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "De data-protection key moet exact 32 bytes als hex of base64 bevatten.",
                exception);
        }

        if (value.Length != 32)
        {
            throw new InvalidOperationException(
                "De data-protection key moet exact 32 bytes als hex of base64 bevatten.");
        }

        return value;
    }
}
