using System.Collections.Concurrent;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;

namespace FaceVerify.Infrastructure.Audit;

/// <summary>Test/development audit sink. Not durable and contains unhashed identifiers, so it is Development-only.</summary>
public sealed class InMemoryAuditSink : IAuditSink
{
    private readonly ConcurrentQueue<AuditEvent> _events = new();

    public ValueTask<bool> WriteAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        _events.Enqueue(auditEvent);
        return ValueTask.FromResult(true);
    }

    public IReadOnlyList<AuditEvent> Snapshot() => _events.ToArray();

    public void Clear()
    {
        while (_events.TryDequeue(out _))
        {
        }
    }
}
