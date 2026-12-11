namespace FaceVerify.Core.Security;

public static class Scopes
{
    public const string SubjectsWrite = "subjects:write";
    public const string SubjectsRead = "subjects:read";
    public const string Verify = "verify";

    public static readonly string[] All = [SubjectsWrite, SubjectsRead, Verify];

    public static bool IsValid(string scope) => scope is SubjectsWrite or SubjectsRead or Verify;

    public static string[] Normalize(IEnumerable<string>? scopes)
    {
        if (scopes is null)
        {
            return [];
        }

        return scopes
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .Where(IsValid)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();
    }
}
