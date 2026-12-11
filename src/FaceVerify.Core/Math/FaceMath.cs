using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FaceVerify.Core.Math;

public static class FaceMath
{
    public static void NormalizeInPlace(Span<float> vector)
    {
        double sum = 0;
        foreach (var value in vector)
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentException("Embedding contains a non-finite value.", nameof(vector));
            }

            sum += value * value;
        }

        var norm = System.Math.Sqrt(sum);
        if (norm < 1e-12)
        {
            throw new ArgumentException("Embedding has zero magnitude.", nameof(vector));
        }

        var inverse = (float)(1.0 / norm);
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] *= inverse;
        }
    }

    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException("Vectors must have the same dimension.", nameof(b));
        }

        double dot = 0;
        double normA = 0;
        double normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        var denominator = System.Math.Sqrt(normA * normB);
        if (denominator < 1e-12)
        {
            return 0f;
        }

        var similarity = dot / denominator;
        return (float)System.Math.Clamp(similarity, -1.0, 1.0);
    }

    /// <summary>L2-normalized mean of unit vectors.</summary>
    public static float[] Centroid(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count == 0)
        {
            throw new ArgumentException("At least one vector is required.", nameof(vectors));
        }

        var dimension = vectors[0].Length;
        var centroid = new double[dimension];
        foreach (var vector in vectors)
        {
            if (vector.Length != dimension)
            {
                throw new ArgumentException("All vectors must have the same dimension.", nameof(vectors));
            }

            for (var i = 0; i < dimension; i++)
            {
                centroid[i] += vector[i];
            }
        }

        var result = new float[dimension];
        double sum = 0;
        for (var i = 0; i < dimension; i++)
        {
            var value = centroid[i];
            result[i] = (float)value;
            sum += value * value;
        }

        var norm = System.Math.Sqrt(sum);
        if (norm < 1e-12)
        {
            throw new ArgumentException("Centroid has zero magnitude.", nameof(vectors));
        }

        var inverse = (float)(1.0 / norm);
        for (var i = 0; i < dimension; i++)
        {
            result[i] *= inverse;
        }

        return result;
    }

    /// <summary>Minimum pairwise cosine similarity. Returns 1 for a single vector.</summary>
    public static float MinimumPairwiseSimilarity(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count <= 1)
        {
            return 1f;
        }

        var minimum = 1f;
        for (var i = 0; i < vectors.Count; i++)
        {
            for (var j = i + 1; j < vectors.Count; j++)
            {
                minimum = System.Math.Min(minimum, Cosine(vectors[i], vectors[j]));
            }
        }

        return minimum;
    }

    public static void Zero(float[]? vector)
    {
        if (vector is { Length: > 0 })
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(vector.AsSpan()));
        }
    }
}
