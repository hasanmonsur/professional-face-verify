using System.Text;

namespace FaceVerify.Core.Security;

/// <summary>
/// Associated data binds a ciphertext to its tenant, subject, engine and transform version.
/// A copied or tampered row therefore fails authentication instead of decrypting.
/// </summary>
public static class TemplateAad
{
    public static byte[] Build(Guid tenantId, string externalId, string engineId, int transformVersion)
    {
        // externalId is stable across re-enrollment, unlike the surrogate subject id.
        var value = $"{tenantId:N}|{externalId.Length}:{externalId}|{engineId}|{transformVersion}";
        return Encoding.UTF8.GetBytes(value);
    }
}
