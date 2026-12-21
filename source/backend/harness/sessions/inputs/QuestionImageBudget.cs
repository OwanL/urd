namespace Urd.Core.Sessions;

// Reserve before file I/O so concurrent captures count against the same source-byte limit.
internal sealed class QuestionImageBudget(int availableBytes) {
  private readonly Lock gate = new();

  internal int Reserve(int requested) {
    lock (gate) {
      int reserved = Math.Min(requested, availableBytes);
      availableBytes -= reserved;
      return reserved;
    }
  }

  internal void Release(int bytes) {
    lock (gate)
      availableBytes += bytes;
  }
}
