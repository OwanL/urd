using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ResponsesSocketRunTests {
  private const string Request = "{\"model\":\"model\",\"input\":[{\"role\":\"user\",\"content\":\"hello\"}]}";
  private const string Created = "{\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\"}}";
  private const string Completion = "{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\"}]}}";
  private const string Followup = "{\"model\":\"model\",\"input\":[{\"role\":\"user\",\"content\":\"hello\"},{\"type\":\"message\"},{\"role\":\"user\",\"content\":\"next\"}]}";

  [Fact]
  public void CompatibleRoutesCannotOptIntoTheOpenAiSocketByUrlOrProtocol() {
    var plan = CreateState().Connection;
    var api = plan with { Route = ProviderRoute.OpenAI, Authentication = AuthenticationMethod.ApiKey };
    Assert.True(plan.SupportsResponsesSocket);
    Assert.True(api.SupportsResponsesSocket);
    foreach (var binding in new[] {
        plan with { Authentication = AuthenticationMethod.ApiKey }, api with { Route = ProviderRoute.Custom },
        api with { Api = LlmApi.OpenAIChatCompletions }, plan with { Route = ProviderRoute.GitHubCopilot },
        plan with { Endpoint = new Uri("https://example.invalid/v1/") }, api with { Endpoint = new Uri("http://api.openai.com/v1/") },
        api with { Endpoint = new Uri("https://api.openai.com/v1/?other") }
    }) Assert.False(binding.SupportsResponsesSocket);
  }

  [Fact]
  public async Task PendingFallbackBelongsOnlyToTheNextMatchingSessionRun() {
    var recovery = new ResponsesSocketFallback();
    var state = CreateState();
    Guid session = Guid.NewGuid();
    using (var interrupted = new ResponsesSocketRun(fallback: recovery))
      interrupted.ScheduleHttpFallback(state);

    await AssertSocketAsync(new(), state, Guid.NewGuid());
    await AssertSocketAsync(recovery, state with { Generation = state.Generation + 1 }, session);
    await AssertSocketAsync(recovery, state with { CredentialVersion = state.CredentialVersion + 1 }, session);
    await AssertSocketAsync(recovery, CreateState(), session);
    using (var resumed = new ResponsesSocketRun(fallback: recovery)) {
      Assert.Null(await resumed.OpenTurnAsync(state, session, Connect, default));
      Assert.Null(await resumed.OpenTurnAsync(state, session, Connect, default));
      using var renewed = await resumed.OpenTurnAsync(state with { CredentialVersion = state.CredentialVersion + 1 }, session, Connect, default);
      Assert.NotNull(renewed);
      Assert.False(resumed.ReusedConnection);
    }
    await AssertSocketAsync(recovery, state, session);

    static Task<WebSocket> Connect(string token, Guid? id, CancellationToken ct) =>
        Task.FromResult<WebSocket>(new ScriptedWebSocket());

    static async Task AssertSocketAsync(ResponsesSocketFallback recovery, ProviderState state, Guid session) {
      using var run = new ResponsesSocketRun(fallback: recovery);
      using HttpClient? turn = await run.OpenTurnAsync(state, session, Connect, default);
      Assert.NotNull(turn);
      run.EndTurn(false);
    }
  }

  [Fact]
  public async Task HandshakeTimeoutLatchesHttpAndDisposesLateSocket() {
    var clock = new ManualProviderClock();
    using var run = new ResponsesSocketRun(clock);
    var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
    int attempts = 0;
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken cancellationToken) { attempts++; return pending.Task; }
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();

    Task<HttpClient?> opening = run.OpenTurnAsync(state, session, Connect, default);
    Assert.Equal(TimeSpan.FromSeconds(10), await clock.NextDelayAsync());
    clock.Advance(TimeSpan.FromSeconds(10));
    Assert.Null(await opening.WaitAsync(TimeSpan.FromSeconds(2)));
    Assert.Null(await run.OpenTurnAsync(state, session, Connect, default));
    Assert.Equal(1, attempts);
    var late = new ScriptedWebSocket();
    pending.SetResult(late);
    await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
  }

  [Fact]
  public async Task CallerCancellationDuringHandshakePropagatesWithoutLatchingHttp() {
    using var run = new ResponsesSocketRun();
    using var cancellation = new CancellationTokenSource();
    var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken cancellationToken) { started.SetResult(); return pending.Task; }
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    Task<HttpClient?> opening = run.OpenTurnAsync(state, session, Connect, cancellation.Token);
    await started.Task;
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
    var late = new ScriptedWebSocket();
    pending.SetResult(late);
    await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var fresh = new ScriptedWebSocket();
    using HttpClient? turn = await run.OpenTurnAsync(state, session, (_, _, _) => Task.FromResult<WebSocket>(fresh), default);
    Assert.NotNull(turn);
    run.EndTurn(false);
  }

  [Theory]
  [InlineData("session")]
  [InlineData("connection")]
  [InlineData("credential")]
  [InlineData("generation")]
  [InlineData("closed")]
  public async Task StaleScopeOrSocketDisposesAndResetsContinuation(string change) {
    using var run = new ResponsesSocketRun();
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    var first = new ScriptedWebSocket(Created, Completion);
    var second = new ScriptedWebSocket(Created, Completion);
    int attempts = 0;
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken cancellationToken) {
      Assert.Equal(attempts > 0 && change == "credential" ? "renewed" : "token", token);
      return Task.FromResult<WebSocket>(++attempts == 1 ? first : second);
    }
    using (HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!) {
      using var response = await turn.PostAsync("http://local/", new StringContent(Request));
      await response.Content.ReadAsStringAsync();
    }
    run.EndTurn(true);
    if (change == "session") session = Guid.NewGuid();
    if (change == "connection") state = state with { Connection = state.Connection with { Id = Guid.NewGuid() } };
    if (change == "credential") state = state with {
      CredentialVersion = state.CredentialVersion + 1, Credentials = state.Credentials! with { AccessToken = "renewed" }
    };
    if (change == "generation") state = state with { Generation = state.Generation + 1 };
    if (change == "closed") first.Close();

    using HttpClient next = (await run.OpenTurnAsync(state, session, Connect, default))!;
    Assert.True(first.Disposed.Task.IsCompleted);
    using var nextResponse = await next.PostAsync("http://local/", new StringContent(Followup));
    using var frame = JsonDocument.Parse(Assert.Single(second.Frames));
    Assert.False(frame.RootElement.TryGetProperty("previous_response_id", out _));
    Assert.Equal(3, frame.RootElement.GetProperty("input").GetArrayLength());
    Assert.Equal(2, attempts);
    run.EndTurn(false);
    Assert.True(second.Disposed.Task.IsCompleted);
  }

  [Theory]
  [InlineData(0, 54_999, false)]
  [InlineData(0, 55_000, true)]
  [InlineData(0, 60_100, true)]
  [InlineData(3_299_999, 0, false)]
  [InlineData(3_300_000, 0, true)]
  public async Task ReuseExpiresBeforeNextTurn(int replyAtMs, int idleMs, bool expired) {
    var clock = new ManualProviderClock();
    using var run = new ResponsesSocketRun(clock);
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    var first = new ScriptedWebSocket(Created, Completion);
    var second = new ScriptedWebSocket();
    int attempts = 0;
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken cancellationToken) => Task.FromResult<WebSocket>(++attempts == 1 ? first : second);
    using (HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!) {
      using var request = new HttpRequestMessage(HttpMethod.Post, "http://local/") { Content = new StringContent(Request) };
      using var response = await turn.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
      clock.Advance(TimeSpan.FromMilliseconds(replyAtMs));
      Assert.Contains("event: response.completed", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
    run.EndTurn(true);
    clock.Advance(TimeSpan.FromMilliseconds(idleMs));
    Assert.Equal(WebSocketState.Open, first.State);

    using HttpClient next = (await run.OpenTurnAsync(state, session, Connect, default))!;
    Assert.Equal(!expired, run.ReusedConnection);
    Assert.Equal(expired, first.Disposed.Task.IsCompleted);
    Assert.Equal(expired ? 2 : 1, attempts);
    using var nextRequest = new HttpRequestMessage(HttpMethod.Post, "http://local/") { Content = new StringContent(Followup) };
    using var nextResponse = await next.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead);
    using var frame = JsonDocument.Parse(expired ? Assert.Single(second.Frames) : first.Frames[1]);
    using var expected = JsonDocument.Parse(Followup);
    JsonElement input = expected.RootElement.GetProperty("input");
    if (expired) {
      Assert.Single(first.Frames);
      Assert.False(frame.RootElement.TryGetProperty("previous_response_id", out _));
      Assert.True(JsonElement.DeepEquals(input, frame.RootElement.GetProperty("input")));
    } else {
      Assert.Empty(second.Frames);
      Assert.Equal("resp_1", frame.RootElement.GetProperty("previous_response_id").GetString());
      Assert.True(JsonElement.DeepEquals(input[2], Assert.Single(frame.RootElement.GetProperty("input").EnumerateArray())));
    }
    run.EndTurn(false);
  }

  [Fact]
  public async Task ExpiredSocketHandshakeFailureLatchesHttpFallback() {
    var clock = new ManualProviderClock();
    using var run = new ResponsesSocketRun(clock);
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    var socket = new ScriptedWebSocket(Created, Completion);
    int attempts = 0;
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken ct) => ++attempts == 1 ?
        Task.FromResult<WebSocket>(socket) : Task.FromException<WebSocket>(new WebSocketException());
    using (HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!) {
      using var response = await turn.PostAsync("http://local/", new StringContent(Request));
      await response.Content.ReadAsStringAsync();
    }
    run.EndTurn(true);
    clock.Advance(TimeSpan.FromSeconds(55));
    Assert.Null(await run.OpenTurnAsync(state, session, Connect, default));
    Assert.True(socket.Disposed.Task.IsCompleted);
    Assert.Null(await run.OpenTurnAsync(state, session, Connect, default));
    Assert.Equal(2, attempts);
    Assert.Single(socket.Frames);
  }

  [Theory]
  [InlineData(Request, -1)]
  [InlineData(Request, 1)]
  [InlineData("{", 0)]
  public async Task WrongLengthOrMalformedJsonFailsBeforeSend(string body, int lengthError) {
    using var run = new ResponsesSocketRun();
    var socket = new ScriptedWebSocket(Created, Completion);
    using var turn = await run.OpenTurnAsync(CreateState(), Guid.NewGuid(), (_, _, _) => Task.FromResult<WebSocket>(socket), default);
    using var content = new StringContent(body);
    content.Headers.ContentLength += lengthError;

    var error = await Assert.ThrowsAsync<HttpRequestException>(() => turn!.PostAsync("http://local/", content));
    if (lengthError > 0)
      Assert.IsType<InvalidDataException>(error.InnerException); // Short writes must fail before parsing unwritten bytes.
    Assert.False(run.SendStarted);
    Assert.Empty(socket.Frames);
    Assert.True(socket.Disposed.Task.IsCompleted);
  }

  [Fact]
  public async Task CancellationDuringRequestCopyAbandonsTheTurnBeforeSend() {
    using var run = new ResponsesSocketRun();
    var socket = new ScriptedWebSocket();
    using var turn = await run.OpenTurnAsync(CreateState(), Guid.NewGuid(), (_, _, _) => Task.FromResult<WebSocket>(socket), default);
    using var stop = new CancellationTokenSource();
    var pipe = new Pipe();
    await using var writer = pipe.Writer.AsStream();
    using var content = new StreamContent(pipe.Reader.AsStream());
    content.Headers.ContentLength = Request.Length;
    await writer.WriteAsync("{"u8.ToArray());

    var pending = turn!.PostAsync("http://local/", content, stop.Token);
    Assert.False(pending.IsCompleted);
    await stop.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    Assert.False(run.SendStarted);
    Assert.Empty(socket.Frames);
    Assert.True(socket.Disposed.Task.IsCompleted);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task LargeOrUnsizedRequestsStillSendTheFullInput(bool knownLength) {
    using var run = new ResponsesSocketRun();
    var socket = new ScriptedWebSocket(Created, Completion);
    using var turn = await run.OpenTurnAsync(CreateState(), Guid.NewGuid(), (_, _, _) => Task.FromResult<WebSocket>(socket), default);
    string input = knownLength ? new string('x', 1024 * 1024) : "unsized";
    using var content = new StringContent(Request.Replace("hello", input, StringComparison.Ordinal));
    if (!knownLength) {
      content.Headers.ContentLength = null;
      Assert.Null(content.Headers.ContentLength);
    }
    using var response = await turn!.PostAsync("http://local/", content);

    using var frame = JsonDocument.Parse(Assert.Single(socket.Frames));
    Assert.Equal(input, frame.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
  }

  [Fact]
  public async Task LossBeforeSendLeavesTheRequestSafeForHttps() {
    using var run = new ResponsesSocketRun();
    var socket = new ScriptedWebSocket();
    using var turn = await run.OpenTurnAsync(CreateState(), Guid.NewGuid(), (_, _, _) => Task.FromResult<WebSocket>(socket), default);
    socket.Close();
    using var content = new StringContent(Request);
    var error = await Assert.ThrowsAsync<HttpRequestException>(() => turn!.PostAsync("http://local/", content));
    Assert.True(ProviderOperationException.FromProviderError(error, socketTransport: true).IsSocketConnectionLost);
    Assert.False(run.SendStarted);
    Assert.Empty(socket.Frames);
    Assert.True(socket.Disposed.Task.IsCompleted);
  }

  [Theory]
  [InlineData("send")]
  [InlineData("receive")]
  [InlineData("interrupted")]
  public async Task UncertainTurnFailsWithoutHttpRetryAndResets(string failure) {
    using var run = new ResponsesSocketRun();
    var first = new ScriptedWebSocket { RejectSend = failure == "send", FailReceive = failure == "receive" };
    var second = new ScriptedWebSocket();
    int attempts = 0;
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken cancellationToken) => Task.FromResult<WebSocket>(++attempts == 1 ? first : second);
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    using HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!;
    if (failure == "send") {
      await Assert.ThrowsAsync<HttpRequestException>(() => turn.PostAsync("http://local/", new StringContent(Request)));
    } else {
      using var request = new HttpRequestMessage(HttpMethod.Post, "http://local/") { Content = new StringContent(Request) };
      using var response = await turn.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
      if (failure == "receive") {
        using Stream stream = await response.Content.ReadAsStreamAsync();
        await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[128]));
      }
    }
    run.EndTurn(false);
    Assert.True(first.Disposed.Task.IsCompleted);
    await Assert.ThrowsAsync<HttpRequestException>(() => turn.PostAsync("http://local/", new StringContent(Request)));
    using HttpClient? next = await run.OpenTurnAsync(state, session, Connect, default);
    Assert.NotNull(next);
    Assert.Equal(2, attempts);
    run.EndTurn(false);
  }

  [Theory]
  [InlineData("completion")]
  [InlineData("created")]
  [InlineData("completion-after-created")]
  public async Task ReusedSocketRejectsDelayedCompletionOrRepeatedCreated(string late) {
    using var run = new ResponsesSocketRun();
    string oldCompletion = "{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"output\":[{\"type\":\"function_call\",\"name\":\"stale\",\"call_id\":\"call_old\",\"arguments\":\"{}\"}]}}";
    string lateMessage = late == "created" ? Created : oldCompletion;
    string[] messages = late == "completion-after-created" ?
        [Created, Completion, "{\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\"}}", oldCompletion] :
        [Created, Completion, lateMessage];
    var socket = new ScriptedWebSocket(messages);
    ProviderState state = CreateState();
    Guid session = Guid.NewGuid();
    Task<WebSocket> Connect(string token, Guid? id, CancellationToken ct) => Task.FromResult<WebSocket>(socket);
    using (HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!) {
      using var response = await turn.PostAsync("http://local/", new StringContent(Request));
      await response.Content.ReadAsStringAsync();
    }
    run.EndTurn(true);
    using (HttpClient turn = (await run.OpenTurnAsync(state, session, Connect, default))!) {
      using var request = new HttpRequestMessage(HttpMethod.Post, "http://local/") { Content = new StringContent(Request) };
      using var response = await turn.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
      using var frame = JsonDocument.Parse(socket.Frames[1]);
      Assert.False(frame.RootElement.TryGetProperty("previous_response_id", out _));
      using Stream stream = await response.Content.ReadAsStreamAsync();
      await Assert.ThrowsAnyAsync<IOException>(() => stream.CopyToAsync(Stream.Null));
    }
    run.EndTurn(false);
    Assert.True(socket.Disposed.Task.IsCompleted);
  }

  private static ProviderState CreateState() => new(
      new(Guid.NewGuid(), "ChatGPT", ProviderRoute.ChatGpt, LlmApi.OpenAIResponses,
          new Uri("https://api.openai.com/v1/"), AuthenticationMethod.OAuth),
      1, 1, null, new(null, "token", null, null, null, []), false, null);

}
