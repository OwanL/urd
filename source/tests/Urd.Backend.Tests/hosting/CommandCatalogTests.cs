using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class CommandCatalogTests {
  [Fact]
  public async Task BareCommandPrintsUsage() {
    using var output = new StringWriter();
    Assert.Equal(0, await CommandLine.RunAsync([], output));
    Assert.Equal(CommandLine.Usage + Environment.NewLine, output.ToString());
  }

  [Theory]
  [InlineData("sessions")]
  [InlineData("providers")]
  [InlineData("mcp")]
  [InlineData("onboarding")]
  public async Task BareGroupsShowTheSameOfflineHelpAsTheHelpFlag(string group) {
    using var input = new StringReader("private");
    using var output = new StringWriter();
    using var error = new StringWriter();
    using var help = new StringWriter();
    Assert.Equal(0, await ProfileCommand.RunAsync([group, "--help"], help, error));
    Assert.Equal(0, await ProfileCommand.RunAsync([group], output, error, input: input));
    Assert.Equal(help.ToString(), output.ToString());
    Assert.Contains($"urd {group} [command]", output.ToString(), StringComparison.Ordinal);
    Assert.Empty(error.ToString());
    Assert.Equal("private", await input.ReadToEndAsync());
  }

  [Theory]
  [InlineData("private")]
  [InlineData("--private")]
  [InlineData("inspect")]
  public async Task InvalidGroupArgumentsStillFailWithoutEchoingInput(string argument) {
    using var output = new StringWriter();
    using var error = new StringWriter();
    Assert.Equal(2, await ProfileCommand.RunAsync(["providers", argument], output, error));
    Assert.Empty(output.ToString());
    Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
    Assert.Contains("--help", error.ToString(), StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("sessions", "close", "unrecoverable")]
  [InlineData("sessions", "read", "--last")]
  [InlineData("sessions", "send", "queued receipt")]
  [InlineData("sessions", "rename", "<id> <title>")]
  [InlineData("providers", "add-custom", "JSON")]
  [InlineData("providers", "rename", "<id> <name>")]
  [InlineData("providers", "models", "--limit")]
  [InlineData("mcp", "connect-secret", "--header-name")]
  [InlineData("onboarding", "complete", "setup")]
  [InlineData("settings", "bucket", "modelId")]
  public async Task CommandHelpIsGeneratedOfflineWithoutReadingStdin(string group, string command, string expected) {
    using var output = new StringWriter();
    using var input = new StringReader("private");
    int exit = await ProfileCommand.RunAsync([group, command, "--help"], output, TextWriter.Null, input: input);
    Assert.Equal(0, exit);
    Assert.Contains($"urd {group} {command}", output.ToString(), StringComparison.Ordinal);
    Assert.Contains(expected, output.ToString(), StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("<secret>", output.ToString(), StringComparison.Ordinal);
    Assert.Equal("private", await input.ReadToEndAsync());
  }

  [Fact]
  public void SessionQueueIsNotASeparateCommand() {
    var commands = ProfileOperations.Commands;
    var parsed = commands.Parse(["sessions", "queue", Guid.NewGuid().ToString(), "prompt"]);
    Assert.Throws<CliException>(() => commands.Resolve(parsed));
  }

  [Theory]
  [InlineData("start")]
  [InlineData("stop")]
  [InlineData("restart")]
  [InlineData("switch")]
  [InlineData("keep")]
  [InlineData("rollback")]
  [InlineData("doctor")]
  public async Task RetiredCommandsAreNotDispatchable(string name) {
    using var error = new StringWriter();
    Assert.Equal(2, await ProfileCommand.RunAsync([name], TextWriter.Null, error));
    Assert.Contains("--help", error.ToString(), StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("setup")]
  [InlineData("remove")]
  [InlineData("build")]
  [InlineData("test")]
  [InlineData("package")]
  public async Task LocalHelpDoesNotRunTheCommand(string name) {
    using var output = new StringWriter();
    Assert.Equal(0, await CommandLine.RunAsync([name, "--help"], output));
    Assert.StartsWith($"Usage: urd {name}", output.ToString(), StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("--data-root")]
  [InlineData("--data-root=/not-the-default")]
  [InlineData("--data-root:/not-the-default")]
  public async Task InvalidProfileSelectorIsNeverAPositionalValue(string selector) {
    using var error = new StringWriter();
    string[] args = ["providers", "rename", Guid.NewGuid().ToString(), selector, "--data-root", Path.GetTempPath()];
    Assert.Equal(2, await ProfileCommand.RunAsync(args, TextWriter.Null, error));
    Assert.Contains("--data-root", error.ToString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task OversizedEncodedPromptReportsThatItWasNotSent() {
    if (!ProfileDiscovery.Supported)
      return;
    using var error = new StringWriter();
    string prompt = "private" + new string('☃', 22_000);
    string[] args = ["sessions", "send", Guid.NewGuid().ToString(), prompt, "--data-root", Path.GetTempPath()];
    Assert.Equal(2, await ProfileCommand.RunAsync(args, TextWriter.Null, error));
    Assert.Contains("Nothing was sent", error.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task StdinLimitCountsUtf8BytesBeforeConnecting() {
    using var error = new StringWriter();
    using var input = new StringReader(new string('☃', 6000));
    Assert.Equal(2, await ProfileCommand.RunAsync(["providers", "add-custom"], TextWriter.Null, error, input: input));
    Assert.Contains("16 KiB", error.ToString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task InvalidArgumentsDoNotEchoOrConsumeCredentials() {
    using var error = new StringWriter();
    using var output = new StringWriter();
    using var input = new StringReader("private");
    string[] args = ["providers", "set-key", Guid.NewGuid().ToString(), "https://fixture.invalid/", "openAIResponses", "private"];
    Assert.Equal(2, await ProfileCommand.RunAsync(args, output, error, input: input));
    Assert.Empty(output.ToString());
    Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
    Assert.Equal("private", await input.ReadToEndAsync());
  }

  [Fact]
  public async Task ServerValidatesTheCommandAndInputIndependentlyOfTheClient() {
    var operations = new ProfileOperations("unused", () => Assert.Fail());
    foreach (ProfileRequest request in new ProfileRequest[] {
        new(["stop"], null), new(["providers", "list"], "private"),
        new(["providers", "remove", "not-an-id"], null), new(["settings", "--help"], null)
    }) {
      byte[] result = await operations.RunAsync(request, CancellationToken.None);
      using var reply = System.Text.Json.JsonDocument.Parse(result);
      Assert.Equal(2, reply.RootElement.GetProperty("exit").GetInt32());
      var error = reply.RootElement.GetProperty("error");
      Assert.DoesNotContain("private", error.GetString(), StringComparison.Ordinal);
    }
  }
}
