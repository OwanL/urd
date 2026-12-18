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

  // The output limit is already terminal. Try just the next chunk, without waiting for DONE.
  internal static async ValueTask<UsageDetails?> ReadChatUsageAsync<T>(IAsyncEnumerator<T> stream, Func<T, object?> nativeUpdate,
      ProviderCancellation stop, CancellationToken caller, TimeSpan? readTimeout = null) {
    try {
      if (!await MoveNextAsync(stream, stop, readTimeout, caller).ConfigureAwait(false)) return null;
      object? native = nativeUpdate(stream.Current);
      return IsUsageOnly(native) ? ProviderTokenUsage.Read(native) : null;
    } catch (Exception error) when (error is ClientResultException or HttpRequestException or IOException or
        OperationCanceledException or JsonException or FormatException or InvalidOperationException or
        KeyNotFoundException or ArgumentException or NotSupportedException) {
      caller.ThrowIfCancellationRequested();
      return null;
    }
  }

  internal static bool IsUsageOnly(object? update) {
    if (update is not StreamingChatCompletionUpdate chat ||
        !chat.Patch.TryGetJson("$.choices"u8, out ReadOnlyMemory<byte> choices))
      return false;

    var reader = new Utf8JsonReader(choices.Span);
    return reader.Read() && reader.TokenType == JsonTokenType.StartArray &&
        reader.Read() && reader.TokenType == JsonTokenType.EndArray;
  }
}

#pragma warning restore MEAI001, SCME0001
