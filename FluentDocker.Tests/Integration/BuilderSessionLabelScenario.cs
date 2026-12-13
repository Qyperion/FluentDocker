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
