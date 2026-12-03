using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// A layout page holds the same generation for all of its typed support lookups.
internal sealed record TranscriptSupportDisk(TranscriptCache Cache, TranscriptCacheToken Token) {
  internal async Task ProveAsync(TranscriptSupportClosure closure, TranscriptSupportKey key, CancellationToken cancellation) {
    try {
      Prove();
    } catch (TranscriptSupportException error) when (error.CacheBusy) {
      // Contention isn't missing data. Take one background cache turn for this key;
      // the proof commits nothing until all of the key's parts and digest pass.
      await Cache.ReadAfterTurnAsync(Prove, cancellation);
    }

    void Prove() => closure.Prove(key, Read(key, cancellation), cancellation);
  }

  internal IEnumerable<TranscriptMarkdownValue> Read(TranscriptSupportKey key, CancellationToken cancellation) {
    const int pageSize = 8;
    int after = -1;
    while (true) {
      cancellation.ThrowIfCancellationRequested();
      if (!Cache.TryRead(() => TranscriptMessageProjection.TryCache(() => Cache.ReadSupport(Token, key, after, pageSize)),
          out var records))
        throw TranscriptSupportException.Unavailable(cacheBusy: true);
      if (records is null) throw TranscriptSupportException.Unavailable();
      foreach (var record in records) {
        cancellation.ThrowIfCancellationRequested();
        var block = TranscriptMessageProjection.TryCache(() => TranscriptMessageProjection.DecodeRecord(record, key.Identity));
        if (record.Order <= after || block is not { Kind: TranscriptMarkdownBlockKind.Value } || block.Source != key.Source)
          throw TranscriptSupportException.Unavailable();
        after = record.Order;
        foreach (var part in block.Values)
          yield return part;
      }
      if (records.Count < pageSize) yield break;
    }
  }

  internal void Forget() => TranscriptMessageProjection.TryCache(() => Cache.TryRead(() => Cache.Invalidate(Token), out _));
}
