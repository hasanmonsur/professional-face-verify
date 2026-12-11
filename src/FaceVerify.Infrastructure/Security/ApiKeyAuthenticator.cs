using System.Collections.Concurrent;
using System.Security.Cryptography;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;

namespace FaceVerify.Infrastructure.Security;

/// <summary>
/// Resolves bearer keys with a bounded, short-lived prefix cache. The cache removes a
/// database round trip from the hot path and blunts repeated scans with the same or random
/// well-formed prefixes. Revocation and tenant suspension can lag by
/// <see cref="SecurityOptions.ApiKeyCacheSeconds"/>; set it to zero for immediate effect.
/// </summary>
public sealed class ApiKeyAuthenticator : IApiKeyAuthenticator
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);
    private const int MaxNegativeEntries = 100_000;

    private readonly IApiKeyRepository _apiKeys;
    private readonly ApiKeyTool _apiKeyTool;
    private readonly TimeProvider _clock;
    private readonly int _cacheSeconds;
    private readonly ConcurrentDictionary<string, CacheEntry> _lookupCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _negativeCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, long> _lastTouch = new();

    public ApiKeyAuthenticator(
        IApiKeyRepository apiKeys,
        ApiKeyTool apiKeyTool,
        TimeProvider clock,
        SecurityOptions options)
    {
        _apiKeys = apiKeys;
        _apiKeyTool = apiKeyTool;
        _clock = clock;
        _cacheSeconds = Math.Max(0, options.ApiKeyCacheSeconds);
    }

    public async Task<TenantContext?> AuthenticateAsync(string? presentedKey, CancellationToken cancellationToken)
    {
        if (!ApiKeyTool.TryParse(presentedKey, out var prefix, out var secret))
        {
            return null;
        }

        var lookup = await ResolveAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (lookup is null)
        {
            return null;
        }

        var now = _clock.GetUtcNow();
        if (lookup.RevokedAt is not null ||
            (lookup.ExpiresAt is { } expiry && expiry <= now) ||
            !string.Equals(lookup.TenantStatus, TenantStatus.Active, StringComparison.Ordinal))
        {
            return null;
        }

        var computed = _apiKeyTool.HashSecret(secret);
        try
        {
            if (computed.Length != lookup.KeyHash.Length ||
                !CryptographicOperations.FixedTimeEquals(computed, lookup.KeyHash))
            {
                return null;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(computed);
        }

        TouchIfDue(lookup.Id, now);

        return new TenantContext(
            lookup.TenantId,
            lookup.Id,
            new HashSet<string>(lookup.Scopes, StringComparer.Ordinal));
    }

    private async Task<ApiKeyLookup?> ResolveAsync(string prefix, CancellationToken cancellationToken)
    {
        if (_cacheSeconds == 0)
        {
            return await _apiKeys.FindByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        }

        var now = _clock.GetUtcNow().UtcTicks;
        if (_lookupCache.TryGetValue(prefix, out var entry) && entry.ExpiresAtTicks > now)
        {
            return entry.Lookup;
        }

        if (_negativeCache.TryGetValue(prefix, out var negativeExpiry) && negativeExpiry > now)
        {
            return null;
        }

        var lookup = await _apiKeys.FindByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (lookup is null)
        {
            if (_negativeCache.Count >= MaxNegativeEntries)
            {
                _negativeCache.Clear();
            }

            _negativeCache[prefix] = now + TimeSpan.FromSeconds(Math.Min(_cacheSeconds, 10)).Ticks;
            return null;
        }

        _lookupCache[prefix] = new CacheEntry(
            lookup,
            now + TimeSpan.FromSeconds(_cacheSeconds).Ticks);
        return lookup;
    }

    private void TouchIfDue(Guid keyId, DateTimeOffset now)
    {
        var ticks = now.UtcTicks;
        if (_lastTouch.TryGetValue(keyId, out var previous) &&
            now.UtcTicks - previous < TouchInterval.Ticks)
        {
            return;
        }

        _lastTouch[keyId] = ticks;
        _ = TouchSafeAsync(keyId, now);
    }

    private async Task TouchSafeAsync(Guid keyId, DateTimeOffset now)
    {
        try
        {
            await _apiKeys.TouchAsync(keyId, now, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Last-used telemetry must never break authentication.
        }
    }

    private sealed record CacheEntry(ApiKeyLookup Lookup, long ExpiresAtTicks);
}
