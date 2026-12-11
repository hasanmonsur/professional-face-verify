using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;

namespace FaceVerify.Infrastructure.Engine;

/// <summary>
/// Deterministic stand-in for the GGUF engine. It exists so the full API, database and
/// load-test path can run without a model. It is NOT a face recognizer and is rejected
/// outside Development/Testing.
///
/// Developer headers map onto <see cref="ImagePayload"/>: the same DevPersona produces the
/// same embedding; DevLiveness=false simulates a spoof; DevFaceCount controls face count.
/// </summary>
public sealed class MockFaceEngine : IFaceEngine
{
    private readonly EngineOptions _options;

    public MockFaceEngine(EngineOptions options)
    {
        _options = options;
        Descriptor = new EngineDescriptor($"mock@{options.EmbeddingDimension}", "mock", options.EmbeddingDimension, true);
    }

    public EngineDescriptor Descriptor { get; }

    public ValueTask<FaceObservation> AnalyzeAsync(
        ImagePayload image,
        ImageInfo imageInfo,
        bool runLiveness,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();
        var faceCount = image.DevFaceCount ?? 1;
        var identity = string.IsNullOrWhiteSpace(image.DevPersona)
            ? Hash(image.Bytes)
            : image.DevPersona;
        var embedding = faceCount == 1 ? BuildEmbedding(identity, _options.EmbeddingDimension) : [];
        var liveness = runLiveness
            ? (image.DevLiveness ?? true ? LivenessResult.Live(0.995f) : LivenessResult.Spoof(0.01f))
            : LivenessResult.NotEvaluated("not_requested");
        stopwatch.Stop();

        return ValueTask.FromResult(new FaceObservation(
            embedding,
            faceCount,
            0.99f,
            0.20f,
            liveness,
            stopwatch.Elapsed.TotalMilliseconds));
    }

    private static float[] BuildEmbedding(string persona, int dimension)
    {
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(persona));
        var result = new float[dimension];
        Span<byte> input = stackalloc byte[36];
        seed.CopyTo(input);
        Span<byte> block = stackalloc byte[32];
        var offset = 32;
        uint counter = 0;
        for (var i = 0; i < dimension; i++)
        {
            if (offset >= block.Length)
            {
                BinaryPrimitives.WriteUInt32BigEndian(input[32..], counter++);
                SHA256.HashData(input, block);
                offset = 0;
            }

            var value = BinaryPrimitives.ReadUInt32BigEndian(block[offset..]);
            offset += 4;
            result[i] = (value / (float)uint.MaxValue) * 2f - 1f;
        }

        FaceMath.NormalizeInPlace(result);
        return result;
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));
}
