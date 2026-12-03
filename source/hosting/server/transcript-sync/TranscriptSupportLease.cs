using System.Buffers.Binary;
using System.Text;

namespace Urd.Server;

internal sealed class TranscriptSupportLease(TranscriptSupportVault vault, TranscriptSupportVault.Entry entry, Guid scope,
    Func<TranscriptSupportVault.Entry, TranscriptSupportFailure?> validate) : IDisposable {
  private const int WriteChunk = 32 * 1024;
  private readonly CancellationTokenSource revocation = new();
  private Task? cancellation;
  internal Guid Scope { get; } = scope;
  internal Guid Session => entry.Cursor.Session;
  internal TranscriptSupportDescriptor Descriptor => entry.Descriptor;
  internal CancellationToken Revoked => revocation.Token;

  internal TranscriptSupportFailure? IsCurrent() => validate(entry);

  internal async Task<bool> WriteAsync(Stream stream, CancellationToken cancellationToken) {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Revoked);
    CancellationToken token = linked.Token;
    byte[] header = new byte[68];
    int remaining = Descriptor.ByteLength;
    foreach (var (digest, value) in entry.Records) {
      Encoding.ASCII.GetBytes(digest.AsSpan(), header);
      BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(64), (uint)value.Length);
      if (!await WritePart(header))
        return false;
      for (int offset = 0; offset < value.Length; offset += WriteChunk)
        if (!await WritePart(value.AsMemory(offset, Math.Min(WriteChunk, value.Length - offset))))
          return false;
    }
    return !token.IsCancellationRequested;

    async ValueTask<bool> WritePart(ReadOnlyMemory<byte> part) {
      token.ThrowIfCancellationRequested();
      remaining -= part.Length;
      // Recheck before the last bytes: even a silent retraction cannot complete a response
      // if it happened while the previous writes were blocked by a slow peer.
      if (remaining == 0 && IsCurrent() is not null)
        return false;
      await stream.WriteAsync(part, token);
      return true;
    }
  }

  // Called under the vault gate; callback dispatch never runs on the publisher's gate.
  internal void Revoke() => cancellation ??= revocation.CancelAsync();

  internal void ReleaseCancellation() {
    if (cancellation is null || cancellation.IsCompletedSuccessfully)
      revocation.Dispose();
    else
      _ = cancellation.ContinueWith(task => {
        _ = task.Exception;
        revocation.Dispose();
      }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
  }

  public void Dispose() => vault.Release(this, entry);
}
