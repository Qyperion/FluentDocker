using FluentDocker.Drivers;
using FluentDocker.Kernel;
using FluentDocker.Model.Drivers;
using Xunit;

namespace FluentDocker.Tests.Integration
{
  internal static class ContainerNetworkFilterScenario
  {
    public static async Task VerifyAsync(FluentDockerKernel kernel, string driverId, string image)
    {
      var ct = TestContext.Current.CancellationToken;
      var context = new DriverContext(driverId);
      var containers = kernel.SysCtl<IContainerDriver>(driverId);
      var networks = kernel.SysCtl<INetworkDriver>(driverId);
      var name = $"fd-network-filter-{Guid.NewGuid():N}";
      var network = await networks.CreateAsync(context, new NetworkCreateConfig { Name = name, Driver = "bridge" }, ct);
      Assert.True(network.Success, network.Error);
      var createdContainers = new List<string>();

      try
      {
        var inspected = await networks.InspectAsync(context, name, ct);
        Assert.True(inspected.Success, inspected.Error);
        var networkId = inspected.Data.Id;
        Assert.False(string.IsNullOrWhiteSpace(networkId));
        Assert.NotEqual(name, networkId);

        var attached = await StartContainerAsync("attached", labeled: true, name);
        var attachedWithoutLabel = await StartContainerAsync("other", labeled: false, name);
        await StartContainerAsync("outside", labeled: true, networkMode: null);

        var expected = new[] { $"{name}-attached", $"{name}-other" };
        Assert.Equal(expected, await QueryAsync(name));
        Assert.Equal(expected, await QueryAsync(networkId));
        Assert.Equal(new[] { $"{name}-attached" }, await QueryAsync(networkId, labeled: true));

        var disconnected = await networks.DisconnectAsync(context, networkId, attached, cancellationToken: ct);
        Assert.True(disconnected.Success, disconnected.Error);
        Assert.Equal(new[] { $"{name}-other" }, await QueryAsync(name));
        Assert.Empty(await QueryAsync(networkId, labeled: true));

        var stopped = await containers.StopAsync(context, attachedWithoutLabel, timeout: 1, cancellationToken: ct);
        Assert.True(stopped.Success, stopped.Error);
        Assert.Empty(await QueryAsync(name));

        // The supported engines match the saved network membership when stopped containers are included.
        Assert.Equal(new[] { $"{name}-other" }, await QueryAsync(name, all: true));
        Assert.Equal(new[] { $"{name}-other" }, await QueryAsync(networkId, all: true));
      }
      finally
      {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var errors = new List<string>();
        foreach (var containerId in createdContainers)
        {
          var removed = await containers.RemoveAsync(context, containerId, force: true, cancellationToken: cleanup.Token);
          if (!removed.Success)
            errors.Add(removed.Error);
        }

        var networkRemoved = await networks.RemoveAsync(context, name, cleanup.Token);
        if (!networkRemoved.Success)
          errors.Add(networkRemoved.Error);

        Assert.Empty(errors);
      }

      async Task<string> StartContainerAsync(string suffix, bool labeled, string? networkMode)
      {
        var config = new ContainerCreateConfig
        {
          Name = $"{name}-{suffix}",
          Image = image,
          NetworkMode = networkMode,
          Command = ["sleep", "120"]
        };
        if (labeled)
          config.Labels = new Dictionary<string, string> { ["fluentdocker.network-test"] = name };

        var created = await containers.CreateAsync(context, config, ct);
        Assert.True(created.Success, created.Error);
        var id = created.Data.Id;
        createdContainers.Add(id);

        var start = await containers.StartAsync(context, id, ct);
        Assert.True(start.Success, start.Error);
        return id;
      }

      async Task<string[]> QueryAsync(string networkFilter, bool labeled = false, bool all = false)
      {
        var filter = new ContainerListFilter { Network = networkFilter, All = all };
        if (labeled)
          filter.Labels["fluentdocker.network-test"] = name;

        var list = await containers.ListAsync(context, filter, ct);
        Assert.True(list.Success, list.Error);
        return list.Data.Select(container => container.Name.TrimStart('/')).Order(StringComparer.Ordinal).ToArray();
      }
    }
  }
}
