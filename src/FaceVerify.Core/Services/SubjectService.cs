using System.Globalization;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Security;

namespace FaceVerify.Core.Services;

public sealed class SubjectService
{
    private readonly ISubjectRepository _subjects;
    private readonly IAuditSink _audit;
    private readonly TimeProvider _clock;

    public SubjectService(ISubjectRepository subjects, IAuditSink audit, TimeProvider clock)
    {
        _subjects = subjects;
        _audit = audit;
        _clock = clock;
    }

    public async Task<SubjectMetadata> GetAsync(TenantContext tenant, string externalId, CancellationToken cancellationToken)
    {
        if (!InputRules.IsValidExternalId(externalId))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "externalId is not valid.");
        }

        return await _subjects.GetMetadataAsync(tenant.TenantId, externalId, cancellationToken).ConfigureAwait(false)
            ?? throw FaceVerifyException.NotFound();
    }

    public async Task<bool> DeleteAsync(
        TenantContext tenant,
        string externalId,
        string? requestId,
        string? clientIp,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        if (!InputRules.IsValidExternalId(externalId))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "externalId is not valid.");
        }

        var deleted = await _subjects.DeleteAsync(tenant.TenantId, externalId, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return false;
        }

        await _audit.WriteAsync(new AuditEvent(
            tenant.TenantId,
            AuditEventTypes.SubjectDeleted,
            AuditOutcomes.Success,
            null,
            externalId,
            requestId,
            clientIp,
            userAgent,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["erasure"] = "hard_delete"
            },
            _clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);

        return true;
    }
}
