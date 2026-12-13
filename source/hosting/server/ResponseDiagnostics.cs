using System.Threading.Channels;
using Urd.Core.Providers;

namespace Urd.Server;

internal sealed class ResponseDiagnostics {
  private readonly Action<string, ProviderDiagnostic, DateTimeOffset> write;
  private readonly Channel<(DateTimeOffset Timestamp, ProviderDiagnostic Failure)> sizes =
      Channel.CreateBounded<(DateTimeOffset, ProviderDiagnostic)>(new BoundedChannelOptions(16) {
        SingleReader = true, AllowSynchronousContinuations = false
      });
  private readonly Task reader;

  internal ResponseDiagnostics(Action<string, ProviderDiagnostic, DateTimeOffset> write) {
    this.write = write;
    using (ExecutionContext.SuppressFlow())
      reader = WriteSizesAsync();
  }

  internal void Report(ProviderDiagnostic diagnostic) {
    if (diagnostic.CompletedOutputLimit is null) {
      write(diagnostic.Recovery is ProviderRecovery.HttpsRetrySucceeded
          or ProviderRecovery.HttpsRetryFailed or ProviderRecovery.HttpsRetryCancelled
            ? "provider-recovery" : "provider-failure", diagnostic, DateTimeOffset.UtcNow);
      return;
    }

    // Never wait for disk or queue space during output recovery. Full or closed means lost evidence.
    try {
      sizes.Writer.TryWrite((DateTimeOffset.UtcNow, diagnostic));
    } catch (Exception) {
      // Preserve the provider failure.
    }
  }

  internal Task DrainAsync() {
    sizes.Writer.TryComplete();
    return reader;
  }

  private async Task WriteSizesAsync() {
    await foreach (var (timestamp, failure) in sizes.Reader.ReadAllAsync().ConfigureAwait(false)) {
      try {
        write("provider-failure", failure, timestamp);
      } catch (Exception) {
        // A failed record must not stop delivery of later records.
      }
    }
  }
}
