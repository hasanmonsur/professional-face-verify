using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;

namespace FaceVerify.Core.Verification;

public sealed record DecisionOutcome(bool Verified, string Reason, double Confidence);

public static class VerificationPolicy
{
    public static float ResolveThreshold(float? requested, FaceVerificationOptions options)
    {
        var threshold = requested ?? options.MatchThreshold;
        if (threshold < options.MinThreshold || threshold > options.MaxThreshold)
        {
            throw new FaceVerifyException(
                ErrorCodes.InvalidThreshold,
                $"threshold must be between {options.MinThreshold:0.###} and {options.MaxThreshold:0.###}.",
                400);
        }

        return threshold;
    }

    public static DecisionOutcome Decide(
        float distance,
        float threshold,
        int faceCount,
        float detectionScore,
        float faceAreaRatio,
        bool embeddingPresent,
        LivenessResult liveness,
        bool requireLiveness,
        EnrollmentOptions quality)
    {
        if (faceCount == 0)
        {
            return new DecisionOutcome(false, MatchReasons.NoFace, 0);
        }

        if (faceCount > 1)
        {
            return new DecisionOutcome(false, MatchReasons.MultipleFaces, 0);
        }

        if (!embeddingPresent ||
            detectionScore < quality.MinDetectionScore ||
            faceAreaRatio < quality.MinFaceAreaRatio)
        {
            // Determine the most specific reason for low quality
            if (!embeddingPresent)
            {
                return new DecisionOutcome(false, MatchReasons.LowQualityEmbeddingMissing, 0);
            }

            if (detectionScore < quality.MinDetectionScore)
            {
                return new DecisionOutcome(false, MatchReasons.LowQualityMinDetectionScore, 0);
            }

            // faceAreaRatio < quality.MinFaceAreaRatio
            return new DecisionOutcome(false, MatchReasons.LowQualityMinFaceAreaRatio, 0);
        }

        if (requireLiveness)
        {
            if (!liveness.Evaluated)
            {
                return new DecisionOutcome(false, MatchReasons.LivenessUnavailable, 0);
            }

            if (liveness.Passed != true)
            {
                return new DecisionOutcome(false, MatchReasons.LivenessFailed, 0);
            }
        }

        var verified = distance <= threshold;
        var confidence = Confidence(distance, threshold);
        return new DecisionOutcome(verified, verified ? MatchReasons.Match : MatchReasons.ThresholdExceeded, confidence);
    }

    /// <summary>
    /// Monotonic logistic mapping around the threshold. This is an operational confidence
    /// indicator, not a calibrated probability of identity.
    /// </summary>
    public static double Confidence(float distance, float threshold)
    {
        var scale = System.Math.Max(0.01, threshold * 0.15);
        var x = (distance - threshold) / scale;
        var value = 100.0 / (1.0 + System.Math.Exp(x));
        return System.Math.Round(value, 2);
    }
}
