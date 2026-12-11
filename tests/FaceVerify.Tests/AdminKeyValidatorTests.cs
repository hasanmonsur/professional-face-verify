using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Options;
using FaceVerify.Infrastructure.Security;

namespace FaceVerify.Tests;

public sealed class AdminKeyValidatorTests
{
    [Fact]
    public void PlaintextKey_RequiresExactMatch()
    {
        var validator = new AdminKeyValidator(new SecurityOptions { AdminKey = "secret-admin-key" });

        Assert.True(validator.IsValid("secret-admin-key"));
        Assert.False(validator.IsValid("Secret-Admin-Key"));
        Assert.False(validator.IsValid("secret-admin-ke"));
        Assert.False(validator.IsValid(""));
        Assert.False(validator.IsValid(null));
    }

    [Fact]
    public void Sha256Hash_IsAcceptedAsHexAndBase64()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("secret-admin-key"));

        var hexValidator = new AdminKeyValidator(new SecurityOptions
        {
            AdminKeySha256 = Convert.ToHexString(hash)
        });
        var base64Validator = new AdminKeyValidator(new SecurityOptions
        {
            AdminKeySha256 = Convert.ToBase64String(hash)
        });

        Assert.True(hexValidator.IsValid("secret-admin-key"));
        Assert.True(base64Validator.IsValid("secret-admin-key"));
        Assert.False(hexValidator.IsValid("wrong"));
    }

    [Fact]
    public void ConfiguredHash_TakesPrecedenceOverPlaintext()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("hashed-key"));
        var validator = new AdminKeyValidator(new SecurityOptions
        {
            AdminKey = "plaintext-key",
            AdminKeySha256 = Convert.ToHexString(hash)
        });

        Assert.True(validator.IsValid("hashed-key"));
        Assert.False(validator.IsValid("plaintext-key"));
    }

    [Fact]
    public void MissingConfiguration_RejectsEveryKey()
    {
        var validator = new AdminKeyValidator(new SecurityOptions());

        Assert.False(validator.IsValid("anything"));
        Assert.False(validator.IsValid(null));
    }

    [Fact]
    public void InvalidHashFormat_ThrowsAtStartup()
    {
        Assert.Throws<InvalidOperationException>(() => new AdminKeyValidator(new SecurityOptions
        {
            AdminKeySha256 = "not-a-valid-hash!"
        }));
    }
}
