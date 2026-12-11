using FaceVerify.Core.Math;

namespace FaceVerify.Tests;

public sealed class FaceMathTests
{
    [Fact]
    public void NormalizeInPlace_ProducesUnitVector()
    {
        var vector = new[] { 3f, 4f };

        FaceMath.NormalizeInPlace(vector);

        Assert.Equal(0.6f, vector[0], 5);
        Assert.Equal(0.8f, vector[1], 5);
        Assert.Equal(1.0, Norm(vector), 5);
    }

    [Fact]
    public void NormalizeInPlace_RejectsZeroMagnitude()
    {
        var vector = new[] { 0f, 0f };

        Assert.Throws<ArgumentException>(() => FaceMath.NormalizeInPlace(vector));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NormalizeInPlace_RejectsNonFiniteValues(float value)
    {
        var vector = new[] { 1f, value };

        Assert.Throws<ArgumentException>(() => FaceMath.NormalizeInPlace(vector));
    }

    [Fact]
    public void Cosine_HandlesKnownAngles()
    {
        Assert.Equal(1f, FaceMath.Cosine([1f, 0f], [2f, 0f]), 5);
        Assert.Equal(-1f, FaceMath.Cosine([1f, 0f], [-2f, 0f]), 5);
        Assert.Equal(0f, FaceMath.Cosine([1f, 0f], [0f, 1f]), 5);
    }

    [Fact]
    public void Cosine_ReturnsZeroForZeroVector()
    {
        Assert.Equal(0f, FaceMath.Cosine([0f, 0f], [1f, 0f]));
    }

    [Fact]
    public void Cosine_RejectsDimensionMismatch()
    {
        Assert.Throws<ArgumentException>(() => FaceMath.Cosine([1f, 0f], [1f, 0f, 0f]));
    }

    [Fact]
    public void Centroid_ReturnsNormalizedMean()
    {
        var centroid = FaceMath.Centroid([[1f, 0f], [0f, 1f]]);

        Assert.Equal(0.7071f, centroid[0], 4);
        Assert.Equal(0.7071f, centroid[1], 4);
        Assert.Equal(1.0, Norm(centroid), 4);
    }

    [Fact]
    public void Centroid_RejectsEmptyOrInconsistentInput()
    {
        Assert.Throws<ArgumentException>(() => FaceMath.Centroid([]));
        Assert.Throws<ArgumentException>(() => FaceMath.Centroid([[1f, 2f], [1f]]));
    }

    [Fact]
    public void Centroid_RejectsCancellingVectors()
    {
        Assert.Throws<ArgumentException>(() => FaceMath.Centroid([[1f, 0f], [-1f, 0f]]));
    }

    [Fact]
    public void MinimumPairwiseSimilarity_ReturnsMinimum()
    {
        Assert.Equal(1f, FaceMath.MinimumPairwiseSimilarity([[1f, 0f]]));
        Assert.Equal(1f, FaceMath.MinimumPairwiseSimilarity([[1f, 0f], [2f, 0f]]));
        Assert.Equal(0f, FaceMath.MinimumPairwiseSimilarity([[1f, 0f], [0f, 1f]]));
        Assert.Equal(-1f, FaceMath.MinimumPairwiseSimilarity([[1f, 0f], [0f, 1f], [-1f, 0f]]));
    }

    [Fact]
    public void Zero_ClearsVector()
    {
        var vector = new[] { 1f, -2f, 3f };

        FaceMath.Zero(vector);

        Assert.All(vector, static value => Assert.Equal(0f, value));
        FaceMath.Zero(null);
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
