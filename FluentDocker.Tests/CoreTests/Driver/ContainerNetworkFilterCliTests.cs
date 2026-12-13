using System.Text.Json;
using FluentDocker.Drivers;
using FluentDocker.Drivers.Podman.Cli.Components;
using FluentDocker.Model.Drivers;
using FluentDocker.Tests.CoreTests.Driver.Docker;
using FluentDocker.Tests.Mocks;
using Xunit;

namespace FluentDocker.Tests.CoreTests.Driver
{
  [Trait("Category", "Unit")]
  public class ContainerNetworkFilterCliTests
  {
    private const string FullId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static DriverContext Context => new("argv");

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "app-net")]
    [InlineData(true, "app-net")]
    [InlineData(false, FullId)]
    [InlineData(true, FullId)]
    [InlineData(false, "two words")]
    [InlineData(true, "two words")]
    public async Task ListAsync_PassesNetworkAndLabelAsSeparateCliFilters(bool podman, string? network)
    {
      var driver = CreateDriver(podman);
      var response = await driver.ListAsync(Context, new ContainerListFilter
      {
        All = true,
        Network = network,
        Labels = { ["role"] = "worker" }
      }, TestContext.Current.CancellationToken);

      Assert.True(response.Success, response.Error);
      var argv = JsonSerializer.Deserialize<string[]>(Assert.Single(response.Data).Name)!;
      Assert.Equal("ps", argv[0]);
      Assert.Contains("-a", argv);
      var filters = argv.Select((arg, index) => (arg, index))
          .Where(item => item.arg == "--filter").Select(item => argv[item.index + 1]).Order();
      Assert.Equal(string.IsNullOrEmpty(network)
          ? new[] { "label=role=worker" }
          : new[] { "label=role=worker", $"network={network}" }, filters);
      Assert.Equal(string.IsNullOrEmpty(network) ? 6 : 8, argv.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListAsync_PreservesCliNetworkFilterFailure(bool podman)
    {
      var response = await CreateDriver(podman).ListAsync(Context, new ContainerListFilter
      {
        Network = "fixture-network-error"
      }, TestContext.Current.CancellationToken);

      Assert.False(response.Success);
      Assert.Contains("engine rejected the network filter", response.Error, StringComparison.Ordinal);
    }

    private static IContainerDriver CreateDriver(bool podman)
    {
      if (!podman)
        return DockerCliContainerDriverTests.CreateArgvDriver();

      var driver = new PodmanCliContainerDriver(PodmanArgvFixture.CreateResolver());
      driver.Initialize(Context);
      return driver;
    }
  }
}
