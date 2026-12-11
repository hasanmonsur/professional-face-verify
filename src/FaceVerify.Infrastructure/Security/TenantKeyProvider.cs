using System.Security.Cryptography;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;

namespace FaceVerify.Infrastructure.Security;

public sealed class TenantKeyProvider : ITenantKeyProvider
{
    private readonly ITenantRepository _tenants;
    private readonly IKeyProtector _protector;

    public TenantKeyProvider(ITenantRepository tenants, IKeyProtector protector)
    {
        _tenants = tenants;
        _protector = protector;
    }

    public async Task<TenantKeys> GetAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (tenant is null)
        {
            throw FaceVerifyException.NotFound();
        }

        if (!string.Equals(tenant.Status, TenantStatus.Active, StringComparison.Ordinal))
        {
            throw FaceVerifyException.Forbidden("Tenant is not active.");
        }

        byte[]? dek = null;
        byte[]? transform = null;
        try
        {
            dek = _protector.Unwrap(new WrappedKey(tenant.WrappedDek, tenant.DekNonce, tenant.DekTag, tenant.KekVersion));
            transform = _protector.Unwrap(new WrappedKey(
                tenant.WrappedTransformKey,
                tenant.TransformNonce,
                tenant.TransformTag,
                tenant.KekVersion));

            if (dek.Length != CryptoConstants.KeySizeBytes || transform.Length != CryptoConstants.KeySizeBytes)
            {
                throw new CryptographicException("Tenant key material has an invalid length.");
            }

            var keys = new TenantKeys(tenant.Id, dek, transform, tenant.TransformVersion, tenant.KekVersion);
            dek = null;
            transform = null;
            return keys;
        }
        catch (Exception ex)
        {
            if (dek is not null)
            {
                CryptographicOperations.ZeroMemory(dek);
            }

            if (transform is not null)
            {
                CryptographicOperations.ZeroMemory(transform);
            }

            if (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException)
            {
                throw FaceVerifyException.Internal(
                    ErrorCodes.InternalError,
                    "Tenant key material could not be unwrapped.",
                    ex);
            }

            throw;
        }
    }
}
