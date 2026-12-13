using Xunit;

namespace FluentDocker.Tests.Integration.DockerApiDriver
{
  public partial class DockerApiDriverTests
  {
    [Fact]
    public async Task ResourceDiscovery_ListsContainersByNetworkNameAndFullId()
    {
      await EnsureImageAsync(TestImage);
      await ContainerNetworkFilterScenario.VerifyAsync(Kernel, DriverId, TestImage);
    }

    [Fact]
    public Task ResourceDiscovery_PerBuildSessionLabelsPreserveExistingDockerVolume() =>
        BuilderSessionLabelScenario.VerifyDockerVolumesAsync(Kernel, DriverId);
  }
}
