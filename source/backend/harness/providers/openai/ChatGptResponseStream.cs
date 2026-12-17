namespace Urd.Core.Providers;

// SSE comments never reach the SDK iterator. Watch actual pending body reads separately
// so a heartbeat proves transport liveness without renewing the model's deadline.
internal sealed class ChatGptResponseStream(Stream source, InferenceStreamProgress progress) : Stream {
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

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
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
    if (disposing) source.Dispose();
    base.Dispose(disposing);
  }
}
