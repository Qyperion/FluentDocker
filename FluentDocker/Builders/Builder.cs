using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FluentDocker.Common;
using FluentDocker.Kernel;
using FluentDocker.Model.Drivers;
using FluentDocker.Model.Kernel;
using FluentDocker.Services;
using FluentDocker.Services.Impl;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FluentDocker.Builders
{
  /// <summary>
  /// v3.0.0 async builder with WithinDriver() scoping and terminal BuildAsync().
  /// For type-safe driver-specific APIs, use <see cref="WithinDockerCli"/>,
  /// <see cref="WithinDockerApi"/>, or <see cref="WithinPodmanCli"/>.
  /// </summary>
  public class Builder : IBuilder
  {
    private FluentDockerKernel _currentKernel;
    private string _currentDriverId;
    private string _sessionId;
    private readonly List<BuildOperation> _operations = [];

    /// <summary>
    /// Creates a new builder.
    /// </summary>
    public Builder()
    {
    }

    #region Driver Scoping

    /// <summary>
    /// Establishes a driver scope for subsequent operations (generic, any driver).
    /// Prefer <see cref="WithinDockerCli"/>, <see cref="WithinDockerApi"/>,
    /// or <see cref="WithinPodmanCli"/> for type-safe access to driver-specific features.
    /// </summary>
    /// <param name="driverId">Driver identifier</param>
    /// <param name="kernel">Kernel instance (reuses previous if null)</param>
    public Builder WithinDriver(string driverId, FluentDockerKernel kernel = null)
    {
      SetScope(driverId, kernel);
      return this;
    }

    /// <summary>
    /// Establishes a Docker CLI driver scope with type-safe access to Compose.
    /// </summary>
    /// <param name="driverId">Driver identifier</param>
    /// <param name="kernel">Kernel instance (reuses previous if null)</param>
    public DockerCliFluentBuilder WithinDockerCli(
        string driverId, FluentDockerKernel kernel = null)
    {
      SetScope(driverId, kernel);
      return new DockerCliFluentBuilder(this);
    }

    /// <summary>
    /// Establishes a Docker API driver scope.
    /// </summary>
    /// <param name="driverId">Driver identifier</param>
    /// <param name="kernel">Kernel instance (reuses previous if null)</param>
    public DockerApiFluentBuilder WithinDockerApi(
        string driverId, FluentDockerKernel kernel = null)
    {
      SetScope(driverId, kernel);
      return new DockerApiFluentBuilder(this);
    }

    /// <summary>
    /// Establishes a Podman CLI driver scope with type-safe access to pods.
    /// </summary>
    /// <param name="driverId">Driver identifier</param>
    /// <param name="kernel">Kernel instance (reuses previous if null)</param>
    public PodmanCliFluentBuilder WithinPodmanCli(
        string driverId, FluentDockerKernel kernel = null)
    {
      SetScope(driverId, kernel);
      return new PodmanCliFluentBuilder(this);
    }

    #endregion

    #region Common Operations

    /// <summary>
    /// Applies the standard session labels to subsequently declared containers, networks and volumes
    /// when they are created. A parallel group captures one session ID at declaration.
    /// The setting carries across driver scopes.
    /// </summary>
    /// <param name="sessionId">Non-empty ID of the resource session.</param>
    public Builder WithSessionLabels(string sessionId)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
      _sessionId = sessionId;
      return this;
    }

    /// <summary>
    /// Adds a container operation to the current scope.
    /// </summary>
    public Builder UseContainer(Action<IContainerBuilder> configure)
    {
      ValidateScope();
      var builder = new ContainerBuilder(_currentKernel, _currentDriverId, _sessionId);
      configure(builder);
      _operations.Add(new BuildOperation(_currentKernel, _currentDriverId, async (scope, deferred, ct) =>
      {
        var service = await CreateAndStartContainerAsync(builder, scope, ct).ConfigureAwait(false);
        if (builder.HasLinks)
          deferred.Add(token => builder.RunPostStartAsync(service, runHooksForReuse: true, token));
        else
          await builder.RunPostStartAsync(service, runHooksForReuse: true, ct).ConfigureAwait(false);

        AddContainerResult(scope, service);
      }));
      return this;
    }

    /// <summary>
    /// Adds a group of independent containers. Containers are created and started in declaration
    /// order before their post-start setup and readiness run with the specified concurrency limit.
    /// </summary>
    /// <param name="maxParallelism">Maximum number of concurrent post-start chains. Must be positive.</param>
    /// <param name="containers">One or more container configurations. Linked containers require <see cref="UseContainer"/>.</param>
    public Builder UseParallelContainers(int maxParallelism, params Action<IContainerBuilder>[] containers)
    {
      ValidateScope();
      ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxParallelism);
      ArgumentNullException.ThrowIfNull(containers);
      if (containers.Length == 0 || Array.Exists(containers, configure => configure == null))
        throw new ArgumentException("Provide at least one non-null container configurator.", nameof(containers));

      var kernel = _currentKernel;
      var driverId = _currentDriverId;
      var sessionId = _sessionId;
      var builders = new ContainerBuilder[containers.Length];
      for (var i = 0; i < containers.Length; i++)
      {
        var builder = new ContainerBuilder(kernel, driverId, sessionId);
        containers[i](builder);
        if (builder.HasLinks)
          throw new ArgumentException("Use UseContainer for linked containers.", nameof(containers));

        builder.Validate();
        builders[i] = builder;
      }

      _operations.Add(new BuildOperation(kernel, driverId,
          (scope, _, ct) => ExecuteParallelContainersAsync(builders, maxParallelism, scope, ct)));
      return this;
    }

    /// <summary>
    /// Adds a network operation to the current scope.
    /// </summary>
    public Builder UseNetwork(Action<INetworkBuilder> configure)
    {
      ValidateScope();
      var builder = new NetworkBuilder(_currentKernel, _currentDriverId, _sessionId);
      configure(builder);
      AddOperation(async (scope, ct) => scope.AddResult(await builder.ExecuteAsync(scope, ct).ConfigureAwait(false)));
      return this;
    }

    /// <summary>
    /// Adds a volume operation to the current scope.
    /// </summary>
    public Builder UseVolume(Action<IVolumeBuilder> configure)
    {
      ValidateScope();
      var builder = new VolumeBuilder(_currentKernel, _currentDriverId, _sessionId);
      configure(builder);
      AddOperation(async (scope, ct) => scope.AddResult(await builder.ExecuteAsync(scope, ct).ConfigureAwait(false)));
      return this;
    }

    /// <summary>
    /// Adds a compose operation. Requires the Docker CLI driver.
    /// Prefer using <see cref="DockerCliFluentBuilder.UseCompose"/> via
    /// <see cref="WithinDockerCli"/> for type-safe access.
    /// </summary>
    public Builder UseCompose(Action<IComposeBuilder> configure)
    {
      ValidateScope();
      var builder = new ComposeBuilder(_currentKernel, _currentDriverId);
      configure(builder);
      AddOperation(async (scope, ct) => scope.AddResult(await builder.ExecuteAsync(scope, ct).ConfigureAwait(false)));
      return this;
    }

    /// <summary>
    /// Adds a pod operation. Requires the Podman CLI driver.
    /// Prefer using <see cref="PodmanCliFluentBuilder.UsePod"/> via
    /// <see cref="WithinPodmanCli"/> for type-safe access.
    /// </summary>
    public Builder UsePod(Action<IPodBuilder> configure)
    {
      ValidateScope();
      var builder = new PodBuilder(_currentKernel, _currentDriverId);
      configure(builder);
      AddOperation(async (scope, ct) => scope.AddResult(await builder.ExecuteAsync(scope, ct).ConfigureAwait(false)));
      return this;
    }

    /// <summary>
    /// Adds an image build operation to the current scope.
    /// </summary>
    public Builder UseImage(string imageName, Action<DockerfileBuilder> configure)
    {
      ValidateScope();
      var imageBuilder = new ImageBuilder(_currentKernel, _currentDriverId, imageName);
      var dockerfileBuilder = imageBuilder.From();
      configure(dockerfileBuilder);
      AddOperation(async (scope, ct) =>
          scope.AddResult((IServiceAsync)await imageBuilder.ExecuteAsync(ct).ConfigureAwait(false)));
      return this;
    }

    #endregion

    #region Terminal

    /// <summary>
    /// TERMINAL - Builds all operations synchronously.
    /// </summary>
    public BuildResults Build()
    {
      return Task.Run(() => BuildAsync()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// TERMINAL - Builds all operations asynchronously.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the build.</param>
    /// <param name="cleanupTimeout">
    /// Maximum time allowed for cleanup on build failure.
    /// Defaults to 120 seconds.
    /// </param>
    public async Task<BuildResults> BuildAsync(
        TimeSpan? cleanupTimeout = null,
        CancellationToken cancellationToken = default)
    {
      var effectiveCleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(120);
      var scopes = new Dictionary<(FluentDockerKernel, string), BuildScope>();
      var groupedOps = _operations.GroupBy(op => (op.Kernel, op.DriverId));

      try
      {
        foreach (var group in groupedOps)
        {
          var key = group.Key;
          var scope = new BuildScope(key.Kernel, key.DriverId);
          scopes[key] = scope;

          var deferred = new List<Func<CancellationToken, Task>>();
          foreach (var operation in group)
          {
            cancellationToken.ThrowIfCancellationRequested();
            await operation.ExecuteAsync(scope, deferred, cancellationToken).ConfigureAwait(false);
          }

          await StartContainersWithLinksAsync(scope, cancellationToken).ConfigureAwait(false);

          // Run deferred setup and readiness after all linked containers have started.
          foreach (var complete in deferred)
            await complete(cancellationToken).ConfigureAwait(false);
        }
      }
      catch (Exception ex)
      {
        (_currentKernel?.LoggerFactory ?? NullLoggerFactory.Instance)
            .CreateLogger<Builder>()
            .LogError(ex, "Builder build failed");
        // Clean up all services created so far to prevent resource leaks.
        // Use a bounded timeout so cleanup cannot hang indefinitely when the daemon is unhealthy.
        using var cleanupCts = new CancellationTokenSource(effectiveCleanupTimeout);

        foreach (var scope in scopes.Values.Reverse())
          await scope.RollbackAsync(cleanupCts.Token).ConfigureAwait(false);

        throw;
      }

      foreach (var scope in scopes.Values)
        scope.ClearRollback();

      return new BuildResults([.. scopes.Values]);
    }

    #endregion

    #region Private

    private void SetScope(string driverId, FluentDockerKernel kernel)
    {
      _currentKernel = kernel ?? _currentKernel ?? throw new InvalidOperationException(
          "Kernel required in first WithinDriver() call. " +
          "Provide a kernel or create one with FluentDockerKernel.Create().BuildAsync()");

      _currentDriverId = driverId;
    }

    private void AddOperation(Func<BuildScope, CancellationToken, Task> executeAsync)
    {
      _operations.Add(new BuildOperation(_currentKernel, _currentDriverId, (scope, _, ct) => executeAsync(scope, ct)));
    }

    private static async Task<ContainerService> CreateAndStartContainerAsync(
        ContainerBuilder builder, BuildScope scope, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var service = await builder.CreateOrReuseAsync(cancellationToken).ConfigureAwait(false);
      if (!service.IsReused)
        scope.TrackContainer(service);

      await builder.StartAsync(service, cancellationToken).ConfigureAwait(false);
      return service;
    }

    private static async Task ExecuteParallelContainersAsync(
        IReadOnlyList<ContainerBuilder> builders, int maxParallelism, BuildScope scope, CancellationToken cancellationToken)
    {
      var services = new ContainerService[builders.Count];
      try
      {
        for (var i = 0; i < builders.Count; i++)
          services[i] = await CreateAndStartContainerAsync(builders[i], scope, cancellationToken).ConfigureAwait(false);
      }
      catch (DriverException ex) when (cancellationToken.IsCancellationRequested)
      {
        // Some drivers report a canceled create or start as a command failure.
        throw new OperationCanceledException("Container provisioning was canceled.", ex, cancellationToken);
      }

      await RunParallelPostStartAsync(builders, services, maxParallelism, cancellationToken).ConfigureAwait(false);

      foreach (var service in services)
        AddContainerResult(scope, service);
    }

    private static async Task RunParallelPostStartAsync(
        IReadOnlyList<ContainerBuilder> builders, IReadOnlyList<ContainerService> services, int maxParallelism,
        CancellationToken cancellationToken)
    {
      ExceptionDispatchInfo firstFailure = null;
      try
      {
        await Parallel.ForEachAsync(Enumerable.Range(0, builders.Count), new ParallelOptions
        {
          MaxDegreeOfParallelism = maxParallelism,
          CancellationToken = cancellationToken,
          TaskScheduler = TaskScheduler.Default
        }, async (index, token) =>
        {
          if (Volatile.Read(ref firstFailure) != null)
            return;

          try
          {
            await builders[index].RunPostStartAsync(services[index], runHooksForReuse: false, token).ConfigureAwait(false);
          }
          catch (Exception ex)
          {
            var failure = cancellationToken.IsCancellationRequested
                ? new OperationCanceledException("Container readiness was canceled.", ex, cancellationToken)
                : ex;
            Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(failure), null);
            throw;
          }
        }).ConfigureAwait(false);
      }
      catch
      {
        // The workers have drained. Preserve the first fault even if the caller canceled in the meantime.
        firstFailure?.Throw();
        throw;
      }
    }

    private static void AddContainerResult(BuildScope scope, ContainerService service)
    {
      // Preserve removal hooks for containers that reached the build results.
      service.RunRemovalHooksOnRollback = true;
      scope.AddResult(service);
    }

    private static async Task StartContainersWithLinksAsync(
        BuildScope scope, CancellationToken cancellationToken)
    {
      var containers = scope.Results.OfType<ContainerService>().ToList();
      var pending = containers
          .Where(c => c.DeferredStartLinks != null)
          .GroupBy(c => c.Id, StringComparer.Ordinal)
          .ToList();

      if (pending.Count == 0)
        return;

      var idsByLinkTarget = pending
          .SelectMany(group => group
              .Where(c => !string.IsNullOrEmpty(c.Name))
              .Select(c => c.Name.TrimStart('/'))
              .Append(group.Key)
              .Select(target => (Target: target, Id: group.Key)))
          .ToLookup(link => link.Target, link => link.Id, StringComparer.Ordinal);

      var runningIds = containers
          .Where(c => c.IsReused && c.State == ServiceRunningState.Running)
          .Select(c => c.Id)
          .ToHashSet(StringComparer.Ordinal);

      var driver = scope.Kernel.SysCtl<Drivers.IContainerDriver>(scope.DriverId);
      var context = new DriverContext(scope.DriverId);

      while (pending.Count > 0)
      {
        cancellationToken.ThrowIfCancellationRequested();

        var index = pending.FindIndex(group => runningIds.Contains(group.Key) || group
            .SelectMany(c => c.DeferredStartLinks)
            .Where(link => !string.IsNullOrEmpty(link))
            .SelectMany(link => idsByLinkTarget[link.TrimStart('/')])
            .All(runningIds.Contains));

        if (index < 0)
          throw new FluentDockerException("Cannot start linked containers because their links form a cycle.");

        var references = pending[index];
        var container = references.First();

        if (!runningIds.Contains(container.Id))
        {
          scope.RecordLinkedStart(container.Id);
          await container.StartAsync(cancellationToken).ConfigureAwait(false);
          await ContainerBuilder.WaitForContainerRunningAsync(driver, context, container.Id, cancellationToken).ConfigureAwait(false);
          runningIds.Add(container.Id);
        }

        foreach (var reference in references)
        {
          if (reference.State != ServiceRunningState.Running)
            reference.MarkRunning();
        }

        pending.RemoveAt(index);
      }
    }

    private void ValidateScope()
    {
      if (_currentKernel == null || _currentDriverId == null)
      {
        throw new InvalidOperationException(
            "Must call WithinDriver() before adding operations");
      }
    }

    #endregion
  }

  /// <summary>
  /// Represents a build operation to be executed.
  /// </summary>
  internal sealed record BuildOperation(
      FluentDockerKernel Kernel,
      string DriverId,
      Func<BuildScope, List<Func<CancellationToken, Task>>, CancellationToken, Task> ExecuteAsync);

  /// <summary>
  /// Interface for the v3.0.0 fluent builder.
  /// Exposes only operations common to all drivers. For driver-specific
  /// operations, use the typed builder returned by
  /// <see cref="Builder.WithinDockerCli"/>, <see cref="Builder.WithinDockerApi"/>,
  /// or <see cref="Builder.WithinPodmanCli"/>.
  /// </summary>
  public interface IBuilder
  {
    Builder WithinDriver(string driverId, FluentDockerKernel kernel = null);
    Builder UseContainer(Action<IContainerBuilder> configure);
    Builder UseNetwork(Action<INetworkBuilder> configure);
    Builder UseVolume(Action<IVolumeBuilder> configure);

    /// <summary>
    /// Adds an image build operation.
    /// </summary>
    Builder UseImage(string imageName, Action<DockerfileBuilder> configure);

    /// <summary>
    /// Builds all operations synchronously (TERMINAL operation).
    /// For async contexts, prefer BuildAsync() to avoid deadlocks.
    /// </summary>
    BuildResults Build();

    /// <summary>
    /// Builds all operations asynchronously (TERMINAL operation).
    /// </summary>
    /// <param name="cleanupTimeout">
    /// Maximum time allowed for cleanup on build failure.
    /// Defaults to 120 seconds.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the build.</param>
    Task<BuildResults> BuildAsync(
        TimeSpan? cleanupTimeout = null,
        CancellationToken cancellationToken = default);
  }
}
