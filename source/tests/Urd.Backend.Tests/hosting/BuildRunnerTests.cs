using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildRunnerTests {
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task RunnerSerializesBuildsAndFindsTheProducedCopy(bool printMarker) {
    if (OperatingSystem.IsWindows())
      return;
    using var profile = new TemporaryDatabase("urd-builds");
    string source = Path.GetDirectoryName(profile.Path)!;
    string builds = Path.Combine(source, "output with spaces");
    Directory.CreateDirectory(Path.Combine(source, "scripts"));
    await File.WriteAllTextAsync(Path.Combine(source, "scripts", "build.sh"), """
        set -euo pipefail
        while [ ! -f go ]; do sleep .05; done
        copy="$URD_BUILD_OUTPUT_ROOT/test-build"
        mkdir -p "$copy/app/wwwroot"
        touch "$copy/app/Urd.Server" "$copy/app/wwwroot/index.html"
        chmod +x "$copy/app/Urd.Server"
        for ((i = 0; i < 600; i++)); do echo "line $i"; done
        echo "drained stderr" >&2
        """ + (printMarker ? "\nprintf 'Staged private copy: %s\\n' \"$copy\"\n" : ""));
    await using var runner = new BuildRunner(builds, source);
    await using var other = new BuildRunner(builds, source);

    Assert.Equal("idle", runner.Snapshot().State);
    Assert.True(runner.TryStart(out BuildJobSnapshot accepted));
    Assert.Equal("running", accepted.State);
    Assert.False(runner.TryStart(out _));
    Assert.False(other.TryStart(out _));
    Assert.True(other.IsRunning());
    await File.WriteAllTextAsync(Path.Combine(source, "go"), "");
    using var timeout = new CancellationTokenSource(TestAsync.TestTimeout);
    while (runner.Snapshot().State == "running")
      await Task.Delay(25, timeout.Token);

    BuildJobSnapshot finished = runner.Snapshot();
    Assert.Equal("succeeded", finished.State);
    Assert.Equal("test-build", finished.ProducedBuildId);
    Assert.Equal(0, finished.ExitCode);
    Assert.Contains("line 599", finished.Log, StringComparison.Ordinal);
    Assert.DoesNotContain("line 0\n", finished.Log, StringComparison.Ordinal);
    Assert.Equal(500, finished.Log.Split('\n').Length);
  }

  [Fact]
  public void LogBoundsTheUtf8TailOfLongLines() {
    var log = new BuildLog(2, 12);
    log.Add("discard");
    log.Add("prefix こんにちは");
    Assert.Equal("にちは", log.Snapshot());
    log.Add("ok");
    Assert.Equal("ok", log.Snapshot());
  }
}
