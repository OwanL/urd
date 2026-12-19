using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileCommandTests {
  [Fact]
  public async Task CommandsUseOnlyTheVerifiedRunningProfile() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-commands");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var output = new StringWriter();
    Uri? opened = null;
    Task<int> Run(string command) => ProfileCommand.RunAsync([command, "--data-root", root], output,
        TextWriter.Null, target => opened = target);
    Assert.Equal(1, await Run("open"));
    Assert.Null(opened);
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => Assert.Fail(),
        null, null, null, null, null, null);
    using var store = TestStore.Open(profile);
    using var secrets = new ProfileSecrets(TestProfileSecrets.Protector);
    var operations = new ProfileOperations(root, () => Assert.Fail(),
        new DiagnosticCommands(root, new Uri("http://127.0.0.1:12345"), builds, store, secrets));
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, operations, CancellationToken.None);
    Assert.Equal(0, await Run("status"));
    Assert.Equal("http://127.0.0.1:12345", output.ToString().Trim());
    Assert.Null(opened);
    Assert.Equal(0, await Run("open"));
    Assert.Equal(new Uri("http://127.0.0.1:12345"), opened);
    Assert.Equal(0, await Run("builds"));
    Assert.Contains("\"supervised\":false", output.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("Log", output.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain(root, output.ToString(), StringComparison.Ordinal);
  }
}
