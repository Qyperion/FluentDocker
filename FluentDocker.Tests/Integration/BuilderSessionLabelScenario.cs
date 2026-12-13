using FluentDocker.Builders;
using FluentDocker.Drivers;
using FluentDocker.Kernel;
using FluentDocker.Model.Drivers;
using FluentDocker.Testing.Core;
using Xunit;

namespace FluentDocker.Tests.Integration
{
  internal static class BuilderSessionLabelScenario
  {
    public static async Task VerifyParallelDockerContainersAsync(FluentDockerKernel kernel, string driverId, string image)
    {
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
      deadline.CancelAfter(TimeSpan.FromSeconds(45));
      var ct = deadline.Token;

      var prefix = $"fd-combined-{Guid.NewGuid():N}";
      var network = $"{prefix}-net";
      var first = $"{prefix}-first";
      var second = $"{prefix}-second";
      var after = $"{prefix}-after";
      var originalSession = SessionLabel.NewSessionId();
      var followingSession = SessionLabel.NewSessionId();
      var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var context = new DriverContext(driverId);
      var driver = kernel.SysCtl<IContainerDriver>(driverId);

      await using var networkResults = await new Builder().WithinDriver(driverId, kernel)
          .UseNetwork(n => n.WithName(network).RemoveOnDispose())
          .BuildAsync(cancellationToken: ct);

      var build = new Builder().WithinDriver(driverId, kernel).WithSessionLabels(originalSession)
          .UseParallelContainers(2,
              c => Configure(c, first).Wait((_, _) => WaitForRelease(firstEntered)),
              c => Configure(c, second).Wait((_, _) => WaitForRelease(secondEntered)))
          .WithSessionLabels(followingSession)
          .UseContainer(c => Configure(c, after))
          .BuildAsync(cancellationToken: ct);

      var overlap = await Record.ExceptionAsync(async () =>
      {
        await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert.Equal(new[] { first, second }, await FindBySessionAsync(originalSession));
        Assert.Empty(await FindBySessionAsync(followingSession));
      });
      release.SetResult();

      await using var results = await build;
      Assert.Null(overlap);
      Assert.Equal(new[] { first, second, after }, results.Containers.Select(c => c.Name));
      Assert.Equal(new[] { first, second }, await FindBySessionAsync(originalSession));
      Assert.Equal(new[] { after }, await FindBySessionAsync(followingSession));

      foreach (var container in results.Containers)
      {
        var inspected = await container.InspectAsync(ct);
        Assert.Equal(container.Name == after ? followingSession : originalSession, inspected.Config.Labels[SessionLabel.Key]);
        Assert.Equal("true", inspected.Config.Labels[SessionLabel.ManagedKey]);
        Assert.Equal("worker", inspected.Config.Labels["component"]);
      }

      IContainerBuilder Configure(IContainerBuilder container, string name) => container
          .UseImage(image).WithName(name).WithNetwork(network).WithCommand("sleep", "120").KeepRunning()
          .WithLabel(SessionLabel.Key, "manual").WithLabel("component", "worker");

      int WaitForRelease(TaskCompletionSource entered)
      {
        entered.TrySetResult();
        return release.Task.IsCompleted ? -1 : 25;
      }

      async Task<string[]> FindBySessionAsync(string sessionId)
      {
        var response = await driver.ListAsync(context, new ContainerListFilter
        {
          Network = network,
          Labels = { [SessionLabel.Key] = sessionId }
        }, ct);
        Assert.True(response.Success, response.Error);
        return response.Data.Select(c => c.Name.TrimStart('/')).Order(StringComparer.Ordinal).ToArray();
      }
    }

    public static async Task VerifyDockerVolumesAsync(FluentDockerKernel kernel, string driverId)
    {
      var ct = TestContext.Current.CancellationToken;
      var driver = kernel.SysCtl<IVolumeDriver>(driverId);
      var context = new DriverContext(driverId);
      var borrowed = $"fd-label-borrowed-{Guid.NewGuid():N}";
      var fresh = $"fd-label-fresh-{Guid.NewGuid():N}";
      var sessionId = SessionLabel.NewSessionId();
      var existing = await driver.CreateAsync(context, new VolumeCreateConfig
      {
        Name = borrowed,
        Driver = "local",
        Labels = { ["owner"] = "existing" }
      }, ct);
      Assert.True(existing.Success, existing.Error);

      try
      {
        var before = await driver.InspectAsync(context, borrowed, ct);
        Assert.True(before.Success, before.Error);
        Assert.Equal("existing", before.Data.Labels["owner"]);

        await using (var results = await new Builder().WithinDriver(driverId, kernel).WithSessionLabels(sessionId)
            .UseVolume(v => v.WithName(borrowed).UseDriver("local").WithLabel("owner", "new"))
            .UseVolume(v => v.WithName(fresh).RemoveOnDispose().WithLabel("owner", "new"))
            .BuildAsync(cancellationToken: ct))
        {
          Assert.Equal(new[] { borrowed, fresh }, results.Volumes.Select(v => v.Name));

          var created = await driver.InspectAsync(context, fresh, ct);
          Assert.True(created.Success, created.Error);
          Assert.Equal(sessionId, created.Data.Labels[SessionLabel.Key]);
          Assert.Equal("true", created.Data.Labels[SessionLabel.ManagedKey]);
          Assert.Equal("new", created.Data.Labels["owner"]);
        }

        var unchanged = await driver.InspectAsync(context, borrowed, ct);
        Assert.True(unchanged.Success, unchanged.Error);
        Assert.Equal(before.Data.Labels.OrderBy(label => label.Key), unchanged.Data.Labels.OrderBy(label => label.Key));

        var volumes = await driver.ListAsync(context, new VolumeListFilter { Name = fresh }, ct);
        Assert.True(volumes.Success, volumes.Error);
        Assert.DoesNotContain(volumes.Data, volume => volume.Name == fresh);
      }
      finally
      {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var borrowedRemoved = await driver.RemoveAsync(context, borrowed, cancellationToken: cleanup.Token);
        var remainingFresh = await driver.InspectAsync(context, fresh, cleanup.Token);
        if (remainingFresh.Success && remainingFresh.Data.Labels?.TryGetValue(SessionLabel.Key, out var owner) == true
            && owner == sessionId)
        {
          var freshRemoved = await driver.RemoveAsync(context, fresh, cancellationToken: cleanup.Token);
          Assert.True(freshRemoved.Success, freshRemoved.Error);
        }
        Assert.True(borrowedRemoved.Success, borrowedRemoved.Error);
      }
    }
  }
}
