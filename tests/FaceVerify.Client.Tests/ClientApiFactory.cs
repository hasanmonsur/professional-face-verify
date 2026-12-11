extern alias ApiHost;

using FaceVerify.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FaceVerify.Client.Tests;

/// <summary>
/// Hosts the real FaceVerify API in memory so the client tests exercise the actual HTTP contract
/// (multipart parsing, auth, the error envelope) instead of a hand-written stub.
/// </summary>
public sealed class ClientApiFactory : WebApplicationFactory<ApiHost::Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Mode"] = "InMemory",
                ["Storage:AutoMigrate"] = "false",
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
                ["Face:RequireLivenessOnVerify"] = "false",
                ["Face:Enrollment:MinImages"] = "1",
                ["Face:Enrollment:MaxImages"] = "5",
                ["Face:Enrollment:RequireLiveness"] = "false",
                ["Face:Enrollment:MinPairwiseSimilarity"] = "0.5",
                ["Limits:DisableRateLimiting"] = "true",
                ["Audit:Enabled"] = "false",
                ["Logging:LogLevel:Default"] = "Warning"
            });
        });
    }
}
