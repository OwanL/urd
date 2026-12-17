using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class CliVersionTests {
  [Fact]
  public async Task VersionReportsExecutingCliAssemblyWithoutProfileAccess() {
    using var output = new StringWriter();

    int result = await CommandLine.RunAsync(["--version"], output);

    Assert.Equal(0, result);
    Assert.Equal($"urd {CliVersion.Value}{Environment.NewLine}", output.ToString());
    Assert.NotEqual("unknown", CliVersion.Value);
  }
}
