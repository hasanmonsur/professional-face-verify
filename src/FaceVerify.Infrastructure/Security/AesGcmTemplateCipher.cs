using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;

namespace FaceVerify.Infrastructure.Security;

/// <summary>AES-256-GCM over a little-endian float vector, with caller-supplied associated data.</summary>
public sealed class AesGcmTemplateCipher : ITemplateCipher
{
    public EncryptedTemplate Encrypt(float[] vector, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData)
    {
        if (vector.Length == 0)
        {
            throw new ArgumentException("Template vector is empty.", nameof(vector));
        }

        var bytes = MemoryMarshal.AsBytes(vector.AsSpan());
        var plaintext = bytes.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var nonce = RandomNumberGenerator.GetBytes(CryptoConstants.NonceSizeBytes);
        var tag = new byte[CryptoConstants.TagSizeBytes];

        try
        {
            using var aes = new AesGcm(key, CryptoConstants.TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            return new EncryptedTemplate(ciphertext, nonce, tag, vector.Length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public float[] Decrypt(EncryptedTemplate encryptedTemplate, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData)
    {
        if (encryptedTemplate.Dimension <= 0 ||
            encryptedTemplate.Ciphertext.Length != encryptedTemplate.Dimension * sizeof(float))
        {
            throw new CryptographicException("Template shape is invalid.");
        }

        var plaintext = new byte[encryptedTemplate.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, CryptoConstants.TagSizeBytes);
            aes.Decrypt(
                encryptedTemplate.Nonce,
                encryptedTemplate.Ciphertext,
                encryptedTemplate.Tag,
                plaintext,
                associatedData);

            var result = new float[encryptedTemplate.Dimension];
            var source = plaintext.AsSpan();
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(i * sizeof(float), sizeof(float)));
            }

            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
