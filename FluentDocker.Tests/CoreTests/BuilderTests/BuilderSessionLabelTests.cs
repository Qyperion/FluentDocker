using System.Globalization;
using FluentDocker.Builders;
using FluentDocker.Drivers;
using FluentDocker.Model.Containers;
using FluentDocker.Model.Drivers;
using FluentDocker.Testing.Core;
using FluentDocker.Tests.Mocks;
using Moq;
using Xunit;

namespace FluentDocker.Tests.CoreTests.BuilderTests
{
  [Trait("Category", "Unit")]
  public class BuilderSessionLabelTests : MockKernelTestBase, IAsyncLifetime
  {
    private const string CustomLabel = "component";
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private readonly List<(string Driver, string Resource, Dictionary<string, string> Labels)> _creates = [];

    public async ValueTask InitializeAsync()
    {
      await InitializeMockKernelAsync();
      CaptureCreates(MockPack);
    }

    [Fact]
    public void WithSessionLabels_RejectsNull()
    {
      Assert.Throws<ArgumentNullException>("sessionId", () => new Builder().WithSessionLabels(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    public void WithSessionLabels_RejectsBlankSessionIds(string sessionId)
    {
      Assert.Throws<ArgumentException>("sessionId", () => new Builder().WithSessionLabels(sessionId));
    }

    [Fact]
    public async Task WithSessionLabels_AffectsOnlyLaterDeclarationsAndReplacesReservedLabels()
    {
      var builder = new Builder().WithinDriver(DriverId, Kernel);
      AddResources(builder, "manual");
      Assert.Same(builder, builder.WithSessionLabels("first"));
      AddResources(builder, "first");
      builder.WithSessionLabels("second");
      AddResources(builder, "second");

      var beforeBuild = DateTime.UtcNow;
      await using var results = await builder.BuildAsync(cancellationToken: TestToken);
      var afterBuild = DateTime.UtcNow;

      foreach (var name in new[] { "manual-container", "manual-network", "manual-volume" })
      {
        var labels = Assert.Single(_creates, c => c.Resource == name).Labels;
        Assert.Equal("manual-session", labels[SessionLabel.Key]);
        Assert.Equal("manual-date", labels[SessionLabel.CreatedAtKey]);
        Assert.Equal("false", labels[SessionLabel.ManagedKey]);
        Assert.Equal("worker", labels[CustomLabel]);
      }

      foreach (var session in new[] { "first", "second" })
      {
        foreach (var kind in new[] { "container", "network", "volume" })
        {
          var labels = Assert.Single(_creates, c => c.Resource == $"{session}-{kind}").Labels;
          AssertSessionLabels(labels, session, beforeBuild, afterBuild);
        }
      }
    }

    [Fact]
    public async Task WithSessionLabels_ParallelGroupsCaptureTheSessionAtDeclaration()
    {
      var builder = new Builder().WithinDockerCli(DriverId, Kernel);
      builder.UseParallelContainers(1, c => Configure(c, "manual"))
          .WithSessionLabels("first")
          .UseParallelContainers(2,
              c =>
              {
                Configure(c, "first-a");
                builder.WithSessionLabels("between");
              },
              c => Configure(c, "first-b"))
          .UseContainer(c => Configure(c, "between"))
          .WithSessionLabels("second")
          .UseParallelContainers(2, c => Configure(c, "second-a"), c => Configure(c, "second-b"));

      var beforeBuild = DateTime.UtcNow;
      await using var results = await builder.BuildAsync(cancellationToken: TestToken);
      var afterBuild = DateTime.UtcNow;

      Assert.Equal(new[] { "manual", "first-a", "first-b", "between", "second-a", "second-b" },
          results.Containers.Select(c => c.Id));
      var manualLabels = Assert.Single(_creates, c => c.Resource == "manual").Labels;
      Assert.Equal("manual-session", manualLabels[SessionLabel.Key]);
      Assert.False(manualLabels.ContainsKey(SessionLabel.ManagedKey));
      foreach (var (container, session) in new[]
      {
        ("first-a", "first"), ("first-b", "first"), ("between", "between"),
        ("second-a", "second"), ("second-b", "second")
      })
      {
        var labels = Assert.Single(_creates, c => c.Resource == container).Labels;
        AssertSessionLabels(labels, session, beforeBuild, afterBuild);
      }

      static void Configure(IContainerBuilder container, string name) => container
          .UseImage("alpine").WithName(name).WithLabel(SessionLabel.Key, "manual-session").WithLabel(CustomLabel, "worker");
    }

    [Fact]
    public async Task WithSessionLabels_FlowsAcrossDriverScopesAndRecreatesLabelDictionariesOnEveryBuild()
    {
      var (secondary, pack) = await MockKernelBuilderExtensions.CreateWithMockDriverAsync("another");
      await using var ownedSecondary = secondary;
      CaptureCreates(pack);
      var builder = new Builder().WithSessionLabels("original").WithinDriver(DriverId, Kernel);
      AddResources(builder, "primary");
      builder.WithinDriver("another", secondary);
      AddResources(builder, "secondary");
      builder.WithSessionLabels("later").WithinDriver(DriverId, Kernel);
      AddResources(builder, "updated");

      var firstStart = DateTime.UtcNow;
      using (var first = builder.Build())
        Assert.Equal(9, first.All.Count);

      var firstEnd = DateTime.UtcNow;
      var firstCreates = _creates.ToArray();
      _creates.Clear();
      foreach (var created in firstCreates)
      {
        var primary = created.Resource.StartsWith("primary-", StringComparison.Ordinal);
        var updated = created.Resource.StartsWith("updated-", StringComparison.Ordinal);
        Assert.Equal(primary || updated ? DriverId : "another", created.Driver);
        AssertSessionLabels(created.Labels, updated ? "later" : "original", firstStart, firstEnd);
        created.Labels[CustomLabel] = "changed by driver";
      }

      var secondStart = DateTime.UtcNow;
      await using var second = await builder.BuildAsync(cancellationToken: TestToken);
      var secondEnd = DateTime.UtcNow;
      Assert.Equal(9, _creates.Count);
      foreach (var created in _creates)
      {
        var previous = Assert.Single(firstCreates, c => c.Resource == created.Resource);
        Assert.NotSame(previous.Labels, created.Labels);
        AssertSessionLabels(created.Labels, previous.Labels[SessionLabel.Key], secondStart, secondEnd);
      }
    }

    [Fact]
    public async Task WithSessionLabels_PreservesTypedBuilderChainingAndAppliesToTheirResources()
    {
      var cli = new Builder().WithinDockerCli(DriverId, Kernel);
      var api = new Builder().WithinDockerApi(DriverId, Kernel);
      var podman = new Builder().WithinPodmanCli(DriverId, Kernel);
      Assert.Same(cli, cli.WithSessionLabels("cli").UseVolume(v => v.WithName("cli")));
      Assert.Same(api, api.WithSessionLabels("api").UseVolume(v => v.WithName("api")));
      Assert.Same(podman, podman.WithSessionLabels("podman").UseVolume(v => v.WithName("podman")));

      await using var cliResults = await cli.BuildAsync(cancellationToken: TestToken);
      await using var apiResults = await api.BuildAsync(cancellationToken: TestToken);
      await using var podmanResults = await podman.BuildAsync(cancellationToken: TestToken);

      Assert.Equal(new[] { "cli", "api", "podman" }, _creates.Select(c => c.Labels[SessionLabel.Key]));
    }

    [Fact]
    public async Task WithSessionLabels_DoesNotRecreateOrRemoveBorrowedContainersAndNetworks()
    {
      MockPack.SetupContainerList(new Container { Id = "borrowed-container", Name = "worker" });
      MockPack.SetupNetworkList(new Network { Id = "borrowed-network", Name = "network" });
      var builder = new Builder().WithinDriver(DriverId, Kernel).WithSessionLabels("caller")
          .UseContainer(c => c.UseImage("alpine").WithName("worker").ReuseIfExists().KeepContainer().KeepRunning())
          .UseNetwork(n => n.WithName("network"));

      await using (var results = await builder.BuildAsync(cancellationToken: TestToken))
      {
        Assert.Equal("borrowed-container", Assert.Single(results.Containers).Id);
        Assert.Equal("borrowed-network", Assert.Single(results.Networks).Id);
      }

      Assert.Empty(_creates);
      MockPack.ContainerDriver.Verify(d => d.StartAsync(It.IsAny<DriverContext>(), "borrowed-container",
          It.IsAny<CancellationToken>()), Times.Never);
      MockPack.ContainerDriver.Verify(d => d.StopAsync(It.IsAny<DriverContext>(), "borrowed-container",
          It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
      MockPack.ContainerDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "borrowed-container", It.IsAny<bool>(),
          It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
      MockPack.NetworkDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "borrowed-network",
          It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Topology_UsesSessionLabelsOnlyWithExplicitBuilderOptIn(bool optIn)
    {
      var options = new DockerResourceOptions { SessionId = "test-session", EnableSessionLabels = true };
      await using var topology = new TopologyResource(Kernel, builder =>
      {
        if (optIn)
          builder.WithSessionLabels(options.SessionId);

        builder.UseVolume(v => v.WithName("topology-volume"))
            .UseNetwork(n => n.WithName("topology-network"))
            .UseContainer(c => c.UseImage("alpine").WithName("topology-container"));
      }, options);

      await topology.InitializeAsync(TestToken);
      Assert.Equal(3, _creates.Count);
      foreach (var created in _creates)
      {
        if (optIn)
          Assert.Equal(options.SessionId, created.Labels[SessionLabel.Key]);
        else
          Assert.True(created.Labels == null || created.Labels.Count == 0);
      }
    }

    private static void AddResources(Builder builder, string prefix)
    {
      builder.UseContainer(c => c.UseImage("alpine").WithName($"{prefix}-container")
              .WithLabel(SessionLabel.Key, "manual-session").WithLabel(SessionLabel.CreatedAtKey, "manual-date")
              .WithLabel(SessionLabel.ManagedKey, "false").WithLabel(CustomLabel, "worker"))
          .UseNetwork(n => n.WithName($"{prefix}-network")
              .WithLabel(SessionLabel.Key, "manual-session").WithLabel(SessionLabel.CreatedAtKey, "manual-date")
              .WithLabel(SessionLabel.ManagedKey, "false").WithLabel(CustomLabel, "worker"))
          .UseVolume(v => v.WithName($"{prefix}-volume")
              .WithLabel(SessionLabel.Key, "manual-session").WithLabel(SessionLabel.CreatedAtKey, "manual-date")
              .WithLabel(SessionLabel.ManagedKey, "false").WithLabel(CustomLabel, "worker"));
    }

    private static void AssertSessionLabels(
        Dictionary<string, string> labels, string sessionId, DateTime beforeBuild, DateTime afterBuild)
    {
      Assert.Equal(sessionId, labels[SessionLabel.Key]);
      Assert.Equal("true", labels[SessionLabel.ManagedKey]);
      Assert.Equal("worker", labels[CustomLabel]);
      var timestamp = DateTime.ParseExact(labels[SessionLabel.CreatedAtKey], "o",
          CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
      Assert.Equal(DateTimeKind.Utc, timestamp.Kind);
      Assert.InRange(timestamp, beforeBuild, afterBuild);
    }

    private void CaptureCreates(MockDriverPack pack)
    {
      pack.SetupContainerStart().SetupContainerInspect(running: true).SetupContainerStop().SetupContainerRemove().SetupNetworkList();
      pack.ContainerDriver.Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<ContainerCreateConfig>(),
              It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext context, ContainerCreateConfig config, CancellationToken _) =>
          {
            _creates.Add((context.DriverId, config.Name, config.Labels));
            return CommandResponse<ContainerCreateResult>.Ok(new ContainerCreateResult { Id = config.Name });
          });
      pack.NetworkDriver.Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<NetworkCreateConfig>(),
              It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext context, NetworkCreateConfig config, CancellationToken _) =>
          {
            _creates.Add((context.DriverId, config.Name, config.Labels));
            return CommandResponse<NetworkCreateResult>.Ok(new NetworkCreateResult { Id = config.Name });
          });
      pack.VolumeDriver.Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<VolumeCreateConfig>(),
              It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext context, VolumeCreateConfig config, CancellationToken _) =>
          {
            _creates.Add((context.DriverId, config.Name, config.Labels));
            return CommandResponse<VolumeCreateResult>.Ok(new VolumeCreateResult { Name = config.Name });
          });
    }
  }
}
