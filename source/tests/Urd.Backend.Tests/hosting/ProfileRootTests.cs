using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileRootTests {
  [Theory]
  [InlineData("/home/test", null, "/home/test/.local/share/urd/profile")]
  [InlineData("/home/test", "", "/home/test/.local/share/urd/profile")]
  [InlineData("/home/test", "relative", "/home/test/.local/share/urd/profile")]
  [InlineData("/home/test", "/data", "/data/urd/profile")]
  [InlineData(null, "/data", "/data/urd/profile")]
  [InlineData(null, "relative", null)]
  [InlineData("relative", null, null)]
  public void LinuxUsesOnlyAbsoluteDataHomes(string? home, string? dataHome, string? expected) {
    if (OperatingSystem.IsLinux())
      Assert.Equal(expected, ProfileCommand.DefaultRoot(home, dataHome));
  }
}
