namespace Urd.Server;

// The publisher gate owns this journal. A slow page holds only a bounded subset of these shared bytes.
internal sealed class TranscriptReplayJournal(int byteLimit = 4 * 1024 * 1024, int batchLimit = 128) {
  private readonly LinkedList<Batch> batches = new();
  private int bytes;

  internal void Add(TranscriptFrameCursor cursor, TranscriptFrame[] frames) {
    int size = frames.Sum(frame => frame.Bytes);
    if (size > byteLimit) {
      Remove(cursor.Session);
      return;
    }
    while (batches.Count == batchLimit || size > byteLimit - bytes)
      Discard(batches.First!);
    batches.AddLast(new Batch(cursor, frames, size));
    bytes += size;
  }

  internal TranscriptFrame[]? Replay(TranscriptFrameCursor head, TranscriptResumeCursor resume) {
    if (resume.Epoch != head.Epoch || resume.HistoryRevision != head.HistoryRevision || resume.Sequence > head.Sequence)
      return null;
    long applied = resume.Sequence;
    var frames = new List<TranscriptFrame>();
    foreach (Batch batch in batches) {
      var cursor = batch.Cursor;
      if (cursor.Session != head.Session || cursor.Epoch != head.Epoch || cursor.Sequence <= applied)
        continue;
      if (cursor.Sequence != applied + 1)
        return null;
      frames.AddRange(batch.Frames);
      applied = cursor.Sequence;
    }
    return applied == head.Sequence ? frames.ToArray() : null;
  }

  internal void Remove(Guid session) {
    LinkedListNode<Batch>? node = batches.First;
    while (node is not null) {
      LinkedListNode<Batch>? next = node.Next;
      if (node.Value.Cursor.Session == session)
        Discard(node);
      node = next;
    }
  }

  private void Discard(LinkedListNode<Batch> node) {
    bytes -= node.Value.Bytes;
    batches.Remove(node);
  }

  private sealed record Batch(TranscriptFrameCursor Cursor, TranscriptFrame[] Frames, int Bytes);
}
