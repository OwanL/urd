using Microsoft.Extensions.AI;
using Urd.Core.Compaction;

namespace Urd.Core.Execution;

// A claim owns the raw history until preparation, not for the lifetime of the provider stream.
internal sealed class ClaimedLlmRequest(Guid requestId, ContextStamp stamp, Func<CancellationToken, ModelHistory> prepare) {
  internal Guid RequestId => requestId;
  private Func<CancellationToken, ModelHistory>? prepareHistory = prepare;

  internal LlmRequest Prepare(CancellationToken cancellation = default) {
    var read = Interlocked.Exchange(ref prepareHistory, null)
        ?? throw new InvalidOperationException("This request has already been prepared.");
    ModelHistory context = read(cancellation);
    IReadOnlyList<ChatMessage> messages = context.ReadMessages();
    cancellation.ThrowIfCancellationRequested();
    return new(requestId, messages, context, stamp);
  }
}
