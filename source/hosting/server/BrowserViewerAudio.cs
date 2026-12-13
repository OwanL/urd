using Microsoft.Playwright;

namespace Urd.Server;

// One active listener and one pending change per viewer. Superseding an offer cancels
// negotiation immediately; its cleanup finishes before the next capture starts.
internal sealed class BrowserViewerAudio(IPage page,
    Func<IPage, Guid, string, CancellationToken, Task<string>> start,
    Func<IPage, Guid, Task> stop, Action<int, string?> reply) {
  private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
  private readonly Lock gate = new();
  private BrowserViewerInput? pending;
  private CancellationTokenSource? negotiating;
  private Guid? listener;
  private Task? worker;
  private bool admitted;
  private bool closed;

  internal void Enable() {
    lock (gate) {
      admitted = true;
      StartWorker();
    }
  }

  internal void Receive(BrowserViewerInput request) {
    lock (gate) {
      if (closed)
        return;
      pending = request;
      negotiating?.Cancel();
      StartWorker();
    }
  }

  internal Task CloseAsync() {
    lock (gate) {
      closed = true;
      pending = null;
      negotiating?.Cancel();
      StartWorker();
      return worker ?? Task.CompletedTask;
    }
  }

  // Caller holds the gate. A pending offer cannot start before screencast admission.
  private void StartWorker() {
    if (admitted && worker is null && (pending is not null || listener is not null))
      worker = RunAsync();
  }

  private async Task RunAsync() {
    await Task.Yield();
    while (true) {
      Guid? previous;
      lock (gate) {
        previous = listener;
        listener = null;
      }
      if (previous is { } id)
        await StopAsync(id);

      BrowserViewerInput? request;
      using var deadline = new CancellationTokenSource(OperationTimeout);
      lock (gate) {
        request = pending;
        pending = null;
        if (closed || request?.Offer is null) {
          worker = null;
          return;
        }
        negotiating = deadline;
      }
      Guid next = Guid.NewGuid();
      string? answer = await NegotiateAsync(next, request.Offer, deadline.Token);
      lock (gate) {
        negotiating = null;
        listener = next;
        if (closed || pending is not null)
          continue;
        reply(request.RequestId, answer);
        if (answer is not null) {
          worker = null;
          return;
        }
      }
      // Failure, closure or supersession: the next iteration retires this listener.
    }
  }

  private async Task<string?> NegotiateAsync(Guid id, string offer, CancellationToken cancellation) {
    try {
      string answer = await start(page, id, offer, cancellation).WaitAsync(cancellation);
      return answer.Length <= 16 * 1024 ? answer : null;
    } catch (Exception error) when (IsAudioFailure(error)) {
      return null;
    }
  }

  private async Task StopAsync(Guid id) {
    try {
      await stop(page, id).WaitAsync(OperationTimeout, CancellationToken.None);
    } catch (Exception error) when (IsAudioFailure(error)) {
      // A slow or disconnected browser must not hold up viewer shutdown.
    }
  }

  // The experimental CDP target metadata can also be absent on unsupported browsers.
  private static bool IsAudioFailure(Exception error) => error is PlaywrightException or TimeoutException
      or InvalidOperationException or OperationCanceledException or KeyNotFoundException or System.Text.Json.JsonException;
}
