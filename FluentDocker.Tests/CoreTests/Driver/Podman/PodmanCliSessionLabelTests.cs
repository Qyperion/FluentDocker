using System.Text.Json;
using FluentDocker.Drivers;
using FluentDocker.Drivers.Podman.Cli.Components;
using FluentDocker.Model.Drivers;
using FluentDocker.Testing.Core;
using FluentDocker.Tests.Mocks;
using Xunit;

namespace FluentDocker.Tests.CoreTests.Driver.Podman
{
  [Trait("Category", "Unit")]
  public class PodmanCliSessionLabelTests
  {
    [Theory]
    [InlineData("test run")]
    [InlineData("run \"quoted\" \\ path")]
    public async Task NetworkCreate_PreservesSessionLabelAsOneArgument(string sessionId)
    {
      var context = new DriverContext("podman");
      var driver = new PodmanCliNetworkDriver(PodmanArgvFixture.CreateResolver());
      driver.Initialize(context);
      var result = await driver.CreateAsync(context, new NetworkCreateConfig
      {
        Name = "test-network",
        Labels = SessionLabel.CreateLabels(sessionId)
      }, TestContext.Current.CancellationToken);

      Assert.True(result.Success, result.Error);
      AssertSessionLabel(result.Data.Id, sessionId);
    }

    [Theory]
    [InlineData("test run")]
    [InlineData("run \"quoted\" \\ path")]
    public async Task VolumeCreate_PreservesSessionLabelAsOneArgument(string sessionId)
    {
      var context = new DriverContext("podman");
      var driver = new PodmanCliVolumeDriver(PodmanArgvFixture.CreateResolver());
      driver.Initialize(context);
      var result = await driver.CreateAsync(context, new VolumeCreateConfig
      {
        Name = "test-volume",
        Labels = SessionLabel.CreateLabels(sessionId)
      }, TestContext.Current.CancellationToken);

      Assert.True(result.Success, result.Error);
      AssertSessionLabel(result.Data.Name, sessionId);
    }

    private static void AssertSessionLabel(string output, string sessionId)
    {
      var args = JsonSerializer.Deserialize<string[]>(output)!;
      var labels = args.Select((arg, index) => (arg, index))
          .Where(item => item.arg == "--label").Select(item => args[item.index + 1]);
      Assert.Contains($"{SessionLabel.Key}={sessionId}", labels);
    }
  }
}
