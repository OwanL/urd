using System.Runtime.InteropServices;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileCommandTests {
  [Fact]
  public async Task CommandsUseOnlyTheVerifiedRunningProfile() {
    if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
      return;
    using var profile = new TemporaryDatabase("urd-commands");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var lease = new FileStream(Path.Combine(root, "urd.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    using var output = new StringWriter();
    Uri? opened = null;
    Task<int> Run(string command) => ProfileCommand.RunAsync([command, "--data-root", root], output,
        TextWriter.Null, target => opened = target);
    Assert.Equal(1, await Run("open"));
    Assert.Null(opened);
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => Assert.Fail(),
        null, null, null, null, null, null);
    using var store = TestStore.Open(profile);
    var operations = new ProfileOperations(root, builds, new Urd.Core.Preferences.PreferenceManager(store), store);
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, CancellationToken.None, operations);
    Assert.Equal(0, await Run("status"));
    Assert.Equal("http://127.0.0.1:12345", output.ToString().Trim());
    Assert.Null(opened);
    Assert.Equal(0, await Run("open"));
    Assert.Equal(new Uri("http://127.0.0.1:12345"), opened);
    Assert.Equal(0, await Run("builds"));
    Assert.Contains("\"Supervised\":false", output.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("Log", output.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain(root, output.ToString(), StringComparison.Ordinal);
  }
}
