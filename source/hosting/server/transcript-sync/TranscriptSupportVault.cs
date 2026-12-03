using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed record TranscriptSupportDescriptor(Guid Id, int ByteLength);

internal enum TranscriptSupportFailure { Missing, Unavailable, HistoryChanged }

internal readonly record struct TranscriptSupportRead(TranscriptSupportLease? Lease, TranscriptSupportFailure? Failure, Guid Session);

// The vault is separate from layout and uses FIFO admission. Retired leased entries still count
// against both limits until the HTTP writers release them; they are never reopened.
internal sealed class TranscriptSupportVault(int byteLimit = 8 * 1024 * 1024, int entryLimit = 32, int readLimit = 4) {
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, LinkedListNode<Entry>> byId = new();
  private readonly LinkedList<Entry> entries = new();
  private readonly HashSet<TranscriptSupportLease> leases = [];
  private int bytes;
  private int retained;

  internal bool Add(Entry entry) {
    lock (gate) {
      int size = entry.Descriptor.ByteLength;
      if (size > byteLimit || !CanAdmit(size))
        return false;
      var node = entries.First;
      while (node is not null && (retained >= entryLimit || size > byteLimit - bytes)) {
        var next = node.Next;
        if (node.Value.Readers == 0)
          Retire(node);
        node = next;
      }
      byId.Add(entry.Descriptor.Id, entries.AddLast(entry));
      bytes += size;
      retained++;
      return true;
    }
  }

  private bool CanAdmit(int size) {
    int count = retained;
    int available = byteLimit - bytes;
    for (var node = entries.First; node is not null && (count >= entryLimit || size > available); node = node.Next) {
      if (node.Value.Readers == 0) {
        count--;
        available += node.Value.Descriptor.ByteLength;
      }
    }
    return count < entryLimit && size <= available;
  }

  internal bool Contains(TranscriptSupportDescriptor? support) {
    lock (gate)
      return support is null || byId.ContainsKey(support.Id);
  }

  internal bool Grant(Guid scope, IReadOnlyList<TranscriptFrame> frames) {
    lock (gate) {
      if (frames.Any(frame => frame.Support is { } support && !byId.ContainsKey(support.Id)))
        return false;
      foreach (TranscriptFrame frame in frames)
        if (frame.Support is { } support)
          byId[support.Id].Value.Grants.Add(scope);
      return true;
    }
  }

  internal TranscriptSupportRead Open(Guid id, Guid scope, Guid session,
      Func<Entry, bool> authorize, Func<Entry, TranscriptSupportFailure?> validate) {
    lock (gate) {
      if (!byId.TryGetValue(id, out var node) || !node.Value.Grants.Contains(scope) || !authorize(node.Value))
        return new(null, TranscriptSupportFailure.Missing, session);
      if (leases.Count >= readLimit)
        return new(null, TranscriptSupportFailure.Unavailable, session);
      var lease = new TranscriptSupportLease(this, node.Value, scope, validate);
      node.Value.Readers++;
      leases.Add(lease);
      return new(lease, null, session);
    }
  }

  internal void RevokeWatch(Guid scope) {
    lock (gate) {
      foreach (Entry entry in entries)
        entry.Grants.Remove(scope);
      foreach (var lease in leases)
        if (lease.Scope == scope)
          lease.Revoke();
    }
  }

  internal void RevokeChat(Guid session) {
    lock (gate) {
      var node = entries.First;
      while (node is not null) {
        var next = node.Next;
        if (node.Value.Cursor.Session == session)
          Retire(node);
        node = next;
      }
      foreach (var lease in leases)
        if (lease.Session == session)
          lease.Revoke();
    }
  }

  internal void Clear() {
    lock (gate) {
      while (entries.First is { } first)
        Retire(first);
      foreach (var lease in leases)
        lease.Revoke();
    }
  }

  internal void Release(TranscriptSupportLease lease, Entry entry) {
    lock (gate) {
      if (!leases.Remove(lease))
        return;
      if (--entry.Readers == 0 && entry.Retired)
        Free(entry);
      lease.ReleaseCancellation();
    }
  }

  private void Retire(LinkedListNode<Entry> node) {
    var entry = node.Value;
    byId.Remove(entry.Descriptor.Id);
    entries.Remove(node);
    entry.Retired = true;
    if (entry.Readers == 0)
      Free(entry);
  }

  private void Free(Entry entry) {
    bytes -= entry.Descriptor.ByteLength;
    retained--;
  }

  internal sealed class Entry(TranscriptSupportDescriptor descriptor, TranscriptFrameCursor cursor,
      TranscriptSyncSource source, long[] ordinals, KeyValuePair<string, byte[]>[] records) {
    internal TranscriptSupportDescriptor Descriptor { get; } = descriptor;
    internal TranscriptFrameCursor Cursor { get; } = cursor;
    internal TranscriptSyncSource Source { get; } = source;
    internal long[] Ordinals { get; } = ordinals;
    internal KeyValuePair<string, byte[]>[] Records { get; } = records;
    internal HashSet<Guid> Grants { get; } = [];
    internal int Readers { get; set; }
    internal bool Retired { get; set; }

    internal static TranscriptProjectionError? Prepare(IReadOnlyDictionary<string, byte[]> values,
        TranscriptFrameCursor cursor, TranscriptSyncSource source, long[] ordinals, out Entry? entry) {
      entry = null;
      if (values.Count > TranscriptSupportClosure.MaximumDigests)
        return new(TranscriptProjectionErrorReason.SupportBudgetExceeded, false);
      int size = 0;
      foreach (var (digest, value) in values) {
        if (digest.Length != 64 || digest.Any(character => character is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
          return new(TranscriptProjectionErrorReason.SupportUnavailable, true);
        if (value.Length > TranscriptSupportClosure.MaximumBytes - size)
          return new(TranscriptProjectionErrorReason.SupportBudgetExceeded, false);
        size += value.Length;
      }
      entry = new(new(Guid.NewGuid(), size + values.Count * 68), cursor, source, ordinals,
          values.OrderBy(record => record.Key, StringComparer.Ordinal).ToArray());
      return null;
    }
  }
}
