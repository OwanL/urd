using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Xunit;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Providers;

public sealed class ResponsesTerminalDiagnosticsTests {
  private const string Created = "{\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"sentinel-id\",\"object\":\"response\",\"created_at\":1700000000,\"model\":\"fixture-model\",\"status\":\"in_progress\",\"output\":[]}}";
  private const string Failed = "{\"type\":\"response.failed\",\"sequence_number\":1,\"response\":{\"id\":\"sentinel-id\",\"object\":\"response\",\"created_at\":1700000000,\"model\":\"fixture-model\",\"status\":\"failed\",\"output\":[]}}";
  private const string Error = "{\"type\":\"error\",\"sequence_number\":1}";

  [Theory]
  [InlineData(Failed, ProviderStreamTerminalKind.ResponseFailed)]
  [InlineData(Error, ProviderStreamTerminalKind.StandaloneError)]
  public async Task WireFailureWithoutDetailsIsNotPeerDisconnect(string terminal, ProviderStreamTerminalKind kind) {
    var (error, diagnostic, socket) = await SocketFailure(Created, terminal);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal("ProviderUnavailable", error.Message);
    Assert.False(error.IsSocketConnectionLost);
    Assert.NotNull(diagnostic.WireTerminal);
    Assert.Equal(kind, diagnostic.WireTerminal.Kind);
    Assert.Equal(kind, diagnostic.SdkTerminal);
    Assert.Equal(ProviderStreamTerminalErrorShape.Missing, diagnostic.WireTerminal.ErrorShape);
    Assert.Equal(ProviderStreamTerminalErrorCode.Missing, diagnostic.WireTerminal.ErrorCode);
    Assert.False(diagnostic.WireTerminal.MessagePresent);
    Assert.Equal("websocket", diagnostic.Transport);
    Assert.Equal("stream", diagnostic.Stage);
    Assert.Null(diagnostic.HttpStatus);
    Assert.Null(diagnostic.ExceptionType);
    Assert.Null(diagnostic.WebSocketReceiveFailure);
    Assert.Equal(2, socket.Receives);
    Assert.DoesNotContain("sentinel-id", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task NestedStreamErrorRetainsRedactedProviderDetails(bool socket) {
    const string terminal = """{"type":"error","sequence_number":1,"status":429,"error":{"type":"rate_limit_error","code":"rate_limit_exceeded","message":"fixture-rate-limit fixture-token","param":"model"}}""";
    var (error, diagnostic) = socket ? await ReadSocketError() : await HttpFailure(terminal);

    Assert.Equal("RateLimited: fixture-rate-limit [redacted]; code=rate_limit_exceeded; param=model", error.Message);
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    Assert.False(error.IsRetryableRateLimit);
    Assert.Null(error.RetryAfter);
    Assert.Equal(ProviderStreamTerminalKind.StandaloneError, diagnostic.SdkTerminal);
    Assert.Equal(ProviderFailure.RateLimited, diagnostic.Failure);
    Assert.Null(diagnostic.HttpStatus); // A stream error's status is not an HTTP response.
    Assert.DoesNotContain("fixture-rate-limit", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    Assert.DoesNotContain("fixture-token", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    if (socket) {
      Assert.Equal(ProviderStreamTerminalErrorShape.ErrorObject, diagnostic.WireTerminal?.ErrorShape);
      Assert.Equal(ProviderStreamTerminalErrorCode.RateLimitExceeded, diagnostic.WireTerminal?.ErrorCode);
      Assert.Equal(429, diagnostic.WireTerminal?.EventStatusCode);
      Assert.True(diagnostic.WireTerminal?.MessagePresent);
    }

    async Task<(ProviderOperationException, ProviderDiagnostic)> ReadSocketError() {
      var (failure, report, _) = await SocketFailure(Created, terminal);
      return (failure, report);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PeerCloseHasNoTerminalAndRetainsReceiveFailure(bool responseStarted) {
    var (error, diagnostic, socket) = await SocketFailure(responseStarted ? [Created] : []);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal("ProviderUnavailable: ChatGPT closed the WebSocket (code 1001). The request may have been processed.", error.Message);
    Assert.Null(diagnostic.WireTerminal);
    Assert.Null(diagnostic.SdkTerminal);
    Assert.Equal("PeerClosed", diagnostic.WebSocketReceiveFailure);
    Assert.True(error.IsSocketConnectionLost);
    Assert.Equal((int)WebSocketCloseStatus.EndpointUnavailable, diagnostic.WebSocketCloseStatus);
    Assert.False(diagnostic.WebSocketReused);
    Assert.DoesNotContain("fixture close reason", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    Assert.DoesNotContain("fixture close reason", error.Message, StringComparison.Ordinal);
    if (!responseStarted)
      Assert.Equal("first-stream-event", diagnostic.Stage);
    Assert.Equal(responseStarted ? 2 : 1, socket.Receives);
  }

  [Fact]
  public async Task CloseOnNextTurnIdentifiesReusedConnection() {
    const string completed = """{"type":"response.completed","sequence_number":1,"response":{"id":"sentinel-id","object":"response","created_at":1700000000,"model":"fixture-model","status":"completed","output":[]}}""";
    var socket = new ScriptedSocket([Created, completed]);
    using var run = new ChatGptSocketRun();
    using var handler = new ScriptedOpenAIHandler("unexpected");
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    int connections = 0;
    var inference = new OpenAIInferenceClient(http,
        connectSocket: (_, _, _) => { connections++; return Task.FromResult<WebSocket>(socket); }, diagnose: diagnostics.Add);
    var options = Options();
    options.AdditionalProperties = new() {
      [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid(),
      [ChatGptSocketRun.PropertyName] = run
    };
    ProviderState state = CreateState(ProviderRoute.ChatGpt);

    await Drain();
    await Assert.ThrowsAsync<ProviderOperationException>(Drain);

    Assert.Equal(1, connections);
    Assert.Equal(2, socket.Sends.Count);
    Assert.Empty(handler.Requests);
    var diagnostic = Assert.Single(diagnostics);
    Assert.True(diagnostic.WebSocketReused);
    Assert.Equal((int)WebSocketCloseStatus.EndpointUnavailable, diagnostic.WebSocketCloseStatus);

    async Task Drain() {
      await foreach (var _ in inference.GetStreamingResponseAsync(state, History(), options, default)) { /* Drain the turn. */ }
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task FailedSendReportsUncertainOutcomeWithoutReplay(bool ioFailure) {
    var socket = new ScriptedSocket([]) { SendFailure = ioFailure ? new IOException() : new SocketException((int)SocketError.ConnectionAborted) };
    using var run = new ChatGptSocketRun();
    using var handler = new ScriptedOpenAIHandler("unexpected");
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, connectSocket: (_, _, _) => Task.FromResult<WebSocket>(socket), diagnose: diagnostics.Add);
    var options = Options();
    options.AdditionalProperties = new() {
      [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid(),
      [ChatGptSocketRun.PropertyName] = run
    };

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(CreateState(ProviderRoute.ChatGpt), History(), options, default)) { /* Drain to the failure. */ }
    });

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Contains("The request may have been processed", error.Message, StringComparison.Ordinal);
    Assert.True(error.IsSocketConnectionLost);
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    Assert.Null(error.InnerException);
    var diagnostic = Assert.Single(diagnostics);
    Assert.Null(diagnostic.Recovery);
    if (ioFailure) Assert.Equal("ConnectionError", diagnostic.HttpRequestError);
    else Assert.Equal("ConnectionAborted", diagnostic.SocketError);
    Assert.Single(socket.Sends);
    Assert.Empty(handler.Requests);
  }

  [Fact]
  public async Task MismatchedTerminalIsRecordedButNotPassedToSdk() {
    string wrong = Failed.Replace("sentinel-id", "other-id", StringComparison.Ordinal);
    var (error, diagnostic, _) = await SocketFailure(Created, wrong);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal(ProviderStreamTerminalKind.ResponseFailed, diagnostic.WireTerminal?.Kind);
    Assert.Equal(ProviderStreamTerminalCorrelation.Mismatch, diagnostic.WireTerminal?.Correlation);
    Assert.Null(diagnostic.SdkTerminal);
    Assert.Equal("InvalidEvent", diagnostic.WebSocketReceiveFailure);
    Assert.DoesNotContain("other-id", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  [Fact]
  public async Task DiagnosticDoesNotPersistTerminalDetails() {
    string terminal = Failed.Replace("\"status\":\"failed\"", "\"status\":\"failed\",\"error\":{\"code\":\"sentinel-code\",\"message\":\"sentinel-message\"}", StringComparison.Ordinal);
    var (_, diagnostic, _) = await SocketFailure(Created, terminal);

    Assert.Equal(ProviderStreamTerminalKind.ResponseFailed, diagnostic.WireTerminal?.Kind);
    string persisted = JsonSerializer.Serialize(diagnostic);
    Assert.DoesNotContain("sentinel-code", persisted, StringComparison.Ordinal);
    Assert.DoesNotContain("sentinel-message", persisted, StringComparison.Ordinal);
    Assert.DoesNotContain("sentinel-id", persisted, StringComparison.Ordinal);
  }

  [Fact]
  public async Task ChatGptSocketSendsBrowserWithOptionalArguments() {
    var socket = new ScriptedSocket([Created, Failed]);
    using var run = new ChatGptSocketRun();
    using var handler = new ScriptedOpenAIHandler("unexpected");
    using var http = new HttpClient(handler);
    var inference = new OpenAIInferenceClient(http, connectSocket: (_, _, _) => Task.FromResult<WebSocket>(socket));
    var options = Options();
    options.Tools = [AgentToolDeclaration.Create(new BrowserTool(null!))];
    options.AdditionalProperties = new() {
      [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid(),
      [ChatGptSocketRun.PropertyName] = run
    };

    await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(CreateState(ProviderRoute.ChatGpt), History(), options, default)) { /* Drain to the terminal. */ }
    });

    Assert.Empty(handler.Requests);
    using var request = JsonDocument.Parse(Assert.Single(socket.Sends));
    JsonElement namespaceTool = Assert.Single(request.RootElement.GetProperty("tools").EnumerateArray());
    Assert.Equal("namespace", namespaceTool.GetProperty("type").GetString());
    JsonElement function = Assert.Single(namespaceTool.GetProperty("tools").EnumerateArray());
    Assert.Equal("browser", function.GetProperty("name").GetString());
    Assert.True(function.TryGetProperty("strict", out JsonElement strict));
    Assert.False(strict.GetBoolean());
    OpenAIInferenceClientTests.AssertBrowserSchema(function.GetProperty("parameters"));
  }

  [Fact]
  public async Task ChatGptSocketSendsAskUserWithItsEffectiveSchema() {
    var socket = new ScriptedSocket([Created, Failed]);
    using var run = new ChatGptSocketRun();
    using var handler = new ScriptedOpenAIHandler("unexpected");
    using var http = new HttpClient(handler);
    var inference = new OpenAIInferenceClient(http, connectSocket: (_, _, _) => Task.FromResult<WebSocket>(socket));
    var options = Options();
    options.Tools = [AgentToolDeclaration.Create(new AskUserTool(null!))];
    options.AdditionalProperties = new() {
      [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid(),
      [ChatGptSocketRun.PropertyName] = run
    };

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(CreateState(ProviderRoute.ChatGpt), History(), options, default)) { /* Drain to the terminal. */ }
    });

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Empty(handler.Requests);
    using var request = JsonDocument.Parse(Assert.Single(socket.Sends));
    JsonElement namespaceTool = Assert.Single(request.RootElement.GetProperty("tools").EnumerateArray());
    Assert.Equal("namespace", namespaceTool.GetProperty("type").GetString());
    Assert.Equal("urd", namespaceTool.GetProperty("name").GetString());
    JsonElement function = Assert.Single(namespaceTool.GetProperty("tools").EnumerateArray());
    Assert.Equal("ask_user", function.GetProperty("name").GetString());
    Assert.False(function.GetProperty("strict").GetBoolean());
    JsonElement schema = function.GetProperty("parameters");
    JsonElement properties = schema.GetProperty("properties");
    Assert.Equal(new[] { "background", "choices", "context", "question" },
        properties.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    Assert.Equal("string", properties.GetProperty("question").GetProperty("type").GetString());
    Assert.Equal("string", properties.GetProperty("context").GetProperty("type").GetString());
    Assert.Equal("array", properties.GetProperty("choices").GetProperty("type").GetString());
    Assert.Equal("string", properties.GetProperty("choices").GetProperty("items").GetProperty("type").GetString());
    Assert.Equal("boolean", properties.GetProperty("background").GetProperty("type").GetString());
    Assert.Equal(new[] { "choices", "question" },
        schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).Order(StringComparer.Ordinal));
    string serializedSchema = schema.GetRawText();
    Assert.DoesNotContain("\"uniqueItems\"", serializedSchema, StringComparison.Ordinal);
    Assert.DoesNotContain("\"minLength\"", serializedSchema, StringComparison.Ordinal);
    Assert.DoesNotContain("\"maxLength\"", serializedSchema, StringComparison.Ordinal);
  }

  [Fact]
  public async Task HttpFailureHasNativeTerminalButNoWireObservation() {
    var (error, diagnostic) = await HttpFailure(Failed);

    Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
    Assert.Equal("ProviderUnavailable", error.Message);
    Assert.Null(diagnostic.WireTerminal);
    Assert.Equal(ProviderStreamTerminalKind.ResponseFailed, diagnostic.SdkTerminal);
  }

  private static async Task<(ProviderOperationException, ProviderDiagnostic)> HttpFailure(string terminal) {
    using var created = JsonDocument.Parse(Created);
    using var failed = JsonDocument.Parse(terminal);
    string wire = OpenAIStreams.Event("response.created", created.RootElement) +
        OpenAIStreams.Event(failed.RootElement.GetProperty("type").GetString()!, failed.RootElement);
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, diagnose: diagnostics.Add);

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(CreateState(ProviderRoute.Custom), History(), Options(), default)) { /* Drain to the terminal. */ }
    });

    Assert.Single(handler.Requests);
    return (error, Assert.Single(diagnostics));
  }

  private static async Task<(ProviderOperationException, ProviderDiagnostic, ScriptedSocket)> SocketFailure(params string[] messages) {
    var socket = new ScriptedSocket(messages);
    using var run = new ChatGptSocketRun();
    using var handler = new ScriptedOpenAIHandler("unexpected");
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, connectSocket: (_, _, _) => Task.FromResult<WebSocket>(socket), diagnose: diagnostics.Add);
    var options = Options();
    options.AdditionalProperties = new() {
      [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid(),
      [ChatGptSocketRun.PropertyName] = run
    };
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(CreateState(ProviderRoute.ChatGpt), History(), options, default)) { /* Drain to the terminal. */ }
    });
    Assert.Empty(handler.Requests);
    return (error, Assert.Single(diagnostics), socket);
  }

  private static ProviderState CreateState(ProviderRoute route) => new(
      new(Guid.NewGuid(), "Fixture", route, LlmApi.OpenAIResponses,
          new Uri(route == ProviderRoute.ChatGpt ? "https://api.openai.com/v1/" : "https://fixture.invalid/v1"),
          route == ProviderRoute.ChatGpt ? AuthenticationMethod.OAuth : AuthenticationMethod.None),
      1, 1, null, new(null, "fixture-token", null, null, null, []), false, null);

  private static ChatMessage[] History() => [new(ChatRole.User, "hello")];
  private static ChatOptions Options() => new() { ModelId = "fixture-model" };

  private sealed class ScriptedSocket(string[] messages) : WebSocket {
    private int index;
    public int Receives { get; private set; }
    public Exception? SendFailure { get; init; }
    public List<string> Sends { get; } = [];
    public override WebSocketCloseStatus? CloseStatus => Receives > messages.Length ? WebSocketCloseStatus.EndpointUnavailable : null;
    public override string? CloseStatusDescription => CloseStatus is null ? null : "fixture close reason";
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override void Dispose() { }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) {
      Sends.Add(Encoding.UTF8.GetString(buffer.AsSpan()));
      return SendFailure is null ? Task.CompletedTask : Task.FromException(SendFailure);
    }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      Receives++;
      if (index == messages.Length)
        return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, CloseStatus, CloseStatusDescription));
      byte[] bytes = Encoding.UTF8.GetBytes(messages[index++]);
      bytes.CopyTo(buffer.AsSpan());
      return Task.FromResult(new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true));
    }
  }
}

#pragma warning restore MEAI001
