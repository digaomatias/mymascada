using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MyMascada.WebAPI.OAuth;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Integration.Mcp;

public sealed class McpOAuthConfigurationTests
{
    [Theory]
    [InlineData("App:ApiBaseUrl")]
    [InlineData("App:FrontendUrl")]
    public void PublicUrlsAreRequiredOutsideLocalRuns(string missing)
    {
        var values = new Dictionary<string, string?>
        {
            ["App:ApiBaseUrl"] = "https://api.example.test", ["App:FrontendUrl"] = "https://app.example.test"
        };
        values[missing] = null;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Production");

        var act = () => McpOAuthUrls.From(configuration, environment);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{missing}*");
    }

    [Fact]
    public void UnreadableKeyFilesAreSetAsideAndReplaced()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mm-oauth-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(directory, "ring-a")));
            var (signing, _) = OAuthKeyStore.LoadOrCreate(directory, first);

            // A different key ring cannot decrypt the stored keys (e.g. a partial restore).
            var other = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(directory, "ring-b")));
            var (replacement, encryption) = OAuthKeyStore.LoadOrCreate(directory, other);

            replacement.KeyId.Should().NotBe(signing.KeyId);
            encryption.Key.Should().HaveCount(32);
            Directory.GetFiles(directory, "*.unreadable-*").Should().HaveCount(2);
            // The new keys are readable with the new ring from now on.
            OAuthKeyStore.LoadOrCreate(directory, other).Signing.KeyId.Should().Be(replacement.KeyId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
