using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Security;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

// Keeps the real HTTP wire contract for session commands and bounded message content.
public sealed class SessionRoutesTests {
  private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
    PropertyNameCaseInsensitive = false,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
  };

  [Fact]
  public async Task SubmissionPresentationUsesTranscriptWireAndOnlyExposesAcceptedReceipts() {
    using var database = new TemporaryDatabase();
    Guid session, accepted = Guid.NewGuid(), refused = Guid.NewGuid(), attachment = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      using var bitmap = new SKBitmap(8, 6);
      using SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
      await store.UserImages.SaveAsync(session, attachment, png.ToArray(), default);
      store.UserMessages.Submit(session, 0,
          new(accepted, 0, "**hello**", TestLlmSelection.Default with { SupportsImages = true }, [attachment]), true, Guid.NewGuid());
      store.UserMessages.Submit(session, 0, new(refused, 1, "no", TestLlmSelection.Default), true, Guid.NewGuid());
    }
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    string PathFor(Guid id) => $"/api/sessions/{session}/message-submissions/{id}/presentation";

    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, PathFor(accepted));
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Assert.False(body.RootElement.GetProperty("truncated").GetBoolean());
    JsonElement image = Assert.Single(body.RootElement.GetProperty("images").EnumerateArray());
    Assert.Equal(new UserImage(attachment, 8, 6), image.Deserialize<UserImage>(json));
    JsonElement block = Assert.Single(body.RootElement.GetProperty("markdown").EnumerateArray());
    Assert.Equal("markdown", block.GetProperty("kind").GetString());
    Assert.Contains(block.GetProperty("contexts").EnumerateArray(), context =>
        context.GetProperty("kind").GetString() == "strong");
    Assert.Contains("hello", block.GetRawText());
    using HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Get, PathFor(Guid.NewGuid()));
    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    using HttpResponseMessage rejected = await RequestAsync(server.Client, HttpMethod.Get, PathFor(refused));
    Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
  }

  [Fact]
  public async Task OperationInterruptDoesNotNeedAnExecutionIdAndQueueHoldHasAnAddressedRelease() {
    using var database = new TemporaryDatabase();
    Guid sessionId = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path))
      store.Sessions.CreatePrimary(sessionId);
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        testProfileProtector: UnavailableProfileSecretProtector.Instance);
    await server.WaitForReadyAsync();
    string path = $"/api/sessions/{sessionId}";
    var message = new UserMessageSubmission(Guid.NewGuid(), 0, "interrupted", TestLlmSelection.Default);
    using HttpResponseMessage stop = await RequestAsync(server.Client, HttpMethod.Post,
        $"{path}/message-submissions/{message.SubmissionId}/interrupt", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
    Assert.Equal(new OperationInterruptReceipt(message.SubmissionId, OperationInterruptStatus.Prevented),
        await stop.Content.ReadFromJsonAsync<OperationInterruptReceipt>(json));
    using HttpResponseMessage late = await RequestAsync(server.Client, HttpMethod.Post, $"{path}/message-submissions",
        JsonContent.Create(message, options: json));
    Assert.Equal(HttpStatusCode.OK, late.StatusCode);
    UserMessageReceipt refused = Assert.IsType<UserMessageReceipt>(await late.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    Assert.Equal(MessageRefusalReason.Stopping, refused.RefusalReason);
    Assert.Equal(message, refused.Submission);

    Guid continuation = Guid.NewGuid();
    using HttpResponseMessage interruptedContinuation = await RequestAsync(server.Client, HttpMethod.Post,
        $"{path}/continuations/{continuation}/interrupt", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, interruptedContinuation.StatusCode);
    Assert.Equal(new OperationInterruptReceipt(continuation, OperationInterruptStatus.Prevented),
        await interruptedContinuation.Content.ReadFromJsonAsync<OperationInterruptReceipt>(json));

    Guid prompt = Guid.NewGuid(), resume = Guid.NewGuid();
    using HttpResponseMessage hold = await RequestAsync(server.Client, HttpMethod.Post, $"{path}/prompt-queue/{prompt}/interrupt", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, hold.StatusCode);
    OperationInterruptReceipt holding = Assert.IsType<OperationInterruptReceipt>(
        await hold.Content.ReadFromJsonAsync<OperationInterruptReceipt>(json));
    Assert.Equal(OperationInterruptStatus.Requested, holding.Status);
    Assert.Null(holding.ExecutionId);
    Guid checkpoint = Assert.IsType<Guid>(holding.InterruptId);
    using HttpResponseMessage snapshot = await RequestAsync(server.Client, HttpMethod.Get, $"{path}/snapshot");
    Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
    SessionSnapshot paused = Assert.IsType<SessionSnapshot>(await snapshot.Content.ReadFromJsonAsync<SessionSnapshot>(json));
    Assert.Equal(checkpoint, paused.PromptQueueInterruptId);

    var queued = new UserMessageSubmission(prompt, 0, "wait for credentials", TestLlmSelection.Create(
        TestLlmSelection.Default.Connection with { Authentication = AuthenticationMethod.ApiKey }));
    using HttpResponseMessage enqueue = await RequestAsync(server.Client, HttpMethod.Post, $"{path}/prompt-queue",
        JsonContent.Create(queued, options: json));
    Assert.Equal(HttpStatusCode.OK, enqueue.StatusCode);
    string resumePath = $"{path}/prompt-queue/resumptions/{resume}";
    using HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Get, resumePath);
    Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
    Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
    Assert.Equal("null", await missing.Content.ReadAsStringAsync());
    using HttpResponseMessage release = await RequestAsync(server.Client, HttpMethod.Post,
        $"{path}/prompt-queue/interrupts/{checkpoint}/resume/{resume}", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, release.StatusCode);
    var expected = new PromptQueueResumeReceipt(resume, checkpoint, PromptQueueResumeStatus.Released);
    Assert.Equal(expected, await release.Content.ReadFromJsonAsync<PromptQueueResumeReceipt>(json));
    using HttpResponseMessage waiting = await RequestAsync(server.Client, HttpMethod.Get, $"{path}/snapshot");
    Assert.Equal(HttpStatusCode.OK, waiting.StatusCode);
    using JsonDocument waitingBody = JsonDocument.Parse(await waiting.Content.ReadAsStringAsync());
    Assert.Equal(resume, waitingBody.RootElement.GetProperty("promptQueueResumeOperationId").GetGuid());

    using HttpResponseMessage stopRelease = await RequestAsync(server.Client, HttpMethod.Post, $"{resumePath}/interrupt", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, stopRelease.StatusCode);
    OperationInterruptReceipt stopped = Assert.IsType<OperationInterruptReceipt>(
        await stopRelease.Content.ReadFromJsonAsync<OperationInterruptReceipt>(json));
    Assert.Equal(OperationInterruptStatus.Requested, stopped.Status);
    using HttpResponseMessage retained = await RequestAsync(server.Client, HttpMethod.Get, resumePath);
    Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
    Assert.Equal(expected, await retained.Content.ReadFromJsonAsync<PromptQueueResumeReceipt>(json));
    using HttpResponseMessage reheld = await RequestAsync(server.Client, HttpMethod.Get, $"{path}/snapshot");
    SessionSnapshot heldAgain = Assert.IsType<SessionSnapshot>(await reheld.Content.ReadFromJsonAsync<SessionSnapshot>(json));
    Assert.Equal(stopped.InterruptId, heldAgain.PromptQueueInterruptId);
    Assert.Null(heldAgain.PromptQueueResumeOperationId);
  }

  [Fact]
  public async Task PromptQueueReceiptsAndRemovalAreSharedWhileInterrupted() {
    using var database = new TemporaryDatabase();
    Guid session, run = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "initial", TestLlmSelection.Default), true, run);
      store.Executions.RequestInterrupt(new(session, run, 0));
    }
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    string path = $"/api/sessions/{session}/prompt-queue";
    var first = new UserMessageSubmission(Guid.NewGuid(), 0, "first", TestLlmSelection.Default);
    var second = first with { SubmissionId = Guid.NewGuid(), Text = "second" };
    foreach (UserMessageSubmission submission in new[] { first, second, first }) {
      using HttpResponseMessage posted = await RequestAsync(server.Client, HttpMethod.Post, path,
          JsonContent.Create(submission, options: json));
      Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
      AssertPrivateResponse(posted);
      Assert.Equal(new PromptQueueReceipt(session, submission, PromptQueueStatus.Queued),
          await posted.Content.ReadFromJsonAsync<PromptQueueReceipt>(json));
    }
    await AssertQueueAsync(first, second);

    using HttpResponseMessage conflict = await RequestAsync(server.Client, HttpMethod.Post, path,
        JsonContent.Create(first with { Text = "different" }, options: json));
    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    using HttpResponseMessage removed = await RequestAsync(server.Client, HttpMethod.Delete, $"{path}/{first.SubmissionId}");
    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
    using HttpResponseMessage receipt = await RequestAsync(server.Client, HttpMethod.Get, $"{path}/{first.SubmissionId}");
    Assert.Equal(new PromptQueueReceipt(session, first, PromptQueueStatus.Removed),
        await receipt.Content.ReadFromJsonAsync<PromptQueueReceipt>(json));
    await AssertQueueAsync(second);

    using HttpResponseMessage cleared = await RequestAsync(server.Client, HttpMethod.Delete, path);
    Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
    await AssertQueueAsync();

    async Task AssertQueueAsync(params UserMessageSubmission[] expected) {
      using HttpResponseMessage read = await RequestAsync(server.Client, HttpMethod.Get, path);
      Assert.Equal(HttpStatusCode.OK, read.StatusCode);
      AssertPrivateResponse(read);
      var queue = Assert.IsType<PromptQueueView>(await read.Content.ReadFromJsonAsync<PromptQueueView>(json));
      Assert.Equal(session, queue.SessionId);
      Assert.True(queue.Held);
      Assert.Equal(expected, queue.Entries.Select(entry => entry.Submission));
    }
  }

  [Fact]
  public async Task WorkingTimeSnapshotUsesCamelCaseCategories() {
    using var database = new TemporaryDatabase();
    Guid session, run = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, run);
      var checkpoint = new WorkingTimeCheckpoint(30, [
        new(SessionWorkingTimeCategory.Model, "generation", null, 10),
        new(SessionWorkingTimeCategory.BackgroundWait, null, true, 20)
      ]);
      Assert.NotNull(store.Executions.TryFinish(session, run, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, checkpoint).Result);
    }
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();

    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, $"/api/sessions/{session}/snapshot");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    JsonElement time = body.RootElement.GetProperty("workingTime");
    Assert.Equal(30, time.GetProperty("completedMilliseconds").GetInt64());
    JsonElement breakdown = time.GetProperty("breakdown");
    Assert.Equal(JsonValueKind.Null, breakdown.GetProperty("active").ValueKind);
    JsonElement[] completed = breakdown.GetProperty("completed").EnumerateArray().ToArray();
    JsonElement model = Assert.Single(completed, item => item.GetProperty("category").GetString() == "model");
    Assert.Equal("generation", model.GetProperty("kind").GetString());
    JsonElement background = Assert.Single(completed, item => item.GetProperty("category").GetString() == "backgroundWait");
    Assert.True(background.GetProperty("overlap").GetBoolean());
  }

  [Fact]
  public async Task SessionProviderChoicesAreIndependentOfLaterDefaultsAndOtherSessions() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    Guid personal = Guid.NewGuid();
    Guid work = Guid.NewGuid();

    Guid original = await CreateAsync();
    Assert.Null(await ReadAsync(original));
    await SetDefaultAsync([personal]);
    Guid next = await CreateAsync();
    await SetDefaultAsync([work]);
    Guid latest = await CreateAsync();
    Assert.Null(await ReadAsync(original));
    Assert.Equal(new[] { personal }, await ReadAsync(next));
    Assert.Equal(new[] { work }, await ReadAsync(latest));

    using HttpResponseMessage set = await RequestAsync(server.Client, HttpMethod.Post, PathFor(next),
        JsonBody("""{"connectionIds":[]}"""));
    Assert.Equal(HttpStatusCode.OK, set.StatusCode);
    AssertPrivateResponse(set);
    Assert.Empty((await ReadAsync(next))!);
    Assert.Equal(new[] { work }, await ReadAsync(latest));

    async Task<Guid> CreateAsync() {
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
      Assert.Equal(HttpStatusCode.Created, response.StatusCode);
      using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      return body.RootElement.GetProperty("sessionId").GetGuid();
    }

    async Task SetDefaultAsync(Guid[] ids) {
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Post,
          "/api/preferences/subagent-providers", JsonContent.Create(new { connectionIds = ids }));
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    async Task<Guid[]?> ReadAsync(Guid sessionId) {
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, PathFor(sessionId));
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      return body.RootElement.GetProperty("connectionIds").Deserialize<Guid[]>();
    }

    static string PathFor(Guid sessionId) => $"/api/sessions/{sessionId:D}/subagent-providers";
  }

  [Fact]
  public async Task CreateSendReceiptSnapshotAndContentKeepTheirWireShape() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();

    using HttpResponseMessage created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    AssertPrivateResponse(created);
    using JsonDocument createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
    Guid sessionId = createdBody.RootElement.GetProperty("sessionId").GetGuid();
    Assert.Equal($"/api/sessions/{sessionId}/snapshot", created.Headers.Location?.OriginalString);

    using (HttpResponseMessage absent = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/message-submissions/{Guid.NewGuid()}")) {
      Assert.Equal(HttpStatusCode.OK, absent.StatusCode);
      AssertPrivateResponse(absent);
      using JsonDocument body = JsonDocument.Parse(await absent.Content.ReadAsStringAsync());
      Assert.Equal(JsonValueKind.Null, body.RootElement.ValueKind);
    }

    LlmSelection selection = TestLlmSelection.Default with { ReasoningEffort = "high" };
    string text = string.Concat(Enumerable.Repeat("wire content é🙂", 1200));
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, text, selection);
    using HttpResponseMessage sent = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(submission, options: json));
    Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
    AssertPrivateResponse(sent);
    Assert.Equal("application/json", sent.Content.Headers.ContentType?.MediaType);
    UserMessageReceipt receipt = Assert.IsType<UserMessageReceipt>(await sent.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    Assert.Equal(submission, receipt.Submission);
    using (JsonDocument body = JsonDocument.Parse(await sent.Content.ReadAsStringAsync())) {
      JsonElement wireSelection = body.RootElement.GetProperty("submission").GetProperty("llmSelection");
      Assert.Equal(selection, wireSelection.Deserialize<LlmSelection>(json));
      Assert.Equal("high", wireSelection.GetProperty("reasoningEffort").GetString());
      Assert.Equal("custom", wireSelection.GetProperty("connection").GetProperty("route").GetString());
      Assert.Equal("openAIResponses", wireSelection.GetProperty("connection").GetProperty("api").GetString());
    }

    using (HttpResponseMessage retry = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(submission, options: json))) {
      Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
      AssertPrivateResponse(retry);
      Assert.Equal(receipt, await retry.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    }
    using (HttpResponseMessage conflict = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions",
        JsonContent.Create(submission with { Text = "changed" }, options: json))) {
      Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
      AssertPrivateResponse(conflict);
    }
    using (HttpResponseMessage retained = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/message-submissions/{submission.SubmissionId}")) {
      Assert.Equal(receipt, await retained.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    }

    SessionSnapshot snapshot = await HttpTest.SettledAsync(receipt.ExecutionId!.Value, () => ReadSnapshotAsync(server.Client, sessionId));
    Assert.Equal(selection, snapshot.LatestLlmSelection);
    Assert.NotNull(snapshot.FirstUserPreview);
    Assert.InRange(snapshot.FirstUserPreview.Length, 1, 256);
    Assert.StartsWith(snapshot.FirstUserPreview, text, StringComparison.Ordinal);

    var message = new MessageRef(receipt.ExecutionId.Value, submission.SubmissionId, MessageRole.User, snapshot.HistoryRevision);
    var cursor = new MessageContentCursor(message, 0, 0);
    string contentPath = $"/api/sessions/{sessionId}/content?executionId={cursor.Message.ExecutionId}"
        + $"&messageId={cursor.Message.MessageId}&role=user&historyRevision={cursor.Message.HistoryRevision}"
        + "&segmentIndex=0&utf8Offset=0";
    using HttpResponseMessage content = await RequestAsync(server.Client, HttpMethod.Get, contentPath);
    Assert.Equal(HttpStatusCode.OK, content.StatusCode);
    AssertPrivateResponse(content);
    MessageContentPage page = Assert.IsType<MessageContentPage>(await content.Content.ReadFromJsonAsync<MessageContentPage>(json));
    Assert.Equal(cursor, page.From);
    Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(page.Text), 1, 16 * 1024);
    Assert.True(page.HasMore);
    var savedText = new System.Text.StringBuilder(page.Text);
    while (page.HasMore) {
      MessageContentCursor next = page.Next;
      string nextPath = $"/api/sessions/{sessionId}/content?executionId={next.Message.ExecutionId}"
          + $"&messageId={next.Message.MessageId}&role=user&historyRevision={next.Message.HistoryRevision}"
          + $"&segmentIndex={next.SegmentIndex}&utf8Offset={next.Utf8Offset}";
      using HttpResponseMessage remainder = await RequestAsync(server.Client, HttpMethod.Get, nextPath);
      Assert.Equal(HttpStatusCode.OK, remainder.StatusCode);
      page = Assert.IsType<MessageContentPage>(await remainder.Content.ReadFromJsonAsync<MessageContentPage>(json));
      Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(page.Text), 1, 16 * 1024);
      savedText.Append(page.Text);
    }
    Assert.Equal(text, savedText.ToString());
  }

  [Fact]
  public async Task NotSentListingSurvivesLaterRunAndReloadWithSourceOnlyOnReceiptRoute() {
    using var database = new TemporaryDatabase();
    Guid sessionId, run = Guid.NewGuid();
    string text = string.Concat(Enumerable.Repeat("not sent 🙂", 4000));
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, text, TestLlmSelection.Default);
    UserMessageReceipt receipt;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      sessionId = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var identity = new ExecutionIdentity(sessionId, run, 0);
      receipt = store.UserMessages.Submit(sessionId, 0, submission, true, run).Receipt;
      Guid request = store.Executions.CreateNextRequest(identity)!.RequestId;
      Assert.True(store.LlmResponses.CompleteRequest(identity, new(request, ExecutionOutcome.Failed)));
      Assert.NotNull(store.Executions.TryFinish(sessionId, run, ExecutionOutcome.Failed));
    }

    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    var later = new UserMessageSubmission(Guid.NewGuid(), 0, "later run", TestLlmSelection.Default);
    using (HttpResponseMessage accepted = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(later, options: json))) {
      UserMessageReceipt next = (await accepted.Content.ReadFromJsonAsync<UserMessageReceipt>(json))!;
      await HttpTest.SettledAsync(next.ExecutionId!.Value, () => ReadSnapshotAsync(server.Client, sessionId));
    }
    using (HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/not-sent")) {
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      AssertPrivateResponse(response);
      NotSentPage page = (await response.Content.ReadFromJsonAsync<NotSentPage>(json))!;
      NotSentInput input = Assert.Single(page.Inputs);
      Assert.Equal(submission.SubmissionId, input.SubmissionId);
      Assert.Equal(run, input.ExecutionId);
      Assert.InRange(input.Preview.Length, 1, 256);
      Assert.StartsWith(input.Preview, text, StringComparison.Ordinal);
      Assert.Null(page.NextCursor);
      Assert.DoesNotContain(text, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
    using (HttpResponseMessage source = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/message-submissions/{submission.SubmissionId}"))
      Assert.Equal(receipt, await source.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    using (HttpResponseMessage retry = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(submission, options: json)))
      Assert.Equal(receipt, await retry.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
    using HttpResponseMessage missing = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{Guid.NewGuid()}/not-sent");
    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
  }

  [Fact]
  public async Task ContinuationReceiptIsRetainedAndMissingPendingInputRemovalReturnsFalse() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    using HttpResponseMessage created = await RequestAsync(server.Client, HttpMethod.Post,
        "/api/sessions", JsonBody("{}"));
    using JsonDocument createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
    Guid sessionId = createdBody.RootElement.GetProperty("sessionId").GetGuid();

    var message = new UserMessageSubmission(Guid.NewGuid(), 0, "initial", TestLlmSelection.Default);
    using HttpResponseMessage sent = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(message, options: json));
    UserMessageReceipt accepted = (await sent.Content.ReadFromJsonAsync<UserMessageReceipt>(json))!;
    SessionSnapshot completed = await HttpTest.SettledAsync(accepted.ExecutionId!.Value,
        () => ReadSnapshotAsync(server.Client, sessionId));
    Assert.True(completed.CanContinue);

    var continuation = new ContinuationSubmission(Guid.NewGuid(), completed.HistoryRevision,
        completed.LastSettlement!.ExecutionId, TestLlmSelection.Default, ResumePaused: false);
    using HttpResponseMessage continued = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/continuations", JsonContent.Create(continuation, options: json));
    Assert.Equal(HttpStatusCode.OK, continued.StatusCode);
    ContinuationReceipt receipt = (await continued.Content.ReadFromJsonAsync<ContinuationReceipt>(json))!;
    Assert.Equal(continuation.OperationId, receipt.ExecutionId);
    using (HttpResponseMessage retained = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/continuations/{continuation.OperationId}")) {
      Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
      Assert.Equal(receipt, await retained.Content.ReadFromJsonAsync<ContinuationReceipt>(json));
    }
    using (HttpResponseMessage absent = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/sessions/{sessionId}/continuations/{Guid.NewGuid()}")) {
      Assert.Equal(HttpStatusCode.OK, absent.StatusCode);
      Assert.Equal("null", await absent.Content.ReadAsStringAsync());
    }

    ContinuationSubmission stale = continuation with {
      OperationId = Guid.NewGuid(), ExpectedHistoryRevision = completed.HistoryRevision + 1
    };
    using (HttpResponseMessage conflict = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/continuations", JsonContent.Create(stale, options: json)))
      Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

    await HttpTest.SettledAsync(receipt.ExecutionId, () => ReadSnapshotAsync(server.Client, sessionId));
    using (HttpResponseMessage missingInput = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/sessions/{sessionId}/executions/{receipt.ExecutionId}/pending-inputs/{Guid.NewGuid()}/remove",
        JsonBody("{}"))) {
      Assert.Equal(HttpStatusCode.OK, missingInput.StatusCode);
      Assert.False(await missingInput.Content.ReadFromJsonAsync<bool>());
    }
  }

  private static async Task<SessionSnapshot> ReadSnapshotAsync(HttpClient client, Guid sessionId) {
    using HttpResponseMessage response = await RequestAsync(client, HttpMethod.Get, $"/api/sessions/{sessionId}/snapshot");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertPrivateResponse(response);
    return Assert.IsType<SessionSnapshot>(await response.Content.ReadFromJsonAsync<SessionSnapshot>(json));
  }
}
