using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Options;

namespace FaceVerify.Core.Security;

public sealed record GeneratedApiKey(string Key, string Prefix, byte[] Hash);

/// <summary>
/// API keys are high-entropy random secrets, so a fast keyed hash is appropriate.
/// Only the HMAC and a public lookup prefix are stored; the secret is never persisted.
/// Format: <c>fv_&lt;16 hex prefix&gt;_&lt;43 char base64 secret&gt;</c>.
/// Standard base64 (not base64url) is used deliberately: base64url can contain '_',
/// which would collide with the field separator.
/// </summary>
public sealed class ApiKeyTool
{
    private readonly byte[] _pepper;

    public ApiKeyTool(byte[] pepper)
    {
        if (pepper.Length < 32)
        {
            throw new ArgumentException("API key pepper must be at least 32 bytes.", nameof(pepper));
        }

        _pepper = pepper;
    }

    public static ApiKeyTool FromOptions(SecurityOptions options)
    {
        var bytes = DecodeSecretOrThrow(options.ApiKeyPepperBase64, "Security:ApiKeyPepperBase64");
        return new ApiKeyTool(bytes);
    }

    public GeneratedApiKey Generate()
    {
        Span<byte> prefixBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(prefixBytes);
        var prefix = Convert.ToHexStringLower(prefixBytes);

        Span<byte> secretBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(secretBytes);
        var secret = Convert.ToBase64String(secretBytes).TrimEnd('=');

        var key = $"fv_{prefix}_{secret}";
        return new GeneratedApiKey(key, prefix, HashSecret(secret));
    }

    public byte[] HashSecret(string secret)
    {
        var secretBytes = Encoding.ASCII.GetBytes(secret);
        try
        {
            return HMACSHA256.HashData(_pepper, secretBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public static bool TryParse(string? presentedKey, out string prefix, out string secret)
    {
        prefix = string.Empty;
        secret = string.Empty;

        if (string.IsNullOrWhiteSpace(presentedKey) || presentedKey.Length > 128)
        {
            return false;
        }

        var parts = presentedKey.Split('_');
        if (parts.Length != 3 || parts[0] != "fv")
        {
            return false;
        }

        if (parts[1].Length != 16 || parts[2].Length != 43)
        {
            return false;
        }

        foreach (var c in parts[1])
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        prefix = parts[1];
        secret = parts[2];
        return true;
    }

    public static bool VerifyHash(byte[] expected, ReadOnlySpan<byte> actual)
        => CryptographicOperations.FixedTimeEquals(expected, actual);

    private static byte[] DecodeSecretOrThrow(string base64, string settingName)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new InvalidOperationException($"{settingName} is required.");
        }

        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length < 32)
            {
                throw new InvalidOperationException($"{settingName} must decode to at least 32 bytes.");
            }

            return bytes;
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"{settingName} is not valid base64.", ex);
        }
    }
}
