using FluentDocker.Drivers.Podman.Cli.Binary;
using FluentDocker.Model.Common;
using Moq;

namespace FluentDocker.Tests.Mocks
{
  internal static class PodmanArgvFixture
  {
    public static IPodmanBinaryResolver CreateResolver()
    {
      var resolver = new Mock<IPodmanBinaryResolver>();
      resolver.Setup(r => r.Resolve("podman")).Returns(new PodmanBinary(
          AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "argv.exe" : "argv", SudoMechanism.None, null,
          PodmanBinaryType.PodmanClient));
      return resolver.Object;
    }
  }
}
