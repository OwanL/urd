using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Urd.Core.Providers;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ResponsesSocketStreamTests {
  [Fact]
  public async Task FragmentsBecomeCompactEventsWithoutReadingAhead() {
    byte[] first = Encoding.UTF8.GetBytes("{\n\"type\":\"response.delta\",\"text\":\"é\\nnext\"}");
    int split = Array.IndexOf(first, (byte)0xc3) + 1;
    var socket = new ScriptedSocket(
        Frame.Text("{\"type\":\"codex.response.metadata\"}"),
        Frame.Text("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}"),
        new(first[..split], false), new(first[split..], true),
        Frame.Text("{\"type\":\"response.completed\",\"response\":{\"id\":\"ok\"}}"),
        Frame.Text("{\"type\":\"next.turn\"}"));
    string? responseId = null;
    using var stream = new ResponsesSocketStream(socket, value => responseId = value.GetProperty("id").GetString());
    byte[] buffer = new byte[3];
    using var output = new MemoryStream();
    int count = await stream.ReadAsync(buffer);
    Assert.Equal(2, socket.Receives);
    do {
      await output.WriteAsync(buffer.AsMemory(0, count));
      count = await stream.ReadAsync(buffer);
    } while (count != 0);
    Assert.Equal(5, socket.Receives);
    Assert.Equal("ok", responseId);
    string text = Encoding.UTF8.GetString(output.ToArray());
    string[] events = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
    Assert.Equal(3, events.Length);
    Assert.StartsWith("event: response.created\ndata: ", events[0]);
    Assert.StartsWith("event: response.delta\ndata: ", events[1]);
    using var json = JsonDocument.Parse(events[1].Split("data: ")[1]);
    Assert.Equal("é\nnext", json.RootElement.GetProperty("text").GetString());
    Assert.StartsWith("event: response.completed\ndata: ", events[2]);
    Assert.Equal(WebSocketState.Open, socket.State);
  }

  [Theory]
  [InlineData("response.incomplete")]
  [InlineData("response.failed")]
  [InlineData("error")]
  public async Task OtherTerminalsEndWithoutCallback(string type) {
    Frame terminal = Frame.Text(type == "error" ? "{\"type\":\"error\"}" : $"{{\"type\":\"{type}\",\"response\":{{\"id\":\"ok\"}}}}");
    var socket = type == "error" ? new ScriptedSocket(terminal, Frame.Text("{}")) :
        new ScriptedSocket(Frame.Text("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}"), terminal, Frame.Text("{}"));
    bool called = false;
    using var stream = new ResponsesSocketStream(socket, _ => called = true);
    using var output = new MemoryStream();
    await stream.CopyToAsync(output);
    Assert.Equal(type == "error" ? 1 : 2, socket.Receives);
    Assert.False(called);
    Assert.Contains($"event: {type}\n", Encoding.UTF8.GetString(output.ToArray()));
  }

  [Theory]
  [InlineData("not json secret")]
  [InlineData("{}")]
  [InlineData("{\"type\":\"bad\\nsecret\"}")]
  [InlineData("{\"type\":\"response.completed\"}")]
  [InlineData("{\"type\":\"response.completed\",\"response\":null}")]
  [InlineData("{\"type\":42}")]
  [InlineData("{\"type\":\"response.created\",\"response\":{\"id\":42}}")]
  [InlineData("{\"type\":\"response.delta\",\"response_id\":42}")]
  [InlineData("{\"type\":\"response.created\",\"response\":[]}")]
  [InlineData("{\"type\":\"response.delta\",\"type\":\"response.delta\"}")]
  [InlineData("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\",\"id\":\"ok\"}}")]
  [InlineData("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\",\"extra\":{\"key\":1,\"key\":2}}}")]
  public async Task InvalidMessagesAreSanitized(string message) {
    using var stream = new ResponsesSocketStream(new ScriptedSocket(Frame.Text(message)), _ => { });
    IOException error = await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[10]));
    Assert.DoesNotContain("secret", error.ToString());
    Assert.Null(error.InnerException);
  }

  [Theory]
  [InlineData(true, "{\"type\":\"response.completed\",\"response\":{\"id\":\"old\"}}")]
  [InlineData(false, "{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}")]
  [InlineData(false, "{\"type\":\"response.completed\",\"response\":{\"id\":\"old\"}}")]
  [InlineData(false, "{\"type\":\"response.completed\",\"stream_id\":\"other\",\"response\":{\"id\":\"ok\"}}")]
  [InlineData(false, "{\"type\":\"response.output_text.delta\",\"response_id\":\"old\"}")]
  public async Task RejectsUnexpectedOrConflictingEvents(bool first, string message) {
    var socket = first ? new ScriptedSocket(Frame.Text(message)) :
        new ScriptedSocket(Frame.Text("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}"), Frame.Text(message));
    bool completed = false;
    using var stream = new ResponsesSocketStream(socket, _ => completed = true);
    await Assert.ThrowsAnyAsync<IOException>(() => stream.CopyToAsync(Stream.Null));
    Assert.False(completed);
  }

  [Theory]
  [InlineData("close", "Responses WebSocket peer closed the connection.")]
  [InlineData("transport", "Responses WebSocket transport read failed.")]
  [InlineData("invalid", "Invalid or unexpected Responses WebSocket stream event.")]
  public async Task ReceiveFailuresExposeOnlySafeDiagnostic(string scenario, string diagnostic) {
    var socket = scenario switch {
      "close" => new ScriptedSocket(new Frame([], true, WebSocketMessageType.Close)),
      "transport" => new ScriptedSocket { ReceiveError = new WebSocketException("transport secret") },
      _ => new ScriptedSocket(Frame.Text("invalid payload secret"))
    };
    using var stream = new ResponsesSocketStream(socket, _ => { });
    IOException error = await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[10]));
    Assert.Equal(diagnostic, error.Message);
    Assert.Null(error.InnerException);
    ProviderOperationException providerError = ProviderOperationException.FromProviderError(error);
    Assert.Equal(ProviderFailure.ProviderUnavailable, providerError.Failure);
    Assert.Contains(diagnostic, providerError.Message);
    Assert.DoesNotContain("secret", providerError.ToString());
    Assert.Null(providerError.InnerException);
    int receives = socket.Receives;
    IOException repeated = await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[10]));
    Assert.Equal(diagnostic, repeated.Message);
    Assert.Equal(receives, socket.Receives);
  }

  [Fact]
  public async Task CloseInFragmentIsFailure() {
    var socket = new ScriptedSocket(new(Encoding.UTF8.GetBytes("{\"type\":"), false),
        new([], true, WebSocketMessageType.Close));
    using var stream = new ResponsesSocketStream(socket, _ => { });
    await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[10]));
  }

  [Fact]
  public async Task CompactJsonIsForwardedVerbatimAndPrettyJsonStaysOnOneDataLine() {
    const string compact = "{\"type\":\"response.created\",\"response\":{\"id\":\"ok\",\"raw\":\"\\/\"}}";
    const string pretty = "{\n  \"type\": \"response.delta\",\n  \"text\": \"é\"\n}";
    var socket = new ScriptedSocket(Frame.Text(compact), Frame.Text(pretty), Frame.Text("{\"type\":\"error\"}"));
    using var stream = new ResponsesSocketStream(socket, _ => { });
    using var output = new MemoryStream();
    await stream.CopyToAsync(output);
    string[] events = Encoding.UTF8.GetString(output.ToArray()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
    Assert.Equal(3, events.Length);
    Assert.Equal($"event: response.created\ndata: {compact}", events[0]);
    Assert.Equal($"event: response.delta\ndata: {pretty.Replace('\n', ' ')}", events[1]);
  }

  [Fact]
  public async Task ActivityCountsEachNonEmptyReceiveAndOnlyValidEvents() {
    Frame created = Frame.Text("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}");
    Frame duplicate = Frame.Text("{\"type\":\"response.delta\",\"data\":1,\"data\":2}");
    var socket = new ScriptedSocket(created, duplicate);
    var activity = new ResponsesStreamActivity(TimeProvider.System, null, null, null);
    using var stream = new ResponsesSocketStream(socket, _ => { }, activity: activity);
    await Assert.ThrowsAnyAsync<IOException>(() => stream.CopyToAsync(Stream.Null));
    ProviderStreamActivity snapshot = activity.Snapshot(ProviderHealth.OutageWindow);
    Assert.Equal(2, snapshot.BodyReads);
    Assert.Equal(created.Bytes.Length + duplicate.Bytes.Length, snapshot.BodyBytes);
    Assert.Equal(1, snapshot.StatusEvents);
    Assert.Equal(0, snapshot.OutputEvents);
    Assert.Equal(0, snapshot.TerminalEvents);
  }

  [Theory]
  [InlineData(8192 - 256 - 1)]
  [InlineData(8192 - 256)]
  [InlineData(ResponsesSocketStream.MaximumMessageBytes)]
  public async Task ExactFragmentBoundariesLeaveRoomForTheDelimiter(int size) {
    var payload = new byte[size];
    Array.Fill(payload, (byte)' ');
    "{\"type\":\"error\"}"u8.CopyTo(payload);
    var socket = new ScriptedSocket(new(payload, false), new([], true));
    using var stream = new ResponsesSocketStream(socket, _ => { });
    await stream.CopyToAsync(Stream.Null);
    Assert.True(socket.Receives >= 2);
  }

  [Fact]
  public async Task CompletedMessageAllowsMetadataBeyondSixteenMiB() {
    var item = new { type = "reasoning", encrypted_content = new string('x', 16 * 1024 * 1024 - 64) };
    var socket = new ScriptedSocket(
        Frame.Text("{\"type\":\"response.created\",\"response\":{\"id\":\"ok\"}}"),
        Frame.Text(JsonSerializer.Serialize(new {
          type = "response.completed", response = new { id = "ok", status = "completed", output = new[] { item } }
        })));
    bool completed = false;
    using var stream = new ResponsesSocketStream(socket, _ => completed = true);
    await stream.CopyToAsync(Stream.Null);
    Assert.True(completed);
  }

  [Fact]
  public async Task OversizedMessageIsRejected() {
    var payload = new byte[ResponsesSocketStream.MaximumMessageBytes + 1];
    Array.Fill(payload, (byte)' ');
    "{\"type\":\"error\"}"u8.CopyTo(payload);
    var socket = new ScriptedSocket(new Frame(payload, true));
    using var stream = new ResponsesSocketStream(socket, _ => { });
    await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadExactlyAsync(new byte[10]));
  }

  [Fact]
  public async Task CancellationReachesReceive() {
    var socket = new ScriptedSocket(Frame.Text("{}"));
    using var stream = new ResponsesSocketStream(socket, _ => { });
    using var cancellation = new CancellationTokenSource();
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.ReadExactlyAsync(new byte[10], cancellation.Token));
  }

  private sealed record Frame(byte[] Bytes, bool End, WebSocketMessageType Type = WebSocketMessageType.Text) {
    public static Frame Text(string text) => new(Encoding.UTF8.GetBytes(text), true);
  }

  private sealed class ScriptedSocket(params Frame[] frames) : WebSocket {
    private int index;
    private int offset;
    public int Receives { get; private set; }
    public Exception? ReceiveError { get; init; }
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => "close secret";
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override void Dispose() { }
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      Receives++;
      if (ReceiveError is not null)
        throw ReceiveError;
      Frame frame = frames[index];
      int count = Math.Min(buffer.Count, frame.Bytes.Length - offset);
      frame.Bytes.AsSpan(offset, count).CopyTo(buffer.AsSpan());
      offset += count;
      bool consumed = offset == frame.Bytes.Length;
      if (consumed) { index++; offset = 0; }
      return Task.FromResult(new WebSocketReceiveResult(count, frame.Type, consumed && frame.End));
    }
  }
}
