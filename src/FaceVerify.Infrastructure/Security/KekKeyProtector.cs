using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;

namespace FaceVerify.Infrastructure.Security;

/// <summary>
/// AES-256-GCM envelope encryption for tenant data keys. KEKs are versioned so a rotation
/// can re-wrap tenant keys without touching biometric templates.
/// </summary>
public sealed class KekKeyProtector : IKeyProtector, IDisposable
{
    private readonly Dictionary<int, byte[]> _keys;
    private bool _disposed;

    public KekKeyProtector(SecurityOptions options)
    {
        if (options.Keys.Count == 0)
        {
            throw new InvalidOperationException("Security:Keys must contain at least one KEK.");
        }

        _keys = new Dictionary<int, byte[]>(options.Keys.Count);
        foreach (var (version, encoded) in options.Keys)
        {
            var key = Convert.FromBase64String(encoded);
            if (key.Length != CryptoConstants.MasterKeySizeBytes)
            {
                throw new InvalidOperationException($"Security:Keys:{version} must decode to 32 bytes.");
            }

            _keys[version] = key;
        }

        if (!_keys.ContainsKey(options.CurrentKekVersion))
        {
            throw new InvalidOperationException(
                $"Security:CurrentKekVersion={options.CurrentKekVersion} is not present in Security:Keys.");
        }

        CurrentKekVersion = options.CurrentKekVersion;
    }

    public int CurrentKekVersion { get; }

    public WrappedKey Wrap(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = _keys[CurrentKekVersion];
        var nonce = RandomNumberGenerator.GetBytes(CryptoConstants.NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[CryptoConstants.TagSizeBytes];
        var aad = VersionAad(CurrentKekVersion);

        using var aes = new AesGcm(key, CryptoConstants.TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return new WrappedKey(ciphertext, nonce, tag, CurrentKekVersion);
    }

    public byte[] Unwrap(WrappedKey wrapped)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_keys.TryGetValue(wrapped.KekVersion, out var key))
        {
            throw new InvalidOperationException(
                $"KEK version {wrapped.KekVersion} is not configured; cannot unwrap tenant keys.");
        }

        var plaintext = new byte[wrapped.Ciphertext.Length];
        var aad = VersionAad(wrapped.KekVersion);
        using var aes = new AesGcm(key, CryptoConstants.TagSizeBytes);
        aes.Decrypt(wrapped.Nonce, wrapped.Ciphertext, wrapped.Tag, plaintext, aad);
        return plaintext;
    }

    private static byte[] VersionAad(int version) =>
        Encoding.UTF8.GetBytes($"faceverify:kek:v{version}");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var key in _keys.Values)
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _keys.Clear();
        _disposed = true;
    }
}
