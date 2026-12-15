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
    await File.WriteAllTextAsync(Path.Combine(root, "scripts/build.sh"), "test -f source/Urd.slnx && exit 37\nexit 1\n");
    await File.WriteAllTextAsync(Path.Combine(root, "scripts/build.cmd"), "@if exist source\\Urd.slnx exit /b 37\r\nexit /b 1\r\n");
    await File.WriteAllTextAsync(Path.Combine(root, "scripts/test.sh"), "exit 38\n");

    await File.WriteAllTextAsync(Path.Combine(root, "scripts/package.sh"), """
        if [[ $# == 0 ]]; then exit 39; fi
        if [[ $# == 2 && $1 == --target && $2 == osx-arm64 ]]; then exit 40; fi
        exit 1
        """);
    await File.WriteAllTextAsync(Path.Combine(root, "scripts/package.ps1"), """
        if ($args.Count -eq 0) { exit 39 }
        if ($args.Count -eq 2 -and $args[0] -eq '--target' -and $args[1] -eq 'osx-arm64') { exit 40 }
        exit 1
        """);

    Assert.Equal(root, CheckoutCommand.FindRoot(nested, null));
    Assert.Null(CheckoutCommand.FindRoot(root, "source"));
    Assert.Equal(37, await Program.Main(["--cli", "build", "--source", root]));
    if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64)
      Assert.Equal(38, await Program.Main(["--cli", "test", "--source", root]));
    Assert.Equal(39, await Program.Main(["--cli", "package", "--source", root]));
    Assert.Equal(40, await Program.Main(["--cli", "package", "--target", "osx-arm64", "--source", root]));
    Assert.Equal(2, await Program.Main(["--cli", "package", "--source", root, "--target", "native"]));
    Assert.Equal(2, await Program.Main(["--cli", "package", "--source", root, "--target", "win-x64", "--target", "linux-x64"]));
    Assert.Equal(2, await Program.Main(["--cli", "build", "--source", root, "--target", "win-x64"]));
    Assert.Equal(2, await Program.Main(["--cli", "build", "--source", root, "--host"]));

    await File.WriteAllTextAsync(Path.Combine(nested, ".git"), "gitdir: elsewhere");
    Assert.Null(CheckoutCommand.FindRoot(nested, null));
    File.Delete(Path.Combine(nested, ".git"));
    Directory.CreateDirectory(Path.Combine(nested, "scripts"));
    await File.WriteAllTextAsync(Path.Combine(nested, "scripts/build.sh"), "");
    Assert.Null(CheckoutCommand.FindRoot(nested, null));
  }
}
