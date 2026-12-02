using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class MessageEditingTreeTests {
  [Fact]
  public async Task EditSignalsNestedWorkDespiteHeldRootCallbackAndJoinsBeforeReplacingOnlyItsChat() {
    var work = new HeldWork();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var providers = CreateProviders(store);
    using var client = new ScriptedChatClient(work.Respond);
    var manager = new SessionManager(store, _ => client, [work.RootTool, work.DescendantTool],
        Path.GetDirectoryName(database.Path)!, new ModelSelector(providers));
    try {
      ProviderConnection connection = await providers.AddCustomAsync(new("edit tree fixture", LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
      await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, "fixture-model")]);
      LlmSelection selection = TestLlmSelection.Create(connection);
      PrimarySession edited = await manager.CreatePrimaryAsync();
      PrimarySession unrelated = await manager.CreatePrimaryAsync();
      Guid oldRun = await StartAsync(edited, "old input", selection);
      Guid otherRun = await StartAsync(unrelated, "unrelated input", selection);
      await Task.WhenAll(work.RootReady.Task, work.UnrelatedReady.Task).WaitAsync(TestTimeout);
      Guid[] children = StoredExecutions.Read(database).Where(run => run.SessionId != edited.Id && run.SessionId != unrelated.Id)
          .Select(run => run.SessionId).ToArray();
      Assert.Equal(2, children.Length);

      var history = await edited.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0));
      MessageRef target = Assert.Single(history.Entries, item => item.Entry.Kind == TranscriptEntryKind.User).Text!.From.Message;
      var submission = new MessageEditSubmission(Guid.NewGuid(), target, "replacement", selection);
      Task<MessageEditReceipt> edit = edited.EditUserMessageAsync(submission);
      await work.RootStopping.Task.WaitAsync(TestTimeout);
      await work.DescendantStopping.Task.WaitAsync(TestTimeout);
      Assert.False(edit.IsCompleted);
      Assert.Null(await edited.ReadMessageEditReceiptAsync(submission.OperationId));
      Assert.False(work.ReplacementStarted.Task.IsCompleted);
      Assert.False(work.UnrelatedLeaving.Task.IsCompleted);

      work.ReleaseRoot.TrySetResult();
      Assert.False(work.ReplacementStarted.Task.IsCompleted);
      work.ReleaseDescendant.TrySetResult();
      MessageEditReceipt receipt = await edit.WaitAsync(TestTimeout);
      await work.ReplacementStarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(1, receipt.HistoryRevision);
      Assert.Equal(ExecutionOutcome.Completed, (await edited.WaitForExecutionFinishAsync(receipt.ExecutionId).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(ExecutionOutcome.Cancelled, (await edited.WaitForExecutionFinishAsync(oldRun).WaitAsync(TestTimeout)).Outcome);
      foreach (Guid child in children)
        Assert.False(await manager.IsSubagentLiveAsync(child));
      Assert.Equal(otherRun, (await unrelated.ReadSnapshotAsync()).UnsettledExecutionId);
      Assert.False(work.UnrelatedLeaving.Task.IsCompleted);
      work.ReleaseUnrelated.TrySetResult();
      Assert.Equal(ExecutionOutcome.Completed, (await unrelated.WaitForExecutionFinishAsync(otherRun).WaitAsync(TestTimeout)).Outcome);
    } finally {
      work.ReleaseRoot.TrySetResult();
      work.ReleaseDescendant.TrySetResult();
      work.ReleaseUnrelated.TrySetResult();
      try {
        await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      } finally {
        await providers.ShutdownAsync().WaitAsync(TestTimeout);
      }
    }
  }

  private static ProviderManager CreateProviders(UrdStore store) => new(store,
      () => new Uri("http://127.0.0.1:1234/auth/callback"), new ControlledProviderHandler((_, _) =>
          Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = JsonContent.Create(new { @object = "list", data = new[] { new { id = "fixture-model", @object = "model" } } })
          })));

  private static async Task<Guid> StartAsync(PrimarySession session, string text, LlmSelection selection) {
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, selection));
    return Assert.IsType<Guid>(receipt.ExecutionId);
  }

  private sealed class HeldWork {
    private readonly TaskCompletionSource descendantReady = Signal();
    internal TaskCompletionSource RootReady { get; } = Signal();
    internal TaskCompletionSource RootStopping { get; } = Signal();
    internal TaskCompletionSource ReleaseRoot { get; } = Signal();
    internal TaskCompletionSource DescendantStopping { get; } = Signal();
    internal TaskCompletionSource ReleaseDescendant { get; } = Signal();
    internal TaskCompletionSource UnrelatedReady { get; } = Signal();
    internal TaskCompletionSource UnrelatedLeaving { get; } = Signal();
    internal TaskCompletionSource ReleaseUnrelated { get; } = Signal();
    internal TaskCompletionSource ReplacementStarted { get; } = Signal();
    internal TestAgentTool RootTool => new("hold_root", HoldRootAsync);
    internal TestAgentTool DescendantTool => new("hold_descendant", HoldDescendantAsync);

    internal IAsyncEnumerable<ChatResponseUpdate> Respond(ScriptedRequest request, CancellationToken token) => request.Purpose switch {
      "title" => TextUpdates(["Edit tree fixture"], token),
      "conversation" => request.LastUserText switch {
        "old input" => ToolBatch(token, Delegate("child", "delegate again"), Call("root-blocker", "hold_root")),
        "delegate again" => ToolBatch(token, Delegate("nested", "hold nested tool")),
        "hold nested tool" => ToolBatch(token, Call("nested-blocker", "hold_descendant")),
        "unrelated input" => Paused(UnrelatedReady, ReleaseUnrelated, token, UnrelatedLeaving, ReleaseUnrelated),
        "replacement" => StartReplacement(token),
        _ => throw new InvalidOperationException("Unexpected conversation: " + request.LastUserText)
      },
      _ => TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token)
    };

    private IAsyncEnumerable<ChatResponseUpdate> StartReplacement(CancellationToken cancellation) {
      ReplacementStarted.TrySetResult();
      return Complete(cancellation);
    }

    private async Task<ToolOutput> HoldRootAsync(JsonElement _, ToolContext __, CancellationToken cancellation) {
      await descendantReady.Task.WaitAsync(cancellation);
      // Register after the real delegation has begun so this callback holds up the root's
      // earlier foreground cancellation registrations, not a fabricated child token.
      using var registration = cancellation.Register(() => {
        RootStopping.TrySetResult();
        ReleaseRoot.Task.GetAwaiter().GetResult();
      });
      RootReady.TrySetResult();
      await ReleaseRoot.Task;
      cancellation.ThrowIfCancellationRequested();
      return new("root released", []);
    }

    private async Task<ToolOutput> HoldDescendantAsync(JsonElement _, ToolContext __, CancellationToken cancellation) {
      using var registration = cancellation.Register(() => DescendantStopping.TrySetResult());
      descendantReady.TrySetResult();
      await ReleaseDescendant.Task;
      cancellation.ThrowIfCancellationRequested();
      return new("descendant released", []);
    }

    private static FunctionCallContent Delegate(string callId, string task) => new(callId, "subagent",
        new Dictionary<string, object?> { ["bucket"] = "small", ["includeUserInput"] = false, ["task"] = task });

    private static FunctionCallContent Call(string callId, string name) => new(callId, name, new Dictionary<string, object?>());
  }
}
