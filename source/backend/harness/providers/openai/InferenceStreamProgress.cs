using System.ClientModel.Primitives;

namespace Urd.Core.Providers;

// Scoped to one SDK stream. Transport activity and model output have separate deadlines.
internal sealed class InferenceStreamProgress(ProviderCancellation stop, TimeSpan timeout, Guid? sessionId = null,
    ProviderCancellation? transportStop = null, TimeProvider? readClock = null) : PipelinePolicy {
  private static readonly TimeSpan transportTimeout = TimeSpan.FromSeconds(45);
  private readonly TimeProvider clock = readClock ?? TimeProvider.System;
  private TimeSpan remaining = ProviderHealth.OutageWindow;
  private long readStarted;
  private int? httpStatus;
  private bool receivedUpdate;

  internal ResponsesStreamActivity? Activity { get; set; }
  internal ProviderStreamActivity? ReadActivity() => Activity?.Snapshot(remaining);
  internal int? HttpStatus => httpStatus;
  internal CancellationToken Token => stop.Token;
  internal int? PreStreamHttpStatus => !receivedUpdate && Transport is "http" or "https" ? httpStatus : null;
  internal string Transport { get; set; } = "https";
  internal ResponsesSocketRun? Socket { get; set; }
  internal bool IsHttpsFallback { get; set; }
  internal ProviderStreamTerminal? WireTerminal { get; set; }
  internal ProviderStreamTerminalKind? SdkTerminal { get; set; }
  internal ProviderStreamFailure? StreamFailure { get; set; }
  internal bool ObserveBodyReads => transportStop is not null && Transport == "https";
  internal bool BodyCleanupFailed { get; set; }
  internal string Stage => (httpStatus is not null || Socket?.SendStarted == true, receivedUpdate) switch {
    (_, true) => "stream",
    (true, false) => "first-stream-event",
    _ => "response-headers"
  };

  // ChatGPT may announce the response and then hold all output until generation finishes.
  private bool WaitingForBufferedOutput => transportStop is not null && receivedUpdate;

  internal void BeginBodyRead() {
    if (!receivedUpdate) return;
    if (!Token.IsCancellationRequested)
      Activity?.CheckWait(remaining - clock.GetElapsedTime(readStarted));
    transportStop?.SetDeadline(transportTimeout);
  }

  internal void EndBodyRead() => transportStop?.SetDeadline(Timeout.InfiniteTimeSpan);

  internal void BeginRead() {
    if (WaitingForBufferedOutput) {
      readStarted = clock.GetTimestamp();
      if (Socket is not null) Activity?.BeginSocketRead(remaining);
    }
    stop.SetDeadline(WaitingForBufferedOutput ? remaining : timeout);
  }

  internal void EndRead() {
    stop.SetDeadline(Timeout.InfiniteTimeSpan);
    if (!WaitingForBufferedOutput) return;
    if (Socket is not null) Activity?.EndSocketRead();
    // Charge only time inside the SDK read, never time spent saving the last update.
    remaining -= clock.GetElapsedTime(readStarted);
    if (remaining <= TimeSpan.Zero) {
      remaining = TimeSpan.Zero;
      _ = stop.CancelAsync();
    }
  }

  internal void RecordUpdate(bool modelProgress = true, Type? updateType = null) {
    if (updateType is not null) Activity?.RecordUpdate(updateType, modelProgress, remaining);
    receivedUpdate = true;
    if (modelProgress) remaining = ProviderHealth.OutageWindow;
  }

  internal async Task DrainAsync() {
    if (Socket is not null && Activity is not null)
      await Activity.DrainSocketAsync().ConfigureAwait(false);
    if (transportStop?.IsCancellationRequested == true)
      await transportStop.CancelAsync().ConfigureAwait(false);
    await stop.CancelAsync().ConfigureAwait(false);
  }

  internal ProviderOperationException TimeoutFailure(bool cleanupFailed = false) {
    // A lost heartbeat at the model deadline must not buy a second inference window.
    if (!cleanupFailed && remaining > TimeSpan.Zero && transportStop?.IsCancellationRequested == true)
      return ProviderOperationException.TransportStalled();
    string stage = (httpStatus is not null || Socket?.SendStarted == true, receivedUpdate) switch {
      (_, true) when WaitingForBufferedOutput => "model output",
      (_, true) => "the next provider stream event",
      (true, false) => "the first provider stream event",
      _ => "provider response headers"
    };
    string reason = $"Timed out waiting for {stage}.";
    if (cleanupFailed) reason += " Provider stream cleanup also failed.";
    return WaitingForBufferedOutput && !cleanupFailed
        ? ProviderOperationException.StreamStalled(reason)
        : ProviderOperationException.Timeout(reason, cleanupFailed);
  }

  public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) {
    AddSessionHeader(message);
    ProcessNext(message, pipeline, currentIndex);
    RecordHeaders(message.Response);
  }

  public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline,
      int currentIndex) {
    AddSessionHeader(message);
    await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
    RecordHeaders(message.Response);
  }

  private void AddSessionHeader(PipelineMessage message) {
    if (sessionId is { } id)
      message.Request.Headers.Set("session-id", id.ToString("D"));
  }

  private void RecordHeaders(PipelineResponse? response) {
    // The socket bridge's synthetic HTTP 200 is not a status returned by the provider.
    httpStatus = Socket is null ? response?.Status : null;
    Activity?.RecordHeaders();
    if (Transport is "http" or "https" && response is { Status: >= 200 and < 300, ContentStream: { } body })
      response.ContentStream = new OpenAIResponseStream(body, this);
    BeginRead();
  }
}
