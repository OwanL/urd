using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using SkiaSharp;
using Urd.Core.Compaction;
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

namespace Urd.Backend.Tests.Execution;

public sealed class RateLimitSessionExecutionTests {
  [Theory]
  [InlineData(HttpStatusCode.TooManyRequests)]
  [InlineData(HttpStatusCode.ServiceUnavailable)]
  public async Task EarlyHttpRejectionsBeforeAndAfterToolExecutionRetryWithoutRepeatingTheTool(HttpStatusCode status) {
    using var first = new ScriptedOpenAIHandler(ProviderModelStreams.Responses(
        [ProviderModelStreams.Message, ProviderModelStreams.Call]));
    using var done = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var firstTransport = new HttpMessageInvoker(first, false);
    using var doneTransport = new HttpMessageInvoker(done, false);
    var clock = new ManualProviderClock();
    int attempts = 0, effects = 0;
    var handler = new ControlledProviderHandler((request, cancellation) => Interlocked.Increment(ref attempts) switch {
      1 or 3 => Task.FromResult(Rejected(request, status, 1)),
      2 => firstTransport.SendAsync(request, cancellation),
      4 => doneTransport.SendAsync(request, cancellation),
      _ => throw new InvalidOperationException("Unexpected provider request.")
    });
    await using var fixture = await Fixture.OpenAsync(handler, () => Interlocked.Increment(ref effects), clock);
    Task<SessionExecutionResult> execution = fixture.SendAsync();
    clock.Advance(await clock.NextDelayAsync(TimeSpan.FromSeconds(2)));
    clock.Advance(await clock.NextDelayAsync(TimeSpan.FromSeconds(2)));

    SessionExecutionResult result = await execution;

    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).RateLimitRetryAt);
    Assert.Equal(1, effects);
    Assert.Equal(4, handler.Requests.Count);
    Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
    Assert.Equal(handler.Requests[2].Body, handler.Requests[3].Body);
    Assert.Contains("function_call_output", handler.Requests[2].Body, StringComparison.Ordinal);
    Assert.Single(StoredTools.Read(fixture.Database));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PauseAfterAToolPreservesItsResultUntilExplicitResume(bool quota) {
    var clock = new ManualProviderClock();
    using var first = new ScriptedOpenAIHandler(ProviderModelStreams.Responses(
        [ProviderModelStreams.Message, ProviderModelStreams.Call]));
    using var final = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var firstTransport = new HttpMessageInvoker(first, false);
    using var finalTransport = new HttpMessageInvoker(final, false);
    int attempts = 0, effects = 0;
    var handler = new ControlledProviderHandler((request, cancellation) => Interlocked.Increment(ref attempts) switch {
      1 => firstTransport.SendAsync(request, cancellation),
      2 => Task.FromResult(quota ? QuotaRejected(request) : RateLimited(request, 601)),
      _ => finalTransport.SendAsync(request, cancellation)
    });
    await using var fixture = await Fixture.OpenAsync(handler, () => Interlocked.Increment(ref effects), clock);
    UserMessageReceipt receipt = await fixture.SubmitAsync("go");
    Guid run = Assert.IsType<Guid>(receipt.ExecutionId);
    if (!quota) {
      Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
      clock.Advance(TimeSpan.FromMinutes(10));
    }
    await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).Pauses is { Count: 1 });
    var paused = await fixture.Session.ReadSnapshotAsync();
    Assert.Equal(quota ? PauseReason.Quota : PauseReason.Outage, Assert.Single(paused.Pauses!).Reason);
    Assert.Equal(run, paused.UnsettledExecutionId);
    Assert.True(paused.CanContinue);
    Assert.False(paused.AdmissionFenced);
    Assert.Null(paused.LastSettlement);
    Assert.Equal(2, handler.Requests.Count);
    Assert.Equal(1, effects);

    clock.Advance(TimeSpan.FromSeconds(1));
    Assert.Equal(2, handler.Requests.Count);
    UserMessageReceipt resume = await fixture.SubmitAsync("resume");
    Assert.Equal(run, resume.ExecutionId);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).Pauses);
    Assert.Equal(1, effects);
    Assert.Contains("function_call_output", handler.Requests[2].Body, StringComparison.Ordinal);
    Assert.Single(StoredTools.Read(fixture.Database));
  }

  [Fact]
  public async Task RetryingAContinueReceiptDoesNotResumeALaterQuotaPause() {
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new HttpMessageInvoker(success, false);
    int attempts = 0;
    var handler = new ControlledProviderHandler((request, cancellation) => Interlocked.Increment(ref attempts) <= 2
        ? Task.FromResult(QuotaRejected(request)) : transport.SendAsync(request, cancellation));
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, new ManualProviderClock());
    UserMessageReceipt input = await fixture.SubmitAsync("go");
    Guid run = Assert.IsType<Guid>(input.ExecutionId);
    await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).CanContinue);

    // Ending a saved pause must not cancel the same execution while it owns a provider wait.
    Assert.Equal(StopStatus.Stale, (await fixture.Session.RequestStopAsync(run, StopAction.EndPaused)).Status);
    Assert.True((await fixture.Session.ReadSnapshotAsync()).CanContinue);
    var operation = new ContinuationSubmission(Guid.NewGuid(), 0, run, input.Submission.LlmSelection, ResumePaused: true);
    await Assert.ThrowsAsync<UserMessageConflictException>(() =>
        fixture.Session.ContinueAsync(operation with { OperationId = run }));
    var receipt = Assert.IsType<ContinuationReceipt>(await fixture.Session.ContinueAsync(operation));
    Assert.Equal(run, receipt.ExecutionId);
    await WaitUntilAsync(async () => Volatile.Read(ref attempts) == 2
        && (await fixture.Session.ReadSnapshotAsync()).CanContinue);

    Assert.Equal(receipt, await fixture.Session.ContinueAsync(operation));
    Assert.Equal(2, Volatile.Read(ref attempts));
    Assert.Equal(PauseReason.Quota, Assert.Single((await fixture.Session.ReadSnapshotAsync()).Pauses!).Reason);
    Assert.NotNull(await fixture.Session.ContinueAsync(operation with { OperationId = Guid.NewGuid() }));
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);

    var compaction = new ManualCompactionRequest(operation.OperationId, 0, input.Submission.LlmSelection!);
    Assert.Throws<UserMessageConflictException>(() => fixture.Store.Compactions.Start(fixture.Session.Id, compaction, accepting: true));
    Assert.Equal(receipt, await fixture.Session.ReadContinuationReceiptAsync(operation.OperationId));
    Assert.Equal(receipt, await fixture.Session.ContinueAsync(operation));
  }

  [Fact]
  public async Task InterruptingALiveQuotaPauseAllowsExplicitContinueOfTheSameRun() {
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new HttpMessageInvoker(success, false);
    int attempts = 0;
    var handler = new ControlledProviderHandler((request, cancellation) => Interlocked.Increment(ref attempts) == 1
        ? Task.FromResult(QuotaRejected(request)) : transport.SendAsync(request, cancellation));
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, new ManualProviderClock());
    UserMessageReceipt input = await fixture.SubmitAsync("go");
    Guid run = Assert.IsType<Guid>(input.ExecutionId);
    await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).Pauses is { Count: 1 });
    Assert.Equal(StopAction.Interrupt, (await fixture.Session.ReadSnapshotAsync()).StopAction);
    StopReceipt interrupt = await fixture.Session.RequestStopAsync(run, StopAction.Interrupt);
    Assert.Equal(StopStatus.Requested, interrupt.Status);
    SessionSnapshot paused = await WaitForPauseAsync(fixture.Session, run);
    Assert.Equal(interrupt.InterruptId, paused.InterruptId);
    Assert.Equal(StopAction.EndPaused, paused.StopAction);
    Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 1), Assert.Single(paused.Pauses!));
    Assert.Equal(1, Volatile.Read(ref attempts));

    var continuation = new ContinuationSubmission(Guid.NewGuid(), paused.HistoryRevision, run,
        input.Submission.LlmSelection, ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
    Assert.Equal(run, Assert.IsType<ContinuationReceipt>(await fixture.Session.ContinueAsync(continuation)).ExecutionId);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal(2, Volatile.Read(ref attempts));
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).StopAction);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RepeatedThrottlingUsesOneMonotonicWindowAndHonorsRetryAfter(bool useHttpDate) {
    var clock = new ManualProviderClock();
    var handler = new ControlledProviderHandler((request, _) => {
      HttpResponseMessage rejection = RateLimited(request, 60);
      if (useHttpDate)
        rejection.Headers.RetryAfter = new(clock.GetUtcNow().AddSeconds(60));
      return Task.FromResult(rejection);
    });
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, clock);
    await fixture.SubmitAsync("go");

    for (int i = 0; i < 10; i++) {
      TimeSpan delay = await clock.NextDelayAsync();
      Assert.Equal(TimeSpan.FromSeconds(60), delay);
      clock.MoveWallTime(TimeSpan.FromHours(6));
      clock.Advance(delay);
    }

    await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).Pauses is { Count: 1 });
    Assert.Equal(10, handler.Requests.Count);
    var usage = fixture.Store.ReadUsage(fixture.Session.Id, DateTimeOffset.UtcNow.AddMinutes(-1),
        DateTimeOffset.UtcNow.AddMinutes(1)).Recent;
    Assert.Equal(10, usage.Count);
    Assert.All(usage, attempt => Assert.NotNull(attempt.FinishedAt));
  }

  [Fact]
  public async Task RepeatedThrottlingCanRecoverAfterManyAttempts() {
    var clock = new ManualProviderClock();
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new HttpMessageInvoker(success, false);
    int attempts = 0;
    var handler = new ControlledProviderHandler((request, cancellation) =>
        Interlocked.Increment(ref attempts) <= 8 ? Task.FromResult(RateLimited(request, 1))
            : transport.SendAsync(request, cancellation));
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, clock);
    Task<SessionExecutionResult> execution = fixture.SendAsync();

    for (int i = 0; i < 8; i++) {
      TimeSpan delay = await clock.NextDelayAsync();
      Assert.InRange(delay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
      clock.Advance(delay);
    }

    Assert.Equal(ExecutionOutcome.Completed, (await execution).Outcome);
    Assert.Equal(9, handler.Requests.Count);
  }

  [Theory]
  [InlineData(HttpStatusCode.TooManyRequests, 60)]
  [InlineData(HttpStatusCode.ServiceUnavailable, 1)]
  public async Task StopDuringBackoffCancelsTheWaitAndClearsRetryStatus(HttpStatusCode status, int retryAfter) {
    var clock = new ManualProviderClock();
    var handler = new ControlledProviderHandler((request, _) => Task.FromResult(Rejected(request, status, retryAfter)));
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, clock);
    Task<SessionExecutionResult> execution = fixture.SendAsync();
    TimeSpan delay = await clock.NextDelayAsync();

    DateTimeOffset? retryAt = status == HttpStatusCode.TooManyRequests ? clock.GetUtcNow() + delay : null;
    await WaitUntilAsync(async () => (await fixture.Session.ReadSnapshotAsync()).RateLimitRetryAt == retryAt);
    await fixture.Session.StopExecutionAsync().WaitAsync(TestTimeout);
    Assert.Equal(ExecutionOutcome.Cancelled, (await execution).Outcome);
    clock.Advance(delay);
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).RateLimitRetryAt);
    Assert.Single(handler.Requests);
  }

  [Theory]
  [InlineData(HttpStatusCode.TooManyRequests, 60)]
  [InlineData(HttpStatusCode.ServiceUnavailable, 1)]
  public async Task BindingChangeDuringBackoffCancelsTheWaitWithoutSendingAnotherRequest(HttpStatusCode status, int retryAfter) {
    var clock = new ManualProviderClock();
    var handler = new ControlledProviderHandler((request, _) => Task.FromResult(Rejected(request, status, retryAfter)));
    await using var fixture = await Fixture.OpenAsync(handler, () => { }, clock);
    Task<SessionExecutionResult> execution = fixture.SendAsync();
    TimeSpan delay = await clock.NextDelayAsync();

    await fixture.ChangeEndpointAsync().WaitAsync(TestTimeout);
    Assert.NotEqual(ExecutionOutcome.Completed, (await execution).Outcome);
    clock.Advance(delay);
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).RateLimitRetryAt);
    Assert.Single(handler.Requests);
  }

  [Theory]
  [InlineData(false, false, true)]
  [InlineData(true, true, false)]
  [InlineData(true, true, true)]
  [InlineData(true, false, false)]
  public async Task NewChildRoutesWithinItsBucketOrWaitsOnTheOriginalProvider(bool down, bool sameBucketAlternative,
      bool originalSupportsImages) {
    const string originalModel = "original-model", alternateModel = "alternate-model";
    const string childTask = "inspect the carmine branch";
    var clock = new ManualProviderClock();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new HttpMessageInvoker(success, false);
    var handler = new ControlledProviderHandler((request, token) => {
      bool onOriginal = request.RequestUri!.Host == "original.invalid";
      if (request.Method == HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
        Content = JsonContent.Create(new { @object = "list", data = new[] { new { id = onOriginal ? originalModel : alternateModel } } })
      });
      return onOriginal && down ? Task.FromResult(RateLimited(request, 601)) : transport.SendAsync(request, token);
    });
    using var providers = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler, retryClock: clock);
    var selector = new ModelSelector(providers);
    ProviderConnection original = await AddProviderAsync("original");
    ProviderConnection alternate = await AddProviderAsync("alternate");
    await providers.SaveModelSettingsAsync(new(original.Id, originalModel, ModelFamily.OpenAI, originalSupportsImages));
    await providers.SaveModelSettingsAsync(new(alternate.Id, alternateModel, ModelFamily.OpenAI, !originalSupportsImages));
    bool receivingSupportsImages = sameBucketAlternative ? !originalSupportsImages : originalSupportsImages;
    using var originalClient = providers.CreateChatClient(original);
    using var alternateClient = providers.CreateChatClient(alternate);
    using var fixtureClient = new ScriptedChatClient(Route);
    var sessions = new SessionManager(store, _ => fixtureClient, [], Path.GetDirectoryName(database.Path)!, selector);
    try {
      var preferences = new PreferenceManager(store);
      preferences.SetBucketModels(ModelBucket.Small, sameBucketAlternative
          ? [new(original.Id, originalModel), new(alternate.Id, alternateModel)] : [new(original.Id, originalModel)]);
      preferences.SetBucketModels(ModelBucket.Medium, [new(alternate.Id, alternateModel)]);
      preferences.SetModelChoice(AuxiliaryModelPurpose.Title, ModelChoice.ForModel(original.Id, originalModel));
      if (down) {
        using var cancelSeed = new CancellationTokenSource();
        Task<ChatResponse> seed = originalClient.GetResponseAsync([new(ChatRole.User, "seed outage")],
            new() { ModelId = originalModel }, cancelSeed.Token);
        Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
        await cancelSeed.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seed.WaitAsync(TestTimeout));
        Assert.Equal(ProviderHealthState.Down, providers.ReadHealth(original.Id).State);
      }

      LlmSelection exact = await selector.ResolveAsync(AuxiliaryModelPurpose.Title, preferences.Read()).WaitAsync(TestTimeout);
      Assert.Equal(original.Id, exact.Connection.Id);
      Assert.Equal(originalModel, exact.ModelId);
      PrimarySession parent = await sessions.CreatePrimaryAsync();
      using var bitmap = new SKBitmap(8, 6);
      using var image = SKImage.FromBitmap(bitmap);
      using var png = image.Encode(SKEncodedImageFormat.Png, 100);
      UserImage attachment = await parent.SaveUserImageAsync(Guid.NewGuid(), png.ToArray());
      UserMessageReceipt accepted = await parent.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "delegate", TestLlmSelection.Default with { SupportsImages = true }, [attachment.ImageId]));
      Guid run = Assert.IsType<Guid>(accepted.ExecutionId);
      if (down && !sameBucketAlternative) {
        Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
        clock.Advance(TimeSpan.FromMinutes(10));
        await WaitUntilAsync(async () => (await parent.ReadSnapshotAsync()).Pauses is { Count: 1 });
        Assert.Equal(new SessionPause(PauseReason.Outage, original.Id, original.Name, 1),
            Assert.Single((await parent.ReadSnapshotAsync()).Pauses!));
        Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post); // Only the seed reached the wire.
      } else {
        Assert.Equal(ExecutionOutcome.Completed,
            (await parent.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
        Assert.Equal(sameBucketAlternative ? "alternate.invalid" : "original.invalid",
            handler.Requests.Last(request => request.Method == HttpMethod.Post).Uri.Host);
        string body = Assert.Single(success.Requests).Body;
        Assert.Equal(receivingSupportsImages, body.Contains("\"input_image\"", StringComparison.Ordinal));
        Assert.NotEqual(receivingSupportsImages, body.Contains("User image attachment omitted", StringComparison.Ordinal));
      }
      StoredTool call = Assert.Single(StoredTools.Read(database));
      if (down && !sameBucketAlternative)
        Assert.Null(call.ResultJson);
      else
        Assert.Contains("hello", call.ResultJson, StringComparison.Ordinal);
      Guid child = store.Sessions.FindSubagentByCall(parent.Id, call.RequestId, call.CallId)!.Id;
      LlmSelection saved = Assert.IsType<LlmSelection>(store.Snapshots.ReadPersisted(child).LatestLlmSelection);
      Assert.Equal(sameBucketAlternative ? alternate.Id : original.Id, saved.Connection.Id);
      Assert.Equal(sameBucketAlternative ? alternateModel : originalModel, saved.ModelId);
      Assert.Equal(receivingSupportsImages, saved.SupportsImages);
    } finally {
      await sessions.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      await providers.ShutdownAsync().WaitAsync(TestTimeout);
    }

    async Task<ProviderConnection> AddProviderAsync(string name) {
      ProviderConnection connection = await providers.AddCustomAsync(new(name, LlmApi.OpenAIResponses,
          new Uri($"https://{name}.invalid/v1/"), AuthenticationMethod.None));
      await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      return connection;
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      // Keep prepasses independent so the test observes only admission of the child's main model.
      if (request.Purpose == "title") return TextUpdates(["Fallback fixture"], token);
      if (request.Purpose?.StartsWith("pruning.", StringComparison.Ordinal) == true)
        return TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token);
      if (request.LastUserText == childTask) {
        IChatClient selected = request.Options!.ModelId == alternateModel ? alternateClient : originalClient;
        return selected.GetStreamingResponseAsync(request.Messages, request.Options, token);
      }
      if (request.Messages.Any(message => message.Role == ChatRole.Tool)) return Complete(token);
      return ToolBatch(token, new FunctionCallContent("start-child", "subagent", new Dictionary<string, object?> {
        ["bucket"] = "small", ["includeUserInput"] = true, ["task"] = childTask
      }));
    }
  }

  [Fact]
  public async Task CancellingAChildProbeHandsOffToOnePrimaryAfterTransportCleanup() {
    const string childTask = "recover the carmine branch";
    const string primaryTask = "independent primary";
    const string model = "fixture-model";
    var clock = new ManualProviderClock();
    var probeStarted = Signal();
    var cleaningProbe = Signal();
    var finishCleanup = Signal();
    var successorStarted = Signal();
    var releaseSuccessor = Signal();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var successTransport = new HttpMessageInvoker(success, false);
    int healthyAttempts = 0;
    var handler = new ControlledProviderHandler(RespondAsync);
    using var providers = new ProviderManager(store, () => new Uri("http://127.0.0.1:1234/auth/callback"), handler,
        retryClock: clock);
    IChatClient? childClient = null;
    IChatClient? primaryClient = null;
    using var fixtureClient = new ScriptedChatClient(Route);
    var sessions = new SessionManager(store, _ => fixtureClient, [], Path.GetDirectoryName(database.Path)!,
        new ModelSelector(providers));
    try {
      ProviderConnection connection = await providers.AddCustomAsync(new("fan-out fixture", LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
      await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      childClient = providers.CreateChatClient(connection);
      primaryClient = providers.CreateChatClient(connection);
      new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, model)]);
      PrimarySession parent = await sessions.CreatePrimaryAsync();
      PrimarySession primary = await sessions.CreatePrimaryAsync();
      PrimarySession otherPrimary = await sessions.CreatePrimaryAsync();
      var selection = new LlmSelection(connection, model, null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await parent.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "fan out", selection));
      Guid executionId = Assert.IsType<Guid>(receipt.ExecutionId);
      TimeSpan retry = await clock.NextDelayAsync();
      var down = providers.ReadHealth(connection.Id);
      Assert.Equal(ProviderHealthState.Down, down.State);
      Assert.Equal(ProviderFailure.RateLimited, down.Reason);
      Assert.NotNull(down.DownSince);
      Assert.NotNull(down.NextProbeAt);

      UserMessageReceipt primaryReceipt = await primary.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, primaryTask, selection));
      UserMessageReceipt otherReceipt = await otherPrimary.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, primaryTask, selection));
      await WaitUntilAsync(() => Task.FromResult(providers.ReadHealth(connection.Id).WaitingCount == 3));
      var waiting = providers.ReadHealth(connection.Id);
      Assert.Equal(3, waiting.WaitingByAgent.Count);
      Assert.Contains(primary.Id, waiting.WaitingByAgent.Keys);
      Assert.Contains(otherPrimary.Id, waiting.WaitingByAgent.Keys);
      Assert.All(waiting.WaitingByAgent.Values, count => Assert.Equal(1, count));
      Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);

      clock.Advance(retry);
      await probeStarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post));
      Assert.Equal(2, providers.ReadHealth(connection.Id).WaitingCount);
      Task stop = parent.StopExecutionAsync();
      await cleaningProbe.Task.WaitAsync(TestTimeout);
      Assert.False(stop.IsCompleted);
      Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post));
      Assert.Equal(2, providers.ReadHealth(connection.Id).WaitingCount);

      finishCleanup.TrySetResult();
      await successorStarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(3, handler.Requests.Count(request => request.Method == HttpMethod.Post));
      Assert.Equal(1, providers.ReadHealth(connection.Id).WaitingCount);
      releaseSuccessor.TrySetResult();
      await stop.WaitAsync(TestTimeout);
      Assert.Equal(ExecutionOutcome.Cancelled, (await parent.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(ExecutionOutcome.Completed, (await primary.WaitForExecutionFinishAsync(
          Assert.IsType<Guid>(primaryReceipt.ExecutionId)).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(ExecutionOutcome.Completed, (await otherPrimary.WaitForExecutionFinishAsync(
          Assert.IsType<Guid>(otherReceipt.ExecutionId)).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(4, handler.Requests.Count(request => request.Method == HttpMethod.Post));
      var recovered = providers.ReadHealth(connection.Id);
      Assert.NotEqual(ProviderHealthState.Down, recovered.State);
      Assert.NotNull(recovered.LastUsefulProgressAt);
      Assert.Equal(0, recovered.WaitingCount);
    } finally {
      finishCleanup.TrySetResult();
      releaseSuccessor.TrySetResult();
      await sessions.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      childClient?.Dispose();
      primaryClient?.Dispose();
      await providers.ShutdownAsync().WaitAsync(TestTimeout);
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      if (request.Purpose == "title") return TextUpdates(["Fan-out fixture"], token);
      if (request.Purpose?.StartsWith("pruning.", StringComparison.Ordinal) == true)
        return TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token);
      if (request.LastUserText == childTask)
        return childClient!.GetStreamingResponseAsync(request.Messages, request.Options, token);
      if (request.LastUserText == primaryTask)
        return primaryClient!.GetStreamingResponseAsync(request.Messages, request.Options, token);
      return ToolBatch(token, Delegate("healthy", childTask));
    }

    async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellation) {
      if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) {
        Content = JsonContent.Create(new { @object = "list", data = new[] { new { id = model, @object = "model" } } })
      };
      int attempt = Interlocked.Increment(ref healthyAttempts);
      if (attempt == 1) return RateLimited(request, 60);
      if (attempt == 2) {
        probeStarted.TrySetResult();
        try {
          await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        } finally {
          cleaningProbe.TrySetResult();
          await finishCleanup.Task;
        }
      }
      if (attempt == 3) {
        successorStarted.TrySetResult();
        await releaseSuccessor.Task.WaitAsync(cancellation);
      }
      return await successTransport.SendAsync(request, cancellation);
    }

    static FunctionCallContent Delegate(string id, string task) => new(id, "subagent", new Dictionary<string, object?> {
      ["bucket"] = "small", ["includeUserInput"] = false, ["task"] = task
    });
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PrimaryResumesItsPausedChildWithoutReplacingThePendingCall(bool restart) {
    const string childTask = "recover the carmine branch";
    const string model = "fixture-model";
    using var database = new TemporaryDatabase();
    using var success = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new HttpMessageInvoker(success, false);
    int inferenceAttempts = 0, assignments = 0;
    Guid sessionId, run, childId, connectionId;
    string directory = Path.GetDirectoryName(database.Path)!;
    IChatClient? childClient = null;
    using var primaryClient = new ScriptedChatClient(Route);
    using (var store = UrdStore.Open(database.Path)) {
      using var providers = OpenProviders(store);
      try {
        await using var sessions = OpenSessions(store, providers);
        ProviderConnection connection = await providers.AddCustomAsync(new("child fixture", LlmApi.OpenAIResponses,
            new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
        connectionId = connection.Id;
        await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
        using var liveChildClient = providers.CreateChatClient(connection);
        childClient = liveChildClient;
        new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, model)]);
        PrimarySession primary = await sessions.CreatePrimaryAsync();
        sessionId = primary.Id;
        var selection = new LlmSelection(connection, model, null, ModelFamily.Other, false);
        UserMessageReceipt sent = await primary.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "delegate", selection));
        run = Assert.IsType<Guid>(sent.ExecutionId);
        await WaitUntilAsync(async () => (await primary.ReadSnapshotAsync()).Pauses is { Count: 1 });
        var notice = Assert.Single((await primary.ReadSnapshotAsync()).Pauses!);
        Assert.Equal(new SessionPause(PauseReason.Quota, connectionId, "child fixture", 1), notice);
        StoredTool pending = Assert.Single(StoredTools.Read(database));
        Assert.Null(pending.ResultJson);
        childId = store.Sessions.FindSubagentByCall(primary.Id, pending.RequestId, pending.CallId)!.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sessions.GetPrimaryAsync(childId));
        // A fresh child would now select the replacement, but paused work must use its saved model.
        new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, "replacement-model")]);
        if (!restart) {
          await ResumeAsync(primary, selection, store);
          return;
        }
        await sessions.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      } finally {
        await providers.ShutdownAsync().WaitAsync(TestTimeout);
      }
    }

    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    using var restartedProviders = OpenProviders(reopened);
    try {
      await using var restartedSessions = OpenSessions(reopened, restartedProviders);
      ProviderConnection saved = await restartedProviders.GetAsync(connectionId);
      using var reopenedChildClient = restartedProviders.CreateChatClient(saved);
      childClient = reopenedChildClient;
      PrimarySession recovered = await restartedSessions.GetPrimaryAsync(sessionId);
      var snapshot = await recovered.ReadSnapshotAsync();
      Assert.Equal(run, snapshot.UnsettledExecutionId);
      Assert.Single(snapshot.Pauses!);
      Assert.True(snapshot.CanContinue);
      Assert.Equal(1, Volatile.Read(ref inferenceAttempts));
      Assert.Null(Assert.Single(StoredTools.Read(database)).ResultJson);
      Assert.False(await restartedSessions.IsSubagentLiveAsync(childId));
      await ResumeAsync(recovered, new(saved, model, null, ModelFamily.Other, false), reopened);
    } finally {
      await restartedProviders.ShutdownAsync().WaitAsync(TestTimeout);
    }

    async Task ResumeAsync(PrimarySession primary, LlmSelection selection, UrdStore store) {
      SessionSnapshot paused = await primary.ReadSnapshotAsync();
      var submission = new ContinuationSubmission(Guid.NewGuid(), 0, run, selection,
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
      ContinuationReceipt accepted = Assert.IsType<ContinuationReceipt>(await primary.ContinueAsync(submission));
      Assert.Equal(run, accepted.ExecutionId);
      Assert.Equal(accepted, await primary.ContinueAsync(submission));
      Assert.Equal(ExecutionOutcome.Completed,
          (await primary.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
      Assert.Null((await primary.ReadSnapshotAsync()).Pauses);
      Assert.Equal(2, Volatile.Read(ref inferenceAttempts));
      Assert.Equal(1, Volatile.Read(ref assignments));
      LlmSelection childSelection = Assert.IsType<LlmSelection>(store.Snapshots.ReadPersisted(childId).LatestLlmSelection);
      Assert.Equal(selection.Connection.Id, childSelection.Connection.Id);
      Assert.Equal(model, childSelection.ModelId);
      StoredTool report = Assert.Single(StoredTools.Read(database));
      Assert.Equal("delegate-child", report.CallId);
      Assert.Equal(ExecutionOutcome.Completed, report.Outcome);
      Assert.Contains("hello", report.ResultJson, StringComparison.Ordinal);
      Assert.Equal(childId, store.Sessions.FindSubagentByCall(primary.Id, report.RequestId, report.CallId)!.Id);
    }

    ProviderManager OpenProviders(UrdStore store) => new(store,
        () => new Uri("http://127.0.0.1:1234/auth/callback"), new ControlledProviderHandler((request, cancellation) => {
          if (request.Method == HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = JsonContent.Create(new { @object = "list", data = new[] { model, "replacement-model" }
                .Select(id => new { id, @object = "model" }) })
          });
          return Interlocked.Increment(ref inferenceAttempts) == 1 ? Task.FromResult(QuotaRejected(request))
              : transport.SendAsync(request, cancellation);
        }));

    SessionManager OpenSessions(UrdStore store, ProviderManager providers) =>
        new(store, _ => primaryClient, [], directory, new ModelSelector(providers));

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      if (request.Purpose == "title") return TextUpdates(["Provider pause fixture"], token);
      if (request.Purpose?.StartsWith("pruning.", StringComparison.Ordinal) == true)
        return TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token);
      if (request.LastUserText == childTask)
        return childClient!.GetStreamingResponseAsync(request.Messages, request.Options, token);
      if (request.Messages.Any(message => message.Role == ChatRole.Tool))
        return Complete(token);
      Interlocked.Increment(ref assignments);
      return ToolBatch(token, new FunctionCallContent("delegate-child", "subagent", new Dictionary<string, object?> {
        ["bucket"] = "small", ["includeUserInput"] = false, ["task"] = childTask
      }));
    }
  }

  private static async Task WaitUntilAsync(Func<Task<bool>> condition) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (!await condition())
      await Task.Delay(10, timeout.Token);
  }

  private static HttpResponseMessage QuotaRejected(HttpRequestMessage request) => new(HttpStatusCode.TooManyRequests) {
    RequestMessage = request,
    Content = new StringContent("""{"error":{"code":"insufficient_quota"}}""")
  };

  private static HttpResponseMessage RateLimited(HttpRequestMessage request, int seconds) =>
      Rejected(request, HttpStatusCode.TooManyRequests, seconds);

  private static HttpResponseMessage Rejected(HttpRequestMessage request, HttpStatusCode status, int seconds) => new(status) {
    RequestMessage = request,
    Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) },
    Content = new StringContent(status == HttpStatusCode.TooManyRequests
        ? """{"error":{"message":"rate limited","type":"rate_limit_error"}}"""
        : """{"error":{"message":"unavailable","type":"server_error"}}""")
  };

  private sealed class Fixture : IAsyncDisposable {
    private readonly UrdStore store;
    private readonly ProviderManager manager;
    private readonly IChatClient client;
    private readonly ProviderConnection connection;

    internal TemporaryDatabase Database { get; }
    internal PrimarySession Session { get; }
    internal UrdStore Store => store;

    private Fixture(TemporaryDatabase database, UrdStore store, ProviderManager manager, IChatClient client,
        ProviderConnection connection, PrimarySession session) {
      Database = database;
      this.store = store;
      this.manager = manager;
      this.client = client;
      this.connection = connection;
      Session = session;
    }

    internal static async Task<Fixture> OpenAsync(HttpMessageHandler handler, Action effect, TimeProvider? retryClock = null) {
      var database = new TemporaryDatabase();
      var store = UrdStore.Open(database.Path);
      var manager = new ProviderManager(store, () => new Uri("http://127.0.0.1:1234/auth/callback"), handler,
          retryClock: retryClock);
      ProviderConnection connection = await manager.AddCustomAsync(new("rate limit fixture", LlmApi.OpenAIResponses,
          new Uri("http://fixture.invalid/v1/"), AuthenticationMethod.None));
      IChatClient client = manager.CreateChatClient(connection);
      var tool = new TestAgentTool("lookup", (_, _, _) => {
        effect();
        return Task.FromResult(new ToolOutput("lookup result", []));
      });
      SessionRecord record = store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!);
      var session = new PrimarySession(record, store, _ => client, new ToolCatalog([tool]));
      return new(database, store, manager, client, connection, session);
    }

    internal Task<ProviderConnection> ChangeEndpointAsync() => manager.UpdateCustomAsync(connection.Id,
        new(connection.Name, connection.Api, new Uri("https://replacement.invalid/v1/"), connection.Authentication));

    internal async Task<UserMessageReceipt> SubmitAsync(string text) {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, selection));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      return receipt;
    }

    internal async Task<SessionExecutionResult> SendAsync() {
      UserMessageReceipt receipt = await SubmitAsync("go");
      return await Session.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout);
    }

    public async ValueTask DisposeAsync() {
      try {
        await Session.StopAcceptingUserMessagesAsync();
        await Session.StopExecutionAsync().WaitAsync(TestTimeout);
        await manager.ShutdownAsync().WaitAsync(TestTimeout);
      } finally {
        client.Dispose();
        manager.Dispose();
        store.Dispose();
        Database.Dispose();
      }
    }
  }
}
