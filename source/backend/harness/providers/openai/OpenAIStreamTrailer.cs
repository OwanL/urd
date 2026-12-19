using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

#pragma warning disable MEAI001, SCME0001 // Inspect native trailers without adapting them to output.

namespace Urd.Core.Providers;

internal static class OpenAIStreamTrailer {
  private static readonly TimeSpan readLimit = TimeSpan.FromSeconds(1);

  // Only a rejected stream may use this short deadline. Never time out a successful response here.
  internal static async ValueTask<bool> MoveNextAsync<T>(IAsyncEnumerator<T> stream, ProviderCancellation stop,
      TimeSpan? readTimeout, CancellationToken caller) {
    caller.ThrowIfCancellationRequested();
    stop.SetDeadline(readTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan && timeout < readLimit
        ? timeout : readLimit);
    try {
      bool read = await stream.MoveNextAsync().ConfigureAwait(false);
      caller.ThrowIfCancellationRequested();
      return read && !stop.IsCancellationRequested;
    } finally {
      stop.SetDeadline(Timeout.InfiniteTimeSpan);
    }
  }

  // An embedded error may precede the finish. Read at most that finish and one accounting frame.
  internal static async ValueTask<UsageDetails?> ReadChatUsageAsync(IAsyncEnumerator<ChatResponseUpdate> stream,
      ChatStreamValidation chat, ProviderCancellation stop, TimeSpan? readTimeout, CancellationToken caller) {
    if (!chat.HasIdentity || chat.HasFinalUsage) return null;
    try {
      for (int i = 0; i < 2; i++) {
        bool finished = chat.Finished;
        if (!await MoveNextAsync(stream, stop, readTimeout, caller).ConfigureAwait(false) ||
            stream.Current.RawRepresentation is not StreamingChatCompletionUpdate chunk ||
            chat.Validate(chunk, out _) is not null) return null;
        if (chat.HasFinalUsage || !chunk.Patch.TryGetJson("$.choices[0]"u8, out _)) return ProviderTokenUsage.Read(chunk);
        if (finished || chunk.FinishReason is null) return null;
      }
      return null;
    } catch (Exception error) when (error is ClientResultException or HttpRequestException or IOException or
        ProviderOperationException or OperationCanceledException or JsonException or FormatException or InvalidOperationException or
        KeyNotFoundException or ArgumentException or NotSupportedException) {
      caller.ThrowIfCancellationRequested();
      return null;
    }
  }
}

#pragma warning restore MEAI001, SCME0001
