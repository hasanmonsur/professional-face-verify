using FaceVerify.Core.Security;

namespace FaceVerify.Tests;

public sealed class InputRulesTests
{
    [Theory]
    [InlineData("user-1")]
    [InlineData("a")]
    [InlineData("A.b_c:d@e/f-g")]
    [InlineData("subject/region/123")]
    public void ValidExternalIds_AreAccepted(string externalId)
        => Assert.True(InputRules.IsValidExternalId(externalId));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-leading")]
    [InlineData(".leading")]
    [InlineData("has space")]
    [InlineData("has#hash")]
    public void InvalidExternalIds_AreRejected(string? externalId)
        => Assert.False(InputRules.IsValidExternalId(externalId));

    [Fact]
    public void ExternalId_EnforcesMaximumLength()
    {
        Assert.True(InputRules.IsValidExternalId(new string('a', InputRules.MaxExternalIdLength)));
        Assert.False(InputRules.IsValidExternalId(new string('a', InputRules.MaxExternalIdLength + 1)));
    }

    [Fact]
    public void ConsentVersion_RequiresNonBlankBoundedText()
    {
        Assert.True(InputRules.IsValidConsentVersion("v1"));
        Assert.True(InputRules.IsValidConsentVersion(new string('a', InputRules.MaxConsentVersionLength)));
        Assert.False(InputRules.IsValidConsentVersion(null));
        Assert.False(InputRules.IsValidConsentVersion("   "));
        Assert.False(InputRules.IsValidConsentVersion("v1\n"));
        Assert.False(InputRules.IsValidConsentVersion(new string('a', InputRules.MaxConsentVersionLength + 1)));
    }

    [Fact]
    public void DisplayName_IsTrimmedTruncatedOrDropped()
    {
        Assert.Equal("Jane Doe", InputRules.NormalizeDisplayName("  Jane Doe  "));
        Assert.Null(InputRules.NormalizeDisplayName(null));
        Assert.Null(InputRules.NormalizeDisplayName("   "));
        Assert.Equal(
            InputRules.MaxDisplayNameLength,
            InputRules.NormalizeDisplayName(new string('x', InputRules.MaxDisplayNameLength + 50))!.Length);
    }

    [Fact]
    public void TenantAndKeyNames_RequireNonBlankBoundedText()
    {
        Assert.True(InputRules.IsValidTenantName(" Acme Corp "));
        Assert.True(InputRules.IsValidKeyName("bootstrap"));
        Assert.False(InputRules.IsValidTenantName(null));
        Assert.False(InputRules.IsValidTenantName("   "));
        Assert.False(InputRules.IsValidKeyName("bad\u0001name"));
        Assert.False(InputRules.IsValidTenantName(new string('x', 129)));
        Assert.False(InputRules.IsValidKeyName(new string('x', 129)));
    }
}

public sealed class ScopesTests
{
    [Fact]
    public void Normalize_TrimsDeduplicatesSortsAndDropsUnknownScopes()
    {
        var normalized = Scopes.Normalize(
            [Scopes.Verify, " subjects:read ", Scopes.Verify, "unknown", "", "   "]);

        Assert.Equal([Scopes.SubjectsRead, Scopes.Verify], normalized);
    }

    [Fact]
    public void Normalize_HandlesNull()
        => Assert.Empty(Scopes.Normalize(null));

    [Fact]
    public void IsValid_RecognizesOnlyKnownScopes()
    {
        Assert.All(Scopes.All, static scope => Assert.True(Scopes.IsValid(scope)));
        Assert.False(Scopes.IsValid("admin"));
        Assert.Equal(3, Scopes.All.Length);
    }
}
