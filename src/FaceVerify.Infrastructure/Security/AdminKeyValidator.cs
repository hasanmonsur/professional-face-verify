using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Options;

namespace FaceVerify.Infrastructure.Security;

public sealed class AdminKeyValidator : IAdminKeyValidator
{
    private readonly byte[]? _expectedHash;

    public AdminKeyValidator(SecurityOptions options)
    {
        _expectedHash = ResolveExpectedHash(options);
    }

    public bool IsValid(string? presentedKey)
    {
        if (_expectedHash is null || string.IsNullOrEmpty(presentedKey))
        {
            return false;
        }

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        return CryptographicOperations.FixedTimeEquals(_expectedHash, presentedHash);
    }

    private static byte[]? ResolveExpectedHash(SecurityOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.AdminKeySha256))
        {
            var value = options.AdminKeySha256.Trim();
            try
            {
                return value.Length == 64
                    ? Convert.FromHexString(value)
                    : Convert.FromBase64String(value);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("Security:AdminKeySha256 is not valid hex or base64.");
            }
        }

        if (!string.IsNullOrEmpty(options.AdminKey))
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(options.AdminKey));
        }

        return null;
    }
}
