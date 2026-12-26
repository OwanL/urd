using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

// Exercise verified CLI dispatch and observe the same primary chats through the browser API.
public sealed class SessionCommandTests {
  [Fact]
  public async Task CreationIsVisibleWithItsDirectoryAndCloseDeletesOnlyThatChatWithoutConfirmation() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    await RunAsync(root, 2, "create", "--directory", "relative");
    string id = (await RunAsync(root, 0, "create", "--directory", root)).GetProperty("sessionId").GetString()!;
    string path = $"/api/sessions/{id}/snapshot";
    Assert.Equal(root, (await GetJsonAsync(server.Client, path)).GetProperty("workingDirectory").GetString());
    Assert.Empty((await RunAsync(root, 0, "read", id)).GetProperty("entries").EnumerateArray());
    await RunAsync(root, 2, "read", id, "--last", "61");
    await RunAsync(root, 1, "compact", id);
    await RunAsync(root, 1, "stop", id);
    await RunAsync(root, 2, "send", id, " ");
    await RunAsync(root, 1, "send", id, "no model yet");

    Guid other = await CreateSessionAsync(server.Client);
    await RunAsync(root, 2, "snooze", other.ToString(), "--minutes", "0");
    var snooze = await RunAsync(root, 0, "snooze", other.ToString(), "--minutes", "15");
    Assert.Equal("closed", (await RunAsync(root, 0, "close", id)).GetProperty("status").GetString());
    await AssertStatusAsync(server.Client, HttpMethod.Get, path, HttpStatusCode.NotFound);
    var remaining = Assert.Single((await RunAsync(root, 0, "list")).GetProperty("sessions").EnumerateArray());
    Assert.Equal(other, remaining.GetProperty("sessionId").GetGuid());
    Assert.Equal(snooze.GetProperty("until").GetDateTimeOffset(), remaining.GetProperty("snoozedUntil").GetDateTimeOffset());
    await RunAsync(root, 1, "close", id);
  }

  [Fact]
  public async Task RenameBeforeFirstPromptPublishesUniqueTitlesWithoutChangingOtherChats() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    string first = (await CreateSessionAsync(server.Client)).ToString();
    string second = (await RunAsync(root, 0, "create")).GetProperty("sessionId").GetString()!;
    await RunAsync(root, 2, "rename", first, "two\nlines");
    await RunAsync(root, 2, "rename", first, new string('x', 31));
    await RunAsync(root, 1, "rename", Guid.NewGuid().ToString(), "missing");
    await RunAsync(root, 0, "rename", first, "Code review");
    await RunAsync(root, 0, "rename", first, "Code review");
    var duplicate = await RunAsync(root, 0, "rename", second, "Code review");
    Assert.Equal("Code review (2)", duplicate.GetProperty("title").GetString());
    var snapshot = await GetJsonAsync(server.Client, $"/api/sessions/{first}/snapshot");
    Assert.Equal("Code review", snapshot.GetProperty("title").GetString());
    var list = await RunAsync(root, 0, "list");
    Assert.Equal(["Code review (2)", "Code review"],
        list.GetProperty("sessions").EnumerateArray().Select(chat => chat.GetProperty("title").GetString()));
  }

  [Fact]
  public async Task SendUsesTheSelectedBucketAndStopAddressesTheCurrentRunThenItsPause() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    var model = TestLlmSelection.Default;
    using (UrdStore store = TestStore.Open(database)) {
      var provider = store.Providers.Add(model.Connection);
      Assert.True(store.Providers.SaveCatalog(model.Connection.Id, provider.Generation,
          new(model.Connection.Id, DateTimeOffset.UtcNow, [new(model.ModelId, "Fixture")])));
      store.Preferences.Update(current => current with {
        ModelChoices = new() { Medium = [new(model.Connection.Id, model.ModelId)] }
      });
    }
    var entered = Signal();
    var release = Signal();
    await using var server = new RunningServer(options, createClient: () =>
        new ScriptedChatClient(token => ScriptedResponses.Paused(entered, release, token)));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    string id = (await CreateSessionAsync(server.Client)).ToString();
    string path = $"/api/sessions/{id}";
    Task<SessionSnapshot> Snapshot() => ReadJsonAsync<SessionSnapshot>(server.Client, HttpMethod.Get, $"{path}/snapshot");
    try {
      await RunAsync(root, 1, "send", id, "not dispatched", "--bucket", "small");
      var sent = await RunAsync(root, 0, "send", id, "review the code", "--bucket", "medium");
      Assert.Equal("accepted", sent.GetProperty("acceptance").GetString());
      Guid execution = sent.GetProperty("executionId").GetGuid();
      await entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(model.ModelId, (await Snapshot()).LatestLlmSelection!.ModelId);
      var running = Assert.Single((await RunAsync(root, 0, "list")).GetProperty("sessions").EnumerateArray());
      Assert.Equal(execution, running.GetProperty("unsettledExecutionId").GetGuid());
      var latest = await RunAsync(root, 0, "read", id, "--last", "1");
      Assert.Equal("visible", Assert.Single(latest.GetProperty("entries").EnumerateArray()).GetProperty("text").GetString());
      var earlier = await RunAsync(root, 0, "read", id, "--cursor", latest.GetProperty("nextCursor").GetString()!);
      Assert.Equal("review the code", Assert.Single(earlier.GetProperty("entries").EnumerateArray()).GetProperty("text").GetString());
      await RunAsync(root, 1, "close", id);
      Assert.True((await RunAsync(root, 0, "compact", id)).GetProperty("queued").GetBoolean());
      var stop = await RunAsync(root, 0, "stop", id);
      Assert.Equal(execution, stop.GetProperty("executionId").GetGuid());
      Assert.Equal("interrupt", stop.GetProperty("action").GetString());
      await WaitUntilAsync(async () => (await Snapshot()).StopAction == StopAction.EndPaused);
      await RunAsync(root, 1, "send", id, "refused while interrupted");
      var queued = await RunAsync(root, 0, "queue", id, "next prompt");
      Assert.Equal("queued", queued.GetProperty("status").GetString());
      var view = await ReadJsonAsync<PromptQueueView>(server.Client, HttpMethod.Get, $"{path}/prompt-queue");
      Assert.True(view.Held);
      Assert.Equal("next prompt", Assert.Single(view.Entries).Submission.Text);
      Assert.Equal("endPaused", (await RunAsync(root, 0, "stop", id)).GetProperty("action").GetString());
    } finally {
      release.TrySetResult();
    }
  }

  private static async Task<JsonElement> RunAsync(string root, int expected, params string[] args) {
    using var output = new StringWriter();
    using var error = new StringWriter();
    int exit = await ProfileCommand.RunAsync(["sessions", .. args, "--data-root", root], output, error);
    Assert.True(exit == expected, $"{args[0]}: expected {expected}, got {exit}. {error}");
    return exit == 0 ? JsonSerializer.Deserialize<JsonElement>(output.ToString()) : default;
  }
}
