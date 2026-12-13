using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentDocker.Drivers;
using FluentDocker.Model.Common;
using FluentDocker.Model.Drivers;
using Moq;
using Xunit;

namespace FluentDocker.Tests.CoreTests.BuilderTests
{
  public partial class BuilderContainerTests
  {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_CollectsArtifactsAndRemovesConfiguredVolumesForCreatedContainer(bool cancel)
    {
      const string containerId = "created";
      const string logContent = "Build diagnostics";
      const string archiveContent = "Container archive";

      var ct = TestContext.Current.CancellationToken;
      using var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);

      var builder = ExistingContainer(true);
      MockPack.SetupContainerCreate(containerId).SetupNetworkList();

      var error = new InvalidOperationException("later operation failed");
      MockPack.NetworkDriver
          .Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<NetworkCreateConfig>(),
              It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, NetworkCreateConfig _, CancellationToken token) =>
          {
            if (cancel)
              buildCancellation.Cancel();

            token.ThrowIfCancellationRequested();
            throw error;
          });

      var calls = new List<(string Operation, string Id)>();
      MockPack.ContainerDriver
          .Setup(d => d.CopyFromAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), "/app/log",
              It.IsAny<string>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, string _, string destination, CancellationToken token) =>
          {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(destination, logContent);
            calls.Add(("copy", id));
            return CommandResponse<Unit>.Ok(Unit.Default);
          });

      MockPack.ContainerDriver
          .Setup(d => d.ExportAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<string>(),
              It.IsAny<CancellationToken>()))
          .ReturnsAsync((DriverContext _, string id, string destination, CancellationToken token) =>
          {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(destination, archiveContent);
            calls.Add(("export", id));
            return CommandResponse<Unit>.Ok(Unit.Default);
          });

      MockPack.ContainerDriver
          .Setup(d => d.RemoveAsync(It.IsAny<DriverContext>(), It.IsAny<string>(), It.IsAny<bool>(),
              It.IsAny<bool>(), It.IsAny<CancellationToken>()))
          .Callback((DriverContext _, string id, bool _, bool _, CancellationToken token) =>
          {
            token.ThrowIfCancellationRequested();
            calls.Add(("remove", id));
          })
          .ReturnsAsync(CommandResponse<Unit>.Ok(Unit.Default));

      var directory = Directory.CreateTempSubdirectory("fluentdocker-rollback-");
      var logPath = Path.Combine(directory.FullName, "container.log");
      var archivePath = Path.Combine(directory.FullName, "container.tar");

      try
      {
        builder.UseContainer(c => c
                .UseImage("nginx")
                .CopyFromOnDispose("/app/log", logPath)
                .ExportOnDispose(archivePath)
                .DeleteVolumeOnDispose())
            .UseContainer(c => c
                .UseImage("nginx")
                .WithName("web")
                .ReuseIfExists()
                .CopyFromOnDispose("/app/log", logPath)
                .ExportOnDispose(archivePath))
            .UseNetwork(n => n.WithName("unavailable"));

        var failure = await Record.ExceptionAsync(async () =>
        {
          await using var result = await builder.BuildAsync(cancellationToken: buildCancellation.Token);
        });

        if (cancel)
          Assert.Equal(buildCancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
        else
          Assert.Same(error, failure);

        Assert.Equal(new[] { ("copy", containerId), ("export", containerId), ("remove", containerId) }, calls);
        Assert.Equal(logContent, await File.ReadAllTextAsync(logPath, ct));
        Assert.Equal(archiveContent, await File.ReadAllTextAsync(archivePath, ct));

        MockPack.ContainerDriver.Verify(d => d.RemoveAsync(It.IsAny<DriverContext>(), containerId,
            true, true, It.IsAny<CancellationToken>()), Times.Once);
        MockPack.ContainerDriver.Verify(d => d.StopAsync(It.IsAny<DriverContext>(), "existing",
            It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
      }
      finally
      {
        File.Delete(logPath);
        File.Delete(archivePath);
        directory.Delete();
      }
    }

    [Fact]
    public async Task Rollback_CleanupTimeoutBoundsASynchronousExportHook()
    {
      var builder = ExistingContainer(true);
      MockPack.SetupContainerCreate("created").SetupNetworkList();

      var error = new InvalidOperationException("later operation failed");
      MockPack.NetworkDriver
          .Setup(d => d.CreateAsync(It.IsAny<DriverContext>(), It.IsAny<NetworkCreateConfig>(),
              It.IsAny<CancellationToken>()))
          .ThrowsAsync(error);

      var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

      builder.UseContainer(c => c.UseImage("nginx").ExportOnDispose("ignored.tar", _ =>
          {
            hookEntered.SetResult();
            releaseHook.Task.GetAwaiter().GetResult();
            return false;
          }))
          .UseNetwork(n => n.WithName("unavailable"));

      var ct = TestContext.Current.CancellationToken;
      var build = Task.Run(() => builder.BuildAsync(
          cleanupTimeout: TimeSpan.FromSeconds(1), cancellationToken: ct), ct);

      try
      {
        await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => build.WaitAsync(TimeSpan.FromSeconds(4), ct));
        Assert.Same(error, failure);
      }
      finally
      {
        releaseHook.SetResult();
        await Record.ExceptionAsync(() => build);
      }
    }
  }
}
