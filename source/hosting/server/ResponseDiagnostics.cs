using System.Threading.Channels;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;

namespace Urd.Server;

internal sealed class ResponseDiagnostics {
  private readonly Action<string, object, DateTimeOffset> write;
  private readonly Channel<(DateTimeOffset Timestamp, string Event, object Details)> pending =
      Channel.CreateBounded<(DateTimeOffset, string, object)>(new BoundedChannelOptions(16) {
        SingleReader = true, AllowSynchronousContinuations = false
      });
  private readonly Task reader;

  internal ResponseDiagnostics(Action<string, object, DateTimeOffset> write) {
    this.write = write;
    using (ExecutionContext.SuppressFlow())
      reader = WritePendingAsync();
  }

  internal void Report(ProviderDiagnostic diagnostic) {
    if (diagnostic.Stage is "stream-slow" or "stream-progress-resumed") {
      Enqueue(diagnostic.Stage == "stream-slow" ? "provider-warning" : "provider-recovery", diagnostic);
      return;
    }
    if (diagnostic.CompletedOutputLimit is null && diagnostic.OpaqueReasoningItems is null && diagnostic.ArgumentRejection is null) {
      write(diagnostic.Recovery is ProviderRecovery.HttpsRetrySucceeded
          or ProviderRecovery.HttpsRetryFailed or ProviderRecovery.HttpsRetryCancelled
            ? "provider-recovery" : "provider-failure", diagnostic, DateTimeOffset.UtcNow);
      return;
    }

    Enqueue("provider-failure", diagnostic);
  }

  internal void Report(BrowserSoftwareRendering fallback) => Enqueue("browser-software-rendering", fallback);

  internal void Report(OutputRecovery recovery) =>
      Enqueue(recovery.Retraction is null ? "replacement-outcome" : "output-retraction", recovery);

  internal void Report(Guid requestId, ToolArgumentRejection reason) =>
      Enqueue("tool-rejected", new { requestId, reason });

  private void Enqueue(string eventName, object details) {
    // Never wait for disk or queue space when reporting a rejection or recovery. Full or closed means lost evidence.
    try {
      pending.Writer.TryWrite((DateTimeOffset.UtcNow, eventName, details));
    } catch (Exception) {
      // Preserve the original outcome.
    }
  }

  internal Task DrainAsync() {
    pending.Writer.TryComplete();
    return reader;
  }

  private async Task WritePendingAsync() {
    await foreach (var (timestamp, eventName, details) in pending.Reader.ReadAllAsync().ConfigureAwait(false)) {
      try {
        write(eventName, details, timestamp);
      } catch (Exception) {
        // A failed record must not stop delivery of later records.
      }
    }
  }
}
