using System.Runtime.InteropServices;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class CheckoutCommandTests {
  [Fact]
  public async Task ExplicitSourceRunsTheCheckoutScriptAndReturnsItsExitCode() {
    using var profile = new TemporaryDatabase("urd-cli");
    string root = Path.Combine(Path.GetDirectoryName(profile.Path)!, "checkout & example");
    string nested = Directory.CreateDirectory(Path.Combine(root, "source/ui")).FullName;
    Directory.CreateDirectory(Path.Combine(root, "scripts"));
    await File.WriteAllTextAsync(Path.Combine(root, "source/Urd.slnx"), "");
    await File.WriteAllTextAsync(Path.Combine(root, "source/ui/package.json"), "{}");
    await File.WriteAllTextAsync(Path.Combine(root, "Build.sh"), "test -f source/Urd.slnx && exit 37\nexit 1\n");
    await File.WriteAllTextAsync(Path.Combine(root, "Build.cmd"), "@if exist source\\Urd.slnx exit /b 37\r\nexit /b 1\r\n");
    await File.WriteAllTextAsync(Path.Combine(root, "scripts/test.sh"), "exit 38\n");

    Assert.Equal(root, CheckoutCommand.FindRoot(nested, null));
    Assert.Null(CheckoutCommand.FindRoot(root, "source"));
    Assert.Equal(37, await Program.Main(["--cli", "build", "--source", root]));
    if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64)
      Assert.Equal(38, await Program.Main(["--cli", "test", "--source", root]));
    Assert.Equal(2, await Program.Main(["--cli", "build", "--source", root, "--host"]));

    await File.WriteAllTextAsync(Path.Combine(nested, ".git"), "gitdir: elsewhere");
    Assert.Null(CheckoutCommand.FindRoot(nested, null));
    File.Delete(Path.Combine(nested, ".git"));
    await File.WriteAllTextAsync(Path.Combine(nested, "Build.sh"), "");
    Assert.Null(CheckoutCommand.FindRoot(nested, null));
  }
}
