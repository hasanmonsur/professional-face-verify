using FaceVerify.Api.Http;

namespace FaceVerify.Api.Tests;

public sealed class TokenBucketRateLimiterTests
{
    [Fact]
    public void BurstIsConsumedThenDeniedWithRetryAfter()
    {
        var clock = new ManualTimeProvider();
        var limiter = new TokenBucketRateLimiter(clock);

        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));
        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));

        Assert.False(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out var retryAfter));
        Assert.Equal(1, retryAfter);
    }

    [Fact]
    public void TokensRefillOverTime()
    {
        var clock = new ManualTimeProvider();
        var limiter = new TokenBucketRateLimiter(clock);

        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));
        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));
        Assert.False(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));
        Assert.False(limiter.TryAcquire("tenant-a", ratePerSecond: 2, burst: 2, out _));
    }

    [Fact]
    public void BucketsAreIsolatedPerKey()
    {
        var clock = new ManualTimeProvider();
        var limiter = new TokenBucketRateLimiter(clock);

        Assert.True(limiter.TryAcquire("tenant-a", ratePerSecond: 1, burst: 1, out _));
        Assert.False(limiter.TryAcquire("tenant-a", ratePerSecond: 1, burst: 1, out _));
        Assert.True(limiter.TryAcquire("tenant-b", ratePerSecond: 1, burst: 1, out _));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    public void NonPositiveConfiguration_DisablesLimiting(int rate, int burst)
    {
        var limiter = new TokenBucketRateLimiter(new ManualTimeProvider());

        Assert.True(limiter.TryAcquire("key", rate, burst, out var retryAfter));
        Assert.Equal(0, retryAfter);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
