using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentDocker.Services;
using FluentDocker.Services.Impl;
using Microsoft.Extensions.Logging;

namespace FluentDocker.Model.Kernel
{
  /// <summary>
  /// Represents a build scope (kernel + driver).
  /// All operations within a scope use the same kernel and driver.
  /// </summary>
  /// <remarks>
  /// Creates a new build scope.
  /// </remarks>
  /// <param name="kernel">The kernel instance</param>
  /// <param name="driverId">The driver identifier</param>
  public class BuildScope(global::FluentDocker.Kernel.FluentDockerKernel kernel, string driverId)
  {
    private readonly List<IServiceAsync> _results = [];
    private readonly List<ContainerService> _createdContainers = [];
    private readonly List<Func<CancellationToken, Task>> _rollback = [];
    private readonly ILogger<BuildScope> _logger = kernel.LoggerFactory.CreateLogger<BuildScope>();

    /// <summary>
    /// Gets the kernel for this scope.
    /// </summary>
    public global::FluentDocker.Kernel.FluentDockerKernel Kernel { get; } = kernel;

    /// <summary>
    /// Gets the driver ID for this scope.
    /// </summary>
    public string DriverId { get; } = driverId;

    /// <summary>
    /// Gets the results (services) for this scope.
    /// </summary>
    public IReadOnlyList<IServiceAsync> Results => _results;

    /// <summary>
    /// Adds a result to this scope.
    /// </summary>
    /// <param name="service">Service to add</param>
    public void AddResult(IServiceAsync service)
    {
      if (service != null)
      {
        _results.Add(service);
      }
    }

    internal void TrackContainer(ContainerService service) => _createdContainers.Add(service);

    internal void TrackRollback(Func<CancellationToken, Task> cleanup) => _rollback.Add(cleanup);

    internal void RecordLinkedStart(string id)
    {
      // Linked containers may start in a different order than they were created.
      var index = _createdContainers.FindIndex(container => container.Id == id);
      if (index < 0)
        return;

      var container = _createdContainers[index];
      _createdContainers.RemoveAt(index);
      _createdContainers.Add(container);
    }

    internal void ClearRollback()
    {
      _createdContainers.Clear();
      _rollback.Clear();
    }

    internal async Task RollbackAsync(CancellationToken cancellationToken)
    {
      // Containers can depend on networks, volumes and pods in this scope.
      for (var index = _createdContainers.Count - 1; index >= 0 && !cancellationToken.IsCancellationRequested; index--)
        await TryRollbackAsync(_createdContainers[index].RollbackBuildAsync, cancellationToken).ConfigureAwait(false);

      for (var index = _rollback.Count - 1; index >= 0 && !cancellationToken.IsCancellationRequested; index--)
        await TryRollbackAsync(_rollback[index], cancellationToken).ConfigureAwait(false);

      ClearRollback();
      _results.Clear();
    }

    private async Task TryRollbackAsync(Func<CancellationToken, Task> cleanup, CancellationToken cancellationToken)
    {
      try
      {
        // Lifecycle hooks can run synchronously before returning a task.
        var task = Task.Run(() => cleanup(cancellationToken), cancellationToken);
        await task.WaitAsync(cancellationToken).ConfigureAwait(false);
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "BuildScope async disposal failed");
      }
    }

    /// <summary>
    /// Disposes all services in this scope asynchronously.
    /// </summary>
    /// <param name="cancellationToken">
    /// Optional token that bounds the total cleanup time.
    /// When cancelled, remaining service disposals are abandoned.
    /// </param>
    public async Task DisposeAllAsync(CancellationToken cancellationToken = default)
    {
      foreach (var service in _results)
      {
        try
        {
          var task = service is IAsyncDisposable asyncDisposable
              ? asyncDisposable.DisposeAsync().AsTask()
              : Task.Run(() => service.Dispose(), CancellationToken.None);
          await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "BuildScope async disposal failed");
        }
      }
      _results.Clear();
    }

    /// <summary>
    /// Disposes all services in this scope synchronously.
    /// </summary>
    public void DisposeAll()
    {
      foreach (var service in _results)
      {
        try
        {
          service.Dispose();
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "BuildScope sync disposal failed");
        }
      }
      _results.Clear();
    }
  }
}
