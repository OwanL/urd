using System.Globalization;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildHostStateStoreTests {
  [Fact]
  public async Task ConcurrentUpdatesReadThePreviousCommittedState() {
    using var profile = new TemporaryDatabase("urd-builds");
    string root = Path.GetDirectoryName(profile.Path)!;
    string statePath = Path.Combine(root, "host-state.json");
    var store = new BuildHostStateStore(statePath);
    Assert.Equal(new BuildHostState(), store.Read());
    store.Update(state => state with { CurrentBuildId = "0" });

    await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => {
      var other = new BuildHostStateStore(statePath);
      other.Update(state => {
        int count = int.Parse(state.CurrentBuildId!, CultureInfo.InvariantCulture);
        return state with { CurrentBuildId = (count + 1).ToString(CultureInfo.InvariantCulture) };
      });
    })));

    Assert.Equal("8", store.Read().CurrentBuildId);
    Assert.Empty(Directory.EnumerateFiles(root, "host-state.json.tmp.*"));
    if (!OperatingSystem.IsWindows())
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(statePath));
  }
}
