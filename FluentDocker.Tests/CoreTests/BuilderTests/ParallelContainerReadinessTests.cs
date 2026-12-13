using System.Collections.Concurrent;
using FluentDocker.Builders;
using FluentDocker.Drivers;
using FluentDocker.Model.Containers;
using FluentDocker.Model.Drivers;
using FluentDocker.Model.Networks;
using FluentDocker.Model.Volumes;
using FluentDocker.Services;
using FluentDocker.Testing.Core;
using FluentDocker.Tests.Mocks;
using Moq;
using Xunit;

namespace FluentDocker.Tests.CoreTests.BuilderTests
{
  [Trait("Category", "Unit")]
  public class ParallelContainerReadinessTests : MockKernelTestBase, IAsyncLifetime
  {
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private readonly ConcurrentQueue<string> _calls = new();

    public async ValueTask InitializeAsync()
    {
      await InitializeMockKernelAsync();
      MockPack.SetupContainerInspect(running: true).SetupContainerStop();
      MockPack.ContainerDriver
          .Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<ContainerCreateConfig>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, ContainerCreateConfig config, CancellationToken _) =>
          {
            _calls.Enqueue($"create:{config.Name}");
            return CommandResponse<ContainerCreateResult>.Ok(new ContainerCreateResult { Id = config.Name });
          });
      MockPack.ContainerDriver
          .Setup(d => d.StartAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, CancellationToken _) =>
          {
            _calls.Enqueue($"start:{id}");
            return CommandResponse<Unit>.Ok(Unit.Default);
          });
      MockPack.ContainerDriver
          .Setup(d => d.RemoveAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), true, false, It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, bool _, bool _, CancellationToken token) =>
          {
            token.ThrowIfCancellationRequested();
            _calls.Enqueue($"remove:{id}");
            return CommandResponse<Unit>.Ok(Unit.Default);
          });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectsNonPositiveParallelism(int limit)
    {
      Assert.Throws<ArgumentOutOfRangeException>("maxParallelism",
          () => ScopedBuilder().UseParallelContainers(limit, Container("first")));
    }

    [Fact]
    public void RejectsMissingConfigurators()
    {
      var builder = ScopedBuilder();
      Assert.Throws<ArgumentNullException>("containers", () => builder.UseParallelContainers(1, null!));
      Assert.Throws<ArgumentException>("containers", () => builder.UseParallelContainers(1));
      Assert.Throws<ArgumentException>("containers", () => builder.UseParallelContainers(1, Container("first"), null!));
    }

    [Theory]
    [InlineData("exception")]
    [InlineData("link")]
    [InlineData("links")]
    public async Task RejectingAGroupRegistersNoneOfItsContainers(string failure)
    {
      var builder = ScopedBuilder();
      var error = new InvalidOperationException("configuration failed");
      var exception = Record.Exception(() => builder.UseParallelContainers(2, Container("first"), c =>
      {
        c.UseImage("alpine");
        switch (failure)
        {
          case "exception": throw error;
          case "link": c.WithLink("first"); break;
          case "links": c.WithLinks("first", "another"); break;
        }
      }));

      if (failure == "exception")
        Assert.Same(error, exception);
      else
        Assert.Contains("UseContainer", Assert.IsType<ArgumentException>(exception).Message, StringComparison.Ordinal);

      await using var results = await builder.BuildAsync(cancellationToken: TestToken);
      Assert.Empty(results.Containers);
      Assert.Empty(_calls);
    }

    [Fact]
    public async Task StartsInOrderAndBoundsReadinessWhilePreservingResultAndHookOrder()
    {
      var gates = new Dictionary<string, ReadinessGate>(StringComparer.Ordinal)
      {
        ["first"] = new(), ["second"] = new(), ["third"] = new()
      };
      SetLogReadiness((id, token) => gates[id].WaitAsync(token));
      MockPack.ContainerDriver
          .Setup(d => d.CopyToAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<string>(), "/setup", It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, string _, string _, CancellationToken _) =>
          {
            _calls.Enqueue($"copy:{id}");
            return CommandResponse<Unit>.Ok(Unit.Default);
          });
      MockPack.ContainerDriver
          .Setup(d => d.ExecAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<ExecConfig>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, ExecConfig config, CancellationToken _) =>
          {
            _calls.Enqueue($"{config.Command[0]}:{id}");
            return CommandResponse<ExecResult>.Ok(new ExecResult());
          });

      var setupFile = Path.GetTempFileName();
      try
      {
        var builder = ScopedBuilder()
            .UseContainer(c => c.UseImage("alpine").WithName("before").Wait((_, _) =>
            {
              _calls.Enqueue("wait:before");
              return -1;
            }))
            .UseParallelContainers(2, gates.Keys.Select(name => (Action<IContainerBuilder>)(c => c
                .UseImage("alpine").WithName(name).CopyToOnStart(setupFile, "/setup")
                .WaitForLogMessage("ready")
                .Wait((_, _) =>
                {
                  _calls.Enqueue($"wait2:{name}");
                  return -1;
                })
                .ExecuteOnRunning("exec1", "exec2"))).ToArray())
            .UseContainer(Container("after"));

        var build = builder.BuildAsync(cancellationToken: TestToken);
        try
        {
          await Task.WhenAll(gates["first"].Entered.Task, gates["second"].Entered.Task).WaitAsync(Deadline, TestToken);
          Assert.False(gates["third"].Entered.Task.IsCompleted);
          Assert.Equal(new[]
          {
            "create:before", "start:before", "wait:before",
            "create:first", "start:first", "create:second", "start:second", "create:third", "start:third"
          }, _calls.Take(9));

          gates["second"].Release.SetResult();
          await gates["third"].Entered.Task.WaitAsync(Deadline, TestToken);
          Assert.Contains("exec2:second", _calls);
          Assert.DoesNotContain("exec2:first", _calls);
          Assert.DoesNotContain("create:after", _calls);
        }
        finally
        {
          foreach (var gate in gates.Values)
            gate.Release.TrySetResult();
          await build.WaitAsync(Deadline, TestToken);
        }

        await using var results = await build;
        Assert.Equal(new[] { "before", "first", "second", "third", "after" }, results.Containers.Select(c => c.Id));
        foreach (var id in gates.Keys)
        {
          Assert.Equal(new[] { $"create:{id}", $"start:{id}", $"copy:{id}", $"wait1:{id}", $"wait2:{id}", $"exec1:{id}", $"exec2:{id}" },
              _calls.Where(call => call.EndsWith($":{id}", StringComparison.Ordinal)));
          Assert.True(Array.IndexOf(_calls.ToArray(), $"exec2:{id}") < Array.IndexOf(_calls.ToArray(), "create:after"));
        }
      }
      finally
      {
        File.Delete(setupFile);
      }
    }

    [Fact]
    public async Task SerialGroupsAndDriverScopesKeepTheirBoundariesAcrossBuilds()
    {
      var (secondKernel, secondPack) = await MockKernelBuilderExtensions.CreateWithMockDriverAsync("another");
      await using var other = secondKernel;
      secondPack.SetupContainerCreate("fourth").SetupContainerStart().SetupContainerInspect(running: true);
      var builder = ScopedBuilder()
          .UseParallelContainers(1, LoggedContainer("first"), LoggedContainer("second"))
          .UseParallelContainers(2, LoggedContainer("third"))
          .WithinDriver("another", other)
          .UseParallelContainers(1, LoggedContainer("fourth"));

      for (var run = 0; run < 2; run++)
      {
        _calls.Clear();
        await using var results = await builder.BuildAsync(cancellationToken: TestToken);
        Assert.Equal(new[] { DriverId, "another" }, results.Scopes.Select(s => s.DriverId));
        Assert.Equal(new[] { "first", "second", "third", "fourth" }, results.Containers.Select(c => c.Id));
        Assert.Equal(new[]
        {
          "create:first", "start:first", "create:second", "start:second", "wait:first", "wait:second",
          "create:third", "start:third", "wait:third", "wait:fourth"
        }, _calls);
      }
    }

    [Fact]
    public void BuildUsesTheSameGroupExecution()
    {
      using var results = ScopedBuilder().UseParallelContainers(1, LoggedContainer("first"), LoggedContainer("second")).Build();
      Assert.Equal(new[] { "first", "second" }, results.Containers.Select(c => c.Id));
      Assert.Equal(new[] { "create:first", "start:first", "create:second", "start:second", "wait:first", "wait:second" }, _calls);
    }

    [Fact]
    public async Task OrdinaryContainersFinishReadinessBeforeCreatingTheNext()
    {
      await using var results = await ScopedBuilder().UseContainer(LoggedContainer("first")).UseContainer(LoggedContainer("second"))
          .BuildAsync(cancellationToken: TestToken);
      Assert.Equal(new[] { "create:first", "start:first", "wait:first", "create:second", "start:second", "wait:second" }, _calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondProvisioningFailureRollsBackInReverseOrder(bool failOnStart)
    {
      var error = new InvalidOperationException("second container failed");
      if (failOnStart)
        MockPack.ContainerDriver.Setup(d => d.StartAsync(It.IsAny<DriverContext>(), "second", It.IsAny<CancellationToken>())).ThrowsAsync(error);
      else
        MockPack.ContainerDriver.Setup(d => d.CreateAsync(It.IsAny<DriverContext>(),
            It.Is<ContainerCreateConfig>(c => c.Name == "second"), It.IsAny<CancellationToken>())).ThrowsAsync(error);

      MockPack.SetupNetworkList().SetupNetworkCreate("owned-net");
      var createdVolume = new Volume { Name = "owned-vol" };
      MockPack.VolumeDriver
          .Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<VolumeCreateConfig>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, VolumeCreateConfig config, CancellationToken _) =>
          {
            createdVolume.Labels = config.Labels;
            return CommandResponse<VolumeCreateResult>.Ok(new VolumeCreateResult { Name = config.Name });
          });
      MockPack.NetworkDriver
          .Setup(d => d.RemoveAsync(It.IsAny<DriverContext>(), "owned-net", It.IsAny<CancellationToken>()))
          .Callback(() => _calls.Enqueue("remove:network"))
          .ReturnsAsync(CommandResponse<Unit>.Ok(Unit.Default));
      MockPack.VolumeDriver
          .Setup(d => d.InspectAsync(It.IsAny<DriverContext>(), "owned-vol", It.IsAny<CancellationToken>()))
          .ReturnsAsync(CommandResponse<Volume>.Ok(createdVolume));
      MockPack.VolumeDriver
          .Setup(d => d.RemoveAsync(It.IsAny<DriverContext>(), "owned-vol", false, It.IsAny<CancellationToken>()))
          .Callback(() => _calls.Enqueue("remove:volume"))
          .ReturnsAsync(CommandResponse<Unit>.Ok(Unit.Default));

      var builder = ScopedBuilder()
          .WithSessionLabels("rollback-session")
          .UseNetwork(n => n.WithName("owned-net").RemoveOnDispose())
          .UseVolume(v => v.WithName("owned-vol").RemoveOnDispose())
          .UseParallelContainers(2, LoggedContainer("first"), LoggedContainer("second"));

      Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync(cancellationToken: TestToken)));
      Assert.Equal("rollback-session", createdVolume.Labels[SessionLabel.Key]);
      Assert.DoesNotContain(_calls, call => call.StartsWith("wait:", StringComparison.Ordinal));
      var removals = _calls.Where(call => call.StartsWith("remove:", StringComparison.Ordinal));
      Assert.Equal(failOnStart
          ? new[] { "remove:second", "remove:first", "remove:volume", "remove:network" }
          : new[] { "remove:first", "remove:volume", "remove:network" }, removals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProvisioningCancellationPreservesCallerTokenWhenTheDriverReturnsFailure(bool cancelOnStart)
    {
      using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
      if (cancelOnStart)
      {
        MockPack.ContainerDriver.Setup(d => d.StartAsync(It.IsAny<DriverContext>(), "second", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
              cancellation.Cancel();
              return CommandResponse<Unit>.Fail("canceled");
            });
      }
      else
      {
        MockPack.ContainerDriver.Setup(d => d.CreateAsync(It.IsAny<DriverContext>(),
            It.Is<ContainerCreateConfig>(c => c.Name == "second"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
              cancellation.Cancel();
              return CommandResponse<ContainerCreateResult>.Fail("canceled");
            });
      }

      var builder = ScopedBuilder().UseParallelContainers(2, LoggedContainer("first"), LoggedContainer("second"));
      var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
          () => builder.BuildAsync(cancellationToken: cancellation.Token));

      Assert.Equal(cancellation.Token, failure.CancellationToken);
      Assert.Equal(cancelOnStart ? new[] { "remove:second", "remove:first" } : new[] { "remove:first" },
          _calls.Where(call => call.StartsWith("remove:", StringComparison.Ordinal)));
      Assert.DoesNotContain(_calls, call => call.StartsWith("wait:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailureOrCancellationDrainsStartedReadinessBeforeRollback(bool cancelBuild, bool cancelDuringDrain)
    {
      var first = new ReadinessGate();
      var second = new ReadinessGate();
      var secondCanceled = NewGate();
      var allowSecondExit = NewGate();
      using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
      SetLogReadiness(async (id, token) =>
      {
        if (id == "first")
          await first.WaitAsync(token);
        if (id == "second")
        {
          try
          {
            await second.WaitAsync(token);
          }
          catch (OperationCanceledException)
          {
            secondCanceled.SetResult();
            await allowSecondExit.Task.WaitAsync(Deadline, TestToken);
            _calls.Enqueue("exit:second");
            throw;
          }
        }
      });
      var error = new InvalidOperationException("readiness failed");
      var builder = ScopedBuilder().UseParallelContainers(2,
          c => c.UseImage("alpine").WithName("first").WaitForLogMessage("ready").Wait((_, _) => throw error),
          c => c.UseImage("alpine").WithName("second").WaitForLogMessage("ready"),
          c => c.UseImage("alpine").WithName("third").WaitForLogMessage("ready"));

      var build = builder.BuildAsync(cancellationToken: cancellation.Token);
      Exception? failure;
      try
      {
        await Task.WhenAll(first.Entered.Task, second.Entered.Task).WaitAsync(Deadline, TestToken);
        if (cancelBuild)
          await cancellation.CancelAsync();
        else
          first.Release.SetResult();

        await secondCanceled.Task.WaitAsync(Deadline, TestToken);
        if (cancelDuringDrain)
          await cancellation.CancelAsync();

        Assert.False(build.IsCompleted);
        Assert.DoesNotContain(_calls, call => call.StartsWith("remove:", StringComparison.Ordinal));
        Assert.DoesNotContain("wait1:third", _calls);
      }
      finally
      {
        allowSecondExit.TrySetResult();
        first.Release.TrySetResult();
        second.Release.TrySetResult();
        failure = await Record.ExceptionAsync(() => build.WaitAsync(Deadline, TestToken));
      }

      if (cancelBuild)
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
      else
        Assert.Same(error, failure);

      Assert.Equal(new[] { "exit:second", "remove:third", "remove:second", "remove:first" },
          _calls.Where(call => call.StartsWith("remove:", StringComparison.Ordinal) || call == "exit:second"));
      Assert.DoesNotContain("wait1:third", _calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedContainersRunReadinessWithoutRerunningCreationHooks(bool running)
    {
      MockPack.SetupContainerList(new Container { Name = "borrowed", Id = "borrowed" }).SetupContainerInspect(running: running);
      var builder = ScopedBuilder().UseParallelContainers(2,
          c => c.UseImage("alpine").WithName("borrowed").ReuseIfExists().KeepRunning().KeepContainer()
              .CopyToOnStart("missing-file", "/setup").ExecuteOnRunning("unexpected").Wait((_, _) =>
              {
                _calls.Enqueue("wait:borrowed");
                return -1;
              }));

      await using (var results = await builder.BuildAsync(cancellationToken: TestToken))
      {
        var result = Assert.Single(results.Containers);
        Assert.Equal("borrowed", result.Id);
        Assert.Equal(ServiceRunningState.Running, result.State);
      }

      Assert.Equal(running ? new[] { "wait:borrowed" } : new[] { "start:borrowed", "wait:borrowed" }, _calls);
      MockPack.ContainerDriver.Verify(d => d.ExecAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<ExecConfig>(),
          It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackProtectsBorrowedResourcesAndPreservesTheBuildFailure(bool volumeAppearedDuringCreate)
    {
      MockPack.SetupContainerList(new Container { Name = "borrowed", Id = "borrowed" })
          .SetupNetworkList(new Network { Name = "borrowed", Id = "borrowed" })
          .SetupVolumeCreate("borrowed");
      MockPack.VolumeDriver
          .Setup(d => d.ListAsync(It.IsAny<DriverContext>(), It.IsAny<VolumeListFilter>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync(CommandResponse<IList<Volume>>.Ok(volumeAppearedDuringCreate ? [] : [new Volume { Name = "borrowed" }]));
      MockPack.VolumeDriver
          .Setup(d => d.InspectAsync(It.IsAny<DriverContext>(), "borrowed", It.IsAny<CancellationToken>()))
          .ReturnsAsync(CommandResponse<Volume>.Ok(new Volume { Name = "borrowed", Labels = [] }));
      MockPack.ContainerDriver
          .Setup(d => d.RemoveAsync(It.IsAny<DriverContext>(), "owned", true, false, It.IsAny<CancellationToken>()))
          .ThrowsAsync(new InvalidOperationException("rollback failed"));
      var error = new InvalidOperationException("readiness failed");
      var builder = ScopedBuilder()
          .UseNetwork(n => n.WithName("borrowed"))
          .UseVolume(v => v.WithName("borrowed").RemoveOnDispose())
          .UseParallelContainers(2,
              c => c.UseImage("alpine").WithName("borrowed").ReuseIfExists().Wait((_, _) => throw error),
              Container("owned"));

      Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync(cancellationToken: TestToken)));
      MockPack.ContainerDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "owned", true, false, It.IsAny<CancellationToken>()), Times.Once);
      MockPack.ContainerDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "borrowed", It.IsAny<bool>(),
          It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
      MockPack.NetworkDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "borrowed", It.IsAny<CancellationToken>()), Times.Never);
      MockPack.VolumeDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), "borrowed", It.IsAny<bool>(),
          It.IsAny<CancellationToken>()), Times.Never);
    }

    private Builder ScopedBuilder() => new Builder().WithinDriver(DriverId, Kernel);

    private static Action<IContainerBuilder> Container(string name) => c => c.UseImage("alpine").WithName(name);

    private Action<IContainerBuilder> LoggedContainer(string name) => c => c.UseImage("alpine").WithName(name).Wait((_, _) =>
    {
      _calls.Enqueue($"wait:{name}");
      return -1;
    });

    private void SetLogReadiness(Func<string, CancellationToken, Task> wait)
    {
      MockPack.ContainerDriver
          .Setup(d => d.GetLogsAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), false, null, false, It.IsAny<CancellationToken>()))
          .Returns(async (DriverContext _, string id, bool _, int? _, bool _, CancellationToken token) =>
          {
            _calls.Enqueue($"wait1:{id}");
            await wait(id, token);
            return CommandResponse<string>.Ok("ready");
          });
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ReadinessGate
    {
      public TaskCompletionSource Entered { get; } = NewGate();
      public TaskCompletionSource Release { get; } = NewGate();

      public async Task WaitAsync(CancellationToken token)
      {
        Entered.SetResult();
        await Release.Task.WaitAsync(token);
      }
    }
  }
}
