using System.Collections.Concurrent;

namespace FaceVerify.Api.Http;

public sealed class TokenBucketRateLimiter
{
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public TokenBucketRateLimiter(TimeProvider clock) => _clock = clock;

    public bool TryAcquire(string key, int ratePerSecond, int burst, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (ratePerSecond <= 0 || burst <= 0)
        {
            return true;
        }

        var bucket = _buckets.GetOrAdd(key, _ => new Bucket(burst));
        var now = _clock.GetUtcNow();
        lock (bucket)
        {
            var elapsed = (now - bucket.LastRefill).TotalSeconds;
            if (elapsed > 0)
            {
                bucket.Tokens = System.Math.Min(burst, bucket.Tokens + elapsed * ratePerSecond);
                bucket.LastRefill = now;
            }

            if (bucket.Tokens >= 1.0)
            {
                bucket.Tokens -= 1.0;
                return true;
            }

            retryAfterSeconds = System.Math.Max(1, (int)System.Math.Ceiling((1.0 - bucket.Tokens) / ratePerSecond));
            return false;
        }
    }

    private sealed class Bucket(int burst)
    {
        public double Tokens { get; set; } = burst;
        public DateTimeOffset LastRefill { get; set; } = DateTimeOffset.MinValue;
    }
}
