using FaceVerify.Infrastructure;
using FaceVerify.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FaceVerify.Tests;

public sealed class ConfigurationValidationTests
{
    [Fact]
    public void ValidBaselineConfiguration_Registers()
    {
        var exception = Record.Exception(() => Add(Baseline(), "Testing"));

        Assert.Null(exception);
    }

    [Fact]
    public void MatchThresholdOutsideConfiguredBounds_IsRejected()
    {
        var values = Baseline();
        values["Face:MatchThreshold"] = "0.95";

        Assert.Contains(
            "MatchThreshold",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Testing")).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidThresholdOrdering_IsRejected()
    {
        var values = Baseline();
        values["Face:MinThreshold"] = "0.5";
        values["Face:MaxThreshold"] = "0.4";

        Assert.Contains(
            "MinThreshold",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Testing")).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Face:Enrollment:MaxImages", "0")]
    [InlineData("Face:Enrollment:MinImages", "6")]
    [InlineData("Engine:Native:Workers", "0")]
    [InlineData("Engine:Native:QueueCapacityPerWorker", "0")]
    [InlineData("Engine:Native:QueueTimeoutMs", "-1")]
    [InlineData("Images:MaxBytes", "100")]
    [InlineData("Images:MaxWidth", "0")]
    [InlineData("Limits:RequestTimeoutSeconds", "0")]
    [InlineData("Storage:CommandTimeoutSeconds", "0")]
    [InlineData("Security:ApiKeyCacheSeconds", "-1")]
    [InlineData("Audit:BatchSize", "0")]
    [InlineData("Audit:VerificationSampleRate", "1.5")]
    public void InvalidTuningValues_AreRejected(string key, string value)
    {
        var values = Baseline();
        values[key] = value;

        Assert.Throws<InvalidOperationException>(() => Add(values, "Testing"));
    }

    [Fact]
    public void RateLimitsMustBePositiveWhenEnabled()
    {
        var values = Baseline();
        values["Limits:DisableRateLimiting"] = "false";
        values["Limits:VerifyRequestsPerSecond"] = "0";

        Assert.Throws<InvalidOperationException>(() => Add(values, "Testing"));
    }

    [Fact]
    public void UnsupportedStorageMode_IsRejected()
    {
        var values = Baseline();
        values["Storage:Mode"] = "Sqlite";

        Assert.Contains(
            "not supported",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Testing")).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingCurrentKekVersion_IsRejected()
    {
        var values = Baseline();
        values["Security:CurrentKekVersion"] = "2";

        Assert.Contains(
            "CurrentKekVersion",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Testing")).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void WrongKekLength_IsRejected()
    {
        var values = Baseline();
        values["Security:Keys:1"] = Convert.ToBase64String(new byte[16]);

        Assert.Contains(
            "32 bytes",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Testing")).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Production_RejectsMockEngine()
    {
        var values = Baseline();
        values["Storage:Mode"] = "Postgres";
        values["Engine:Mode"] = "Mock";
        values["ConnectionStrings:Postgres"] = "Host=localhost;Database=faceverify;Username=app;Password=test";
        values["Security:AdminKey"] = "";
        values["Security:AdminKeySha256"] = new string('a', 64);
        values["Security:AuditHmacBase64"] = TestSecrets.AuditHmacBase64;

        Assert.Contains(
            "mock",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Production")).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Production_RejectsPlaintextAdminKey()
    {
        var values = ProductionBaseline();
        values["Security:AdminKey"] = "plaintext-secret";
        values["Security:AdminKeySha256"] = "";

        Assert.Contains(
            "plaintext",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Production")).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Production_RequiresNativeTempDirectory()
    {
        var values = ProductionBaseline();
        values["Security:AdminKey"] = "";
        values["Security:AdminKeySha256"] = new string('a', 64);
        values["Engine:Native:TempDirectory"] = "";

        Assert.Contains(
            "TempDirectory",
            Assert.Throws<InvalidOperationException>(() => Add(values, "Production")).Message,
            StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> Baseline() => new(StringComparer.Ordinal)
    {
        ["Storage:Mode"] = "InMemory",
        ["Engine:Mode"] = "Mock",
        ["Engine:ModelId"] = "mock",
        ["Engine:EmbeddingDimension"] = "512",
        ["Engine:SupportsLiveness"] = "true",
        ["Engine:CommercialUseAcknowledged"] = "true",
        ["Security:Keys:1"] = TestSecrets.KeyBase64,
        ["Security:CurrentKekVersion"] = "1",
        ["Security:ApiKeyPepperBase64"] = TestSecrets.PepperBase64,
        ["Security:AuditHmacBase64"] = TestSecrets.AuditHmacBase64,
        ["Security:AdminKey"] = TestSecrets.AdminKey,
        ["Security:AdminKeySha256"] = "",
        ["Face:MatchThreshold"] = "0.35",
        ["Face:MinThreshold"] = "0.05",
        ["Face:MaxThreshold"] = "0.9",
        ["Limits:DisableRateLimiting"] = "true",
        ["Audit:Enabled"] = "false"
    };

    private static Dictionary<string, string?> ProductionBaseline()
    {
        var values = Baseline();
        values["Storage:Mode"] = "Postgres";
        values["Engine:Mode"] = "Native";
        values["Engine:Native:TempDirectory"] = "/tmp/faceverify";
        values["ConnectionStrings:Postgres"] = "Host=localhost;Database=faceverify;Username=app;Password=test";
        return values;
    }

    private static void Add(Dictionary<string, string?> values, string environment)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var services = new ServiceCollection();
        services.AddFaceVerifyInfrastructure(configuration, new TestHostEnvironment(environment));
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "FaceVerify.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
