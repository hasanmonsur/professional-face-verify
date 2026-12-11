using System.Security.Cryptography;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.TestSupport;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;
using FaceVerify.Infrastructure.Security;

namespace FaceVerify.Tests;

public sealed class SecurityTests
{
    [Fact]
    public void AesGcm_RoundTripsTemplate()
    {
        var cipher = new AesGcmTemplateCipher();
        var key = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        var vector = UnitVector(128, seed: 7);
        var aad = TemplateAad.Build(Guid.NewGuid(), "subject-1", "engine", 1);

        var encrypted = cipher.Encrypt(vector, key, aad);
        var decrypted = cipher.Decrypt(encrypted, key, aad);

        Assert.Equal(vector, decrypted);
        Assert.Equal(vector.Length * sizeof(float), encrypted.Ciphertext.Length);
        Assert.Equal(CryptoConstants.NonceSizeBytes, encrypted.Nonce.Length);
        Assert.Equal(CryptoConstants.TagSizeBytes, encrypted.Tag.Length);
    }

    [Fact]
    public void AesGcm_TamperedCiphertext_Throws()
    {
        var cipher = new AesGcmTemplateCipher();
        var key = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        var aad = TemplateAad.Build(Guid.NewGuid(), "subject-1", "engine", 1);

        var encrypted = cipher.Encrypt(UnitVector(64, seed: 1), key, aad);
        encrypted.Ciphertext[0] ^= 0xFF;

        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(encrypted, key, aad));
    }

    [Fact]
    public void AesGcm_WrongAssociatedData_Throws()
    {
        var cipher = new AesGcmTemplateCipher();
        var key = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        var tenantId = Guid.NewGuid();

        var encrypted = cipher.Encrypt(
            UnitVector(64, seed: 1),
            key,
            TemplateAad.Build(tenantId, "subject-1", "engine", 1));

        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(
            encrypted,
            key,
            TemplateAad.Build(tenantId, "subject-2", "engine", 1)));
    }

    [Fact]
    public void SignedPermutation_PreservesCosineAndNorm()
    {
        var transformer = new SignedPermutationTransformer();
        var key = RandomNumberGenerator.GetBytes(32);
        var a = UnitVector(512, seed: 11);
        var b = UnitVector(512, seed: 12);

        var originalSimilarity = FaceMath.Cosine(a, b);
        var transformedA = transformer.Transform(a, key, version: 1);
        var transformedB = transformer.Transform(b, key, version: 1);

        Assert.Equal(originalSimilarity, FaceMath.Cosine(transformedA, transformedB), 4);
        Assert.Equal(1.0, Norm(transformedA), 4);
        Assert.NotEqual(a, transformedA);
    }

    [Fact]
    public void SignedPermutation_IsKeyAndVersionSensitive()
    {
        var transformer = new SignedPermutationTransformer();
        var a = UnitVector(256, seed: 21);
        var key1 = RandomNumberGenerator.GetBytes(32);
        var key2 = RandomNumberGenerator.GetBytes(32);

        var underKey1 = transformer.Transform(a, key1, version: 1);
        var underKey2 = transformer.Transform(a, key2, version: 1);
        var nextVersion = transformer.Transform(a, key1, version: 2);

        Assert.NotEqual(underKey1, underKey2);
        Assert.NotEqual(underKey1, nextVersion);
        Assert.Equal(underKey1, transformer.Transform(a, key1, version: 1));
    }

    [Fact]
    public void KekProtector_WrapsAndUnwraps()
    {
        using var protector = new KekKeyProtector(Options());
        var plaintext = RandomNumberGenerator.GetBytes(32);

        var wrapped = protector.Wrap(plaintext);
        var unwrapped = protector.Unwrap(wrapped);

        Assert.Equal(plaintext, unwrapped);
        Assert.Equal(1, wrapped.KekVersion);
    }

    [Fact]
    public void KekProtector_TamperedTag_Throws()
    {
        using var protector = new KekKeyProtector(Options());
        var wrapped = protector.Wrap(RandomNumberGenerator.GetBytes(32));
        wrapped.Tag[0] ^= 0xFF;

        Assert.ThrowsAny<CryptographicException>(() => protector.Unwrap(wrapped));
    }

    [Fact]
    public void ApiKey_RoundTripsAndDetectsTampering()
    {
        var tool = new ApiKeyTool(Convert.FromBase64String(TestSecrets.PepperBase64));
        var generated = tool.Generate();

        Assert.True(ApiKeyTool.TryParse(generated.Key, out var prefix, out var secret));
        Assert.Equal(generated.Prefix, prefix);
        Assert.True(ApiKeyTool.VerifyHash(generated.Hash, tool.HashSecret(secret)));

        var tampered = secret[..^1] + (secret[^1] == 'A' ? 'B' : 'A');
        Assert.False(ApiKeyTool.VerifyHash(generated.Hash, tool.HashSecret(tampered)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fv_short")]
    [InlineData("xx_0123456789abcdef_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("fv_0123456789abcdeZ_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void ApiKey_RejectsMalformedKeys(string? key)
        => Assert.False(ApiKeyTool.TryParse(key, out _, out _));

    [Fact]
    public void TemplateAad_BindsTenantSubjectEngineAndVersion()
    {
        var tenant = Guid.NewGuid();
        var a = TemplateAad.Build(tenant, "subject-1", "engine-a", 1);
        var b = TemplateAad.Build(tenant, "subject-1", "engine-a", 2);
        var c = TemplateAad.Build(tenant, "subject-2", "engine-a", 1);
        var d = TemplateAad.Build(tenant, "subject-1", "engine-b", 1);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
        Assert.NotEqual(a, d);
    }

    private static SecurityOptions Options() => new()
    {
        Keys = new Dictionary<int, string>
        {
            [1] = TestSecrets.KeyBase64
        },
        CurrentKekVersion = 1
    };

    private static float[] UnitVector(int dimension, int seed)
    {
        var random = new Random(seed);
        var vector = new float[dimension];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)((random.NextDouble() * 2) - 1);
        }

        FaceMath.NormalizeInPlace(vector);
        return vector;
    }

    private static double Norm(float[] vector)
    {
        double sum = 0;
        foreach (var value in vector)
        {
            sum += value * value;
        }

        return Math.Sqrt(sum);
    }
}
