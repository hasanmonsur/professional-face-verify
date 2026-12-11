using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Core.Verification;

namespace FaceVerify.Tests;

public sealed class VerificationPolicyTests
{
    private static readonly EnrollmentOptions Quality = new()
    {
        MinDetectionScore = 0.6f,
        MinFaceAreaRatio = 0.02f
    };

    [Fact]
    public void NoFace_IsRejected()
    {
        var outcome = Decide(distance: 0, faceCount: 0);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.NoFace, outcome.Reason);
    }

    [Fact]
    public void MultipleFaces_AreRejected()
    {
        var outcome = Decide(distance: 0, faceCount: 2);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.MultipleFaces, outcome.Reason);
    }

    [Fact]
    public void LowDetectionScore_IsRejected()
    {
        var outcome = Decide(distance: 0, detectionScore: 0.2f);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.LowQualityMinDetectionScore, outcome.Reason);
    }

    [Fact]
    public void LowFaceArea_IsRejected()
    {
        var outcome = Decide(distance: 0, faceAreaRatio: 0.001f);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.LowQualityMinFaceAreaRatio, outcome.Reason);
    }

    [Fact]
    public void MissingEmbedding_IsRejected()
    {
        var outcome = Decide(distance: 0, embeddingPresent: false);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.LowQualityEmbeddingMissing, outcome.Reason);
    }

    [Fact]
    public void RequiredButUnevaluatedLiveness_FailsClosed()
    {
        var outcome = Decide(distance: 0, liveness: LivenessResult.NotEvaluated("unsupported"), requireLiveness: true);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.LivenessUnavailable, outcome.Reason);
    }

    [Fact]
    public void Spoof_IsRejectedWhenLivenessRequired()
    {
        var outcome = Decide(distance: 0, liveness: LivenessResult.Spoof(), requireLiveness: true);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.LivenessFailed, outcome.Reason);
    }

    [Fact]
    public void Spoof_IsIgnoredWhenLivenessNotRequired()
    {
        var outcome = Decide(distance: 0.1f, liveness: LivenessResult.Spoof(), requireLiveness: false);
        Assert.True(outcome.Verified);
    }

    [Fact]
    public void DistanceWithinThreshold_Matches()
    {
        var outcome = Decide(distance: 0.2f, threshold: 0.35f);
        Assert.True(outcome.Verified);
        Assert.Equal(MatchReasons.Match, outcome.Reason);
    }

    [Fact]
    public void DistanceAboveThreshold_DoesNotMatch()
    {
        var outcome = Decide(distance: 0.5f, threshold: 0.35f);
        Assert.False(outcome.Verified);
        Assert.Equal(MatchReasons.ThresholdExceeded, outcome.Reason);
    }

    [Fact]
    public void Confidence_IsMonotonicAroundThreshold()
    {
        var close = VerificationPolicy.Confidence(0.35f, 0.35f);
        var better = VerificationPolicy.Confidence(0.10f, 0.35f);
        var worse = VerificationPolicy.Confidence(0.80f, 0.35f);

        Assert.InRange(close, 49, 51);
        Assert.True(better > close);
        Assert.True(worse < close);
        Assert.InRange(better, 0, 100);
        Assert.InRange(worse, 0, 100);
    }

    [Fact]
    public void ThresholdOutsideRange_Throws()
    {
        var options = new FaceVerificationOptions { MinThreshold = 0.05f, MaxThreshold = 0.9f };

        Assert.Throws<Core.Errors.FaceVerifyException>(() => VerificationPolicy.ResolveThreshold(0.95f, options));
        Assert.Throws<Core.Errors.FaceVerifyException>(() => VerificationPolicy.ResolveThreshold(0.01f, options));
    }

    private static DecisionOutcome Decide(
        float distance,
        float threshold = 0.35f,
        int faceCount = 1,
        float detectionScore = 0.99f,
        float faceAreaRatio = 0.25f,
        bool embeddingPresent = true,
        LivenessResult? liveness = null,
        bool requireLiveness = false)
        => VerificationPolicy.Decide(
            distance,
            threshold,
            faceCount,
            detectionScore,
            faceAreaRatio,
            embeddingPresent,
            liveness ?? LivenessResult.NotEvaluated("not_requested"),
            requireLiveness,
            Quality);
}
