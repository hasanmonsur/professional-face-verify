using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Abstractions;

namespace FaceVerify.Infrastructure.Security;

/// <summary>
/// Cancellable biometrics using a keyed signed permutation. A signed permutation is an
/// orthogonal matrix, so cosine similarity is preserved exactly, while the stored template
/// cannot be compared to templates protected under a different tenant key. Rotating the key
/// revokes every template derived from it.
/// </summary>
public sealed class SignedPermutationTransformer : ITemplateTransformer
{
    public float[] Transform(float[] embedding, ReadOnlySpan<byte> transformKey, int version)
    {
        var n = embedding.Length;
        if (n < 2 || n > 4096)
        {
            throw new ArgumentException("Embedding dimension is outside the supported range.", nameof(embedding));
        }

        var context = Encoding.UTF8.GetBytes($"faceverify:transform:v{version}");
        var seed = HMACSHA256.HashData(transformKey, context);
        var stream = new Sha256CounterStream(seed);
        var permutation = new int[n];
        for (var i = 0; i < n; i++)
        {
            permutation[i] = i;
        }

        for (var i = n - 1; i > 0; i--)
        {
            var j = (int)(stream.NextUInt32() % (uint)(i + 1));
            (permutation[i], permutation[j]) = (permutation[j], permutation[i]);
        }

        var result = new float[n];
        for (var i = 0; i < n; i++)
        {
            var sign = (stream.NextUInt32() & 1u) == 0 ? 1f : -1f;
            result[i] = sign * embedding[permutation[i]];
        }

        FaceVerify.Core.Math.FaceMath.NormalizeInPlace(result);
        CryptographicOperations.ZeroMemory(seed);
        return result;
    }

    /// <summary>SHA-256(seed || counter) as a deterministic, secret-seeded byte stream.</summary>
    private sealed class Sha256CounterStream
    {
        private readonly byte[] _seed;
        private readonly byte[] _block = new byte[32];
        private int _offset = 32;
        private uint _counter;

        public Sha256CounterStream(byte[] seed) => _seed = seed;

        public uint NextUInt32()
        {
            if (_offset >= _block.Length)
            {
                Span<byte> input = stackalloc byte[36];
                _seed.CopyTo(input);
                BinaryPrimitives.WriteUInt32BigEndian(input[32..], _counter++);
                SHA256.HashData(input, _block);
                _offset = 0;
            }

            var value = BinaryPrimitives.ReadUInt32BigEndian(_block.AsSpan(_offset, 4));
            _offset += 4;
            return value;
        }
    }
}
