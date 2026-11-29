using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AiStudioProxy.Services;

/// <summary>
/// App-level secret protection. On Windows this is DPAPI (current user scope);
/// elsewhere it degrades to AES-GCM with a derived key.
/// </summary>
public sealed class SecureStorageService
{
    private const byte AesGcmVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public string ProtectToBase64(string plaintext, string? entropy = null)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        return Convert.ToBase64String(Protect(data, entropy));
    }

    public string UnprotectFromBase64(string base64, string? entropy = null)
    {
        var data = Unprotect(Convert.FromBase64String(base64), entropy);
        return Encoding.UTF8.GetString(data);
    }

    public byte[] Protect(byte[] plainData, string? optionalEntropy = null)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var entropy = optionalEntropy is not null
                ? Encoding.UTF8.GetBytes(optionalEntropy)
                : Array.Empty<byte>();
            return ProtectedData.Protect(plainData, entropy, DataProtectionScope.CurrentUser);
        }

        var key = DeriveKey(optionalEntropy);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var ciphertext = new byte[plainData.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainData, ciphertext, tag);

        var result = new byte[1 + NonceSize + TagSize + ciphertext.Length];
        result[0] = AesGcmVersion;
        Buffer.BlockCopy(nonce, 0, result, 1, NonceSize);
        Buffer.BlockCopy(tag, 0, result, 1 + NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, result, 1 + NonceSize + TagSize, ciphertext.Length);
        return result;
    }

    public byte[] Unprotect(byte[] protectedData, string? optionalEntropy = null)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var entropy = optionalEntropy is not null
                ? Encoding.UTF8.GetBytes(optionalEntropy)
                : Array.Empty<byte>();
            return ProtectedData.Unprotect(protectedData, entropy, DataProtectionScope.CurrentUser);
        }

        if (protectedData.Length < 1 + NonceSize + TagSize || protectedData[0] != AesGcmVersion)
            throw new CryptographicException("Unsupported protected payload format.");

        var nonce = new byte[NonceSize];
        var tag = new byte[TagSize];
        var ciphertext = new byte[protectedData.Length - 1 - NonceSize - TagSize];
        Buffer.BlockCopy(protectedData, 1, nonce, 0, NonceSize);
        Buffer.BlockCopy(protectedData, 1 + NonceSize, tag, 0, TagSize);
        Buffer.BlockCopy(protectedData, 1 + NonceSize + TagSize, ciphertext, 0, ciphertext.Length);

        var key = DeriveKey(optionalEntropy);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    private static byte[] DeriveKey(string? entropy)
    {
        if (string.IsNullOrEmpty(entropy))
            throw new CryptographicException("An entropy value is required outside Windows.");

        return SHA256.HashData(Encoding.UTF8.GetBytes(entropy));
    }
}
