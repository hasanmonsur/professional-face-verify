using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using FaceVerify.Core.Models;
using FaceVerify.Infrastructure.Audit;

namespace FaceVerify.Api.Metrics;

/// <summary>Dependency-free Prometheus text metrics for the hot path.</summary>
public sealed class FaceVerifyMetrics
{
    private static readonly double[] Buckets = [5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000];

    private readonly ConcurrentDictionary<(string Route, int Status), long> _requests = new();
    private readonly ConcurrentDictionary<string, long> _outcomes = new(StringComparer.Ordinal);
    private readonly long[] _bucketCounts = new long[Buckets.Length];
    private long _latencyCount;
    private long _latencyMicros;

    public void RecordRequest(string route, int status, double elapsedMs)
    {
        _requests.AddOrUpdate((route, status), 1, static (_, value) => value + 1);
        Interlocked.Increment(ref _latencyCount);
        Interlocked.Add(ref _latencyMicros, (long)(elapsedMs * 1000));

        for (var i = 0; i < Buckets.Length; i++)
        {
            if (elapsedMs <= Buckets[i])
            {
                Interlocked.Increment(ref _bucketCounts[i]);
                break;
            }
        }
    }

    public void RecordOutcome(string outcome) =>
        _outcomes.AddOrUpdate(outcome, 1, static (_, value) => value + 1);

    public static string RouteClass(PathString path)
    {
        if (path.StartsWithSegments("/v1/verify"))
        {
            return "verify";
        }

        if (path.StartsWithSegments("/v1/liveness"))
        {
            return "liveness";
        }

        if (path.StartsWithSegments("/v1/subjects"))
        {
            return "subjects";
        }

        if (path.StartsWithSegments("/v1/admin"))
        {
            return "admin";
        }

        if (path.StartsWithSegments("/health"))
        {
            return "health";
        }

        if (path.StartsWithSegments("/metrics"))
        {
            return "metrics";
        }

        return "other";
    }

    public string Render(EngineDescriptor engine, IServiceProvider services)
    {
        var builder = new StringBuilder(4096);
        builder.AppendLine("# HELP faceverify_requests_total HTTP requests by route and status.");
        builder.AppendLine("# TYPE faceverify_requests_total counter");
        foreach (var ((route, status), requestCount) in _requests.OrderBy(static pair => pair.Key.Route))
        {
            builder.Append("faceverify_requests_total{route=\"")
                .Append(Escape(route))
                .Append("\",status=\"")
                .Append(status.ToString(CultureInfo.InvariantCulture))
                .Append("\"} ")
                .Append(requestCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        builder.AppendLine("# HELP faceverify_outcomes_total Business outcomes.");
        builder.AppendLine("# TYPE faceverify_outcomes_total counter");
        foreach (var (outcome, outcomeCount) in _outcomes.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append("faceverify_outcomes_total{outcome=\"")
                .Append(Escape(outcome))
                .Append("\"} ")
                .Append(outcomeCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        builder.AppendLine("# HELP faceverify_request_duration_ms Request latency histogram.");
        builder.AppendLine("# TYPE faceverify_request_duration_ms histogram");
        long cumulative = 0;
        for (var i = 0; i < Buckets.Length; i++)
        {
            cumulative += Volatile.Read(ref _bucketCounts[i]);
            builder.Append("faceverify_request_duration_ms_bucket{le=\"")
                .Append(Buckets[i].ToString("0.###", CultureInfo.InvariantCulture))
                .Append("\"} ")
                .Append(cumulative.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        var count = Volatile.Read(ref _latencyCount);
        var micros = Volatile.Read(ref _latencyMicros);
        builder.Append("faceverify_request_duration_ms_bucket{le=\"+Inf\"} ")
            .Append(count.ToString(CultureInfo.InvariantCulture))
            .AppendLine();
        builder.Append("faceverify_request_duration_ms_count ")
            .Append(count.ToString(CultureInfo.InvariantCulture))
            .AppendLine();
        builder.Append("faceverify_request_duration_ms_sum ")
            .Append((micros / 1000.0).ToString("0.###", CultureInfo.InvariantCulture))
            .AppendLine();

        builder.Append("faceverify_engine_info{model=\"")
            .Append(Escape(engine.Id))
            .Append("\",kind=\"")
            .Append(Escape(engine.Kind))
            .Append("\",dimension=\"")
            .Append(engine.EmbeddingDimension.ToString(CultureInfo.InvariantCulture))
            .Append("\"} 1")
            .AppendLine();

        if (services.GetService(typeof(PostgresAuditPipeline)) is PostgresAuditPipeline audit)
        {
            builder.Append("faceverify_audit_written_total ")
                .Append(audit.WrittenCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
            builder.Append("faceverify_audit_dropped_total ")
                .Append(audit.DroppedCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        return builder.ToString();
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
