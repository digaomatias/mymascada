using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MyMascada.WebAPI.Extensions;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Integration.Mcp;

public sealed class McpEnablementTests
{
    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Production", null, false)]
    [InlineData("Staging", null, false)]
    [InlineData("Production", "true", true)]
    [InlineData("Development", "false", false)]
    public void EndpointIsOptInOutsideDevelopment(string environmentName, string? setting, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:Enabled"] = setting })
            .Build();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);

        McpServiceExtensions.IsEnabled(configuration, environment).Should().Be(expected);
    }
}
