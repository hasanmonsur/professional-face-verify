using System.Text.RegularExpressions;

namespace FaceVerify.Core.Security;

public static partial class InputRules
{
    public const int MaxExternalIdLength = 128;
    public const int MaxDisplayNameLength = 256;
    public const int MaxConsentVersionLength = 64;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:@/-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ExternalIdRegex();

    public static bool IsValidExternalId(string? externalId) =>
        !string.IsNullOrEmpty(externalId) && ExternalIdRegex().IsMatch(externalId);

    public static bool IsValidConsentVersion(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaxConsentVersionLength &&
        value.All(static c => !char.IsControl(c));

    public static string? NormalizeDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        var trimmed = displayName.Trim();
        return trimmed.Length > MaxDisplayNameLength ? trimmed[..MaxDisplayNameLength] : trimmed;
    }

    public static bool IsValidTenantName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length is > 0 and <= 128 &&
        name.All(static c => !char.IsControl(c));

    public static bool IsValidKeyName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length is > 0 and <= 128 &&
        name.All(static c => !char.IsControl(c));
}
