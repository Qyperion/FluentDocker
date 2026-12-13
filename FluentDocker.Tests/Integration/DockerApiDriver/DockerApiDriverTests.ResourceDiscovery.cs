using Xunit;

namespace FluentDocker.Tests.Integration.DockerApiDriver
{
  public partial class DockerApiDriverTests
  {
    [Fact]
    public Task ResourceDiscovery_PerBuildSessionLabelsPreserveExistingDockerVolume() =>
        BuilderSessionLabelScenario.VerifyDockerVolumesAsync(Kernel, DriverId);
  }
}
