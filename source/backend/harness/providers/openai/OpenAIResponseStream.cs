namespace Urd.Core.Providers;

// The SDK can dispose the body inside MoveNext at EOF. Distinguish a failed cleanup
// (never retry) from an interrupted read after a provider rejection.
internal sealed class OpenAIResponseStream(Stream source, InferenceStreamProgress progress) : Stream {
  public override bool CanRead => source.CanRead;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
  public override void Flush() => throw new NotSupportedException();
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
      ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
      progress.ObserveBodyReads ? ReadChatGptAsync(buffer, cancellationToken) : source.ReadAsync(buffer, cancellationToken);

  // SSE comments prove transport liveness without renewing the model's deadline.
  private async ValueTask<int> ReadChatGptAsync(Memory<byte> buffer, CancellationToken cancellationToken) {
    progress.BeginBodyRead();
    int count;
    try {
      count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    } finally {
      progress.EndBodyRead();
    }
    progress.Activity?.RecordBytes(buffer.Span[..count]);
    return count;
  }

  protected override void Dispose(bool disposing) {
    try {
      if (disposing) source.Dispose();
    } catch (Exception) {
      progress.BodyCleanupFailed = true;
      throw;
    } finally {
      base.Dispose(disposing);
    }
  }
}
