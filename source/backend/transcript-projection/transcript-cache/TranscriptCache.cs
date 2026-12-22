using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Urd.Core.TranscriptProjection.Cache;

// Disposable derived data. The caller must authorize each source against committed facts,
// and serialize source changes with invalidation/publication at its own boundary.
internal sealed class TranscriptCache : IDisposable {
  private const int MaxBody = 16 * 1024;
  private const int MaxPack = 256 * 1024;
  private const long DefaultBudget = 320L * 1024 * 1024;
  private const int PageSize = 4096;
  private const int MaximumPendingTouches = 192;
  private static readonly string[] databaseSuffixes = ["", "-journal", "-wal", "-shm"];
  private readonly object gate = new();
  private readonly FileStream ownership;
  private readonly SqliteConnection connection;
  private readonly long payloadBudget;
  private readonly Dictionary<long, long> pendingTouches = new();

  internal TranscriptCache(string path, int representationVersion, long budget = DefaultBudget)
      : this(path, representationVersion, budget, recover: false) { }

  private TranscriptCache(string path, int representationVersion, long budget, bool recover) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(representationVersion);
    ArgumentOutOfRangeException.ThrowIfLessThan(budget, MaxPack);
    path = Path.GetFullPath(path);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    // Reserve a database page, journal page and a 4 KiB journal header per page,
    // plus fixed overhead. temp_store keeps SQLite sort files off disk.
    long maxPages = (budget - 64 * 1024) / (3 * PageSize + 16);
    payloadBudget = maxPages * PageSize * 3 / 4;
    string versionedPath = VersionedPath(path, representationVersion);
    // Keep the lock file on disk; only the open handle grants ownership. All
    // representation databases at this path share the same hard budget.
    ownership = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    try {
      if (ownership.Length != 0)
        ownership.SetLength(0);
      PruneOtherVersions(path, versionedPath);
      if (FileLength(versionedPath) > maxPages * PageSize || File.Exists(versionedPath + "-wal")
          || File.Exists(versionedPath + "-shm") || databaseSuffixes.Sum(suffix => FileLength(versionedPath + suffix)) > budget)
        DeleteDatabase(versionedPath);
      connection = Connect(versionedPath, maxPages, recover);
    } catch {
      ownership.Dispose();
      throw;
    }
  }

  private static SqliteConnection Connect(string path, long maxPages, bool recover) {
    const int sqliteCorrupt = 11, sqliteNotADatabase = 26;
    try {
      return Connect(path, maxPages);
    } catch (Exception error) when (recover && (error is InvalidDataException
        || error is SqliteException { SqliteErrorCode: sqliteCorrupt or sqliteNotADatabase })) {
      DeleteDatabase(path);
      return Connect(path, maxPages);
    }
  }

  private static SqliteConnection Connect(string path, long maxPages) {
    var database = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = path, Pooling = false, ForeignKeys = true
    }.ToString());
    try {
      database.Open();
      using var configure = database.CreateCommand();
#pragma warning disable S2077 // These PRAGMAs require an integer literal, not a bound parameter.
      configure.CommandText = $"PRAGMA page_size={PageSize}; PRAGMA temp_store=MEMORY;";
#pragma warning restore S2077
      configure.ExecuteNonQuery();
      configure.CommandText = "PRAGMA page_size;";
      if (configure.ExecuteScalar() is not long pageSize || pageSize != PageSize)
        throw new InvalidDataException("Unsupported transcript cache page size.");
#pragma warning disable S2077 // maxPages is calculated from the numeric disk budget.
      configure.CommandText = $"PRAGMA max_page_count={maxPages};";
#pragma warning restore S2077
      if (configure.ExecuteScalar() is not long pageLimit || pageLimit > maxPages)
        throw new InvalidDataException("Couldn't set the transcript cache disk limit.");
      configure.CommandText = "PRAGMA journal_mode=DELETE;";
      if (!string.Equals(configure.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Couldn't configure the transcript cache journal.");
      using var transaction = database.BeginTransaction(deferred: true);
      configure.Transaction = transaction;
      configure.CommandText = """
      CREATE TABLE IF NOT EXISTS sources (
        session TEXT NOT NULL, entry TEXT NOT NULL, identity TEXT NOT NULL,
        generation INTEGER NOT NULL, complete INTEGER NOT NULL DEFAULT 0, total INTEGER NOT NULL DEFAULT 0, layout_total INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(session, entry));
      CREATE TABLE IF NOT EXISTS packs (
        id INTEGER PRIMARY KEY, data BLOB NOT NULL, accessed INTEGER NOT NULL);
      CREATE TABLE IF NOT EXISTS blocks (
        session TEXT NOT NULL, entry TEXT NOT NULL, block TEXT NOT NULL,
        ordinal INTEGER NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL,
        stamp TEXT NOT NULL, anchorable INTEGER NOT NULL, layout_order INTEGER, pack INTEGER NOT NULL REFERENCES packs(id) ON DELETE CASCADE,
        offset INTEGER NOT NULL, length INTEGER NOT NULL, decoded INTEGER NOT NULL, hash BLOB NOT NULL,
        PRIMARY KEY(session, entry, block));
      CREATE INDEX IF NOT EXISTS blocks_order ON blocks(session, entry, ordinal);
      CREATE INDEX IF NOT EXISTS blocks_anchor ON blocks(session, entry, anchorable, start, ordinal);
      CREATE INDEX IF NOT EXISTS blocks_pack ON blocks(pack);
      CREATE INDEX IF NOT EXISTS blocks_layout ON blocks(session, entry, layout_order) WHERE anchorable=1;
      CREATE INDEX IF NOT EXISTS packs_lru ON packs(accessed);
      """;
      configure.ExecuteNonQuery();
      transaction.Commit();
      return database;
    } catch {
      database.Dispose();
      throw;
    }
  }

  internal static T? TryCache<T>(Func<T> operation) {
    try {
      return operation();
    } catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException) {
      // A cache miss is not a history failure.
      return default;
    }
  }

  internal static TranscriptCache OpenRecovering(string path, int representationVersion) =>
      OpenRecovering(path, representationVersion, DefaultBudget);

  internal static TranscriptCache OpenRecovering(string path, int representationVersion, long budget) =>
      new(path, representationVersion, budget, recover: true);

  internal bool TryRead<T>(Func<T> read, out T result) {
    if (!Monitor.TryEnter(gate)) {
      result = default!;
      return false;
    }
    try {
      result = read();
      return true;
    } finally {
      Monitor.Exit(gate);
    }
  }

  internal static string VersionedPath(string path, int representationVersion) => $"{path}.v{representationVersion}";

  private static long FileLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

  private static void DeleteDatabase(string path) {
    foreach (string suffix in databaseSuffixes)
      File.Delete(path + suffix);
  }

  private static void PruneOtherVersions(string path, string current) {
    string prefix = Path.GetFileName(path) + ".v";
    string directory = Path.GetDirectoryName(path)!;
    foreach (string file in Directory.EnumerateFiles(directory, prefix + "*")) {
      string name = Path.GetFileName(file);
      if (!name.StartsWith(prefix, StringComparison.Ordinal))
        continue;
      var remainder = name.AsSpan(prefix.Length);
      int dash = remainder.IndexOf('-');
      var version = dash < 0 ? remainder : remainder[..dash];
      var suffix = dash < 0 ? "" : remainder[dash..].ToString();
      if (version.IsEmpty || version.ContainsAnyExceptInRange('0', '9') || !databaseSuffixes.Contains(suffix))
        continue;
      if (!file.Equals(current + suffix, StringComparison.Ordinal))
        File.Delete(file);
    }
  }

  // Look up an existing identity without creating a source or advancing its generation.
  internal TranscriptCacheToken? Find(TranscriptCacheSource source) {
    lock (gate) {
      using SqliteCommand query = Command(null, "SELECT generation FROM sources WHERE session=$s AND entry=$e AND identity=$i", source);
      return query.ExecuteScalar() is long generation ? new(source, generation) : null;
    }
  }

  // Starts a new generation only when source identity changes. Tokens from before an
  // invalidation cannot publish, even if an identity is later reused.
  internal TranscriptCacheToken Open(TranscriptCacheSource source) => Open(source, beginMessage: false)!;

  private TranscriptCacheToken? Open(TranscriptCacheSource source, bool beginMessage, long? expectedGeneration = null) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction(deferred: !beginMessage);
      using SqliteCommand query = Command(transaction, "SELECT identity, generation FROM sources WHERE session=$s AND entry=$e", source);
      using SqliteDataReader reader = query.ExecuteReader();
      bool exists = reader.Read();
      string? identity = exists ? reader.GetString(0) : null;
      long generation = exists ? reader.GetInt64(1) : 0;
      reader.Close();
      if (expectedGeneration is { } expected && (!exists || generation != expected || identity != source.Identity))
        return null;
      if (beginMessage || !exists || identity != source.Identity) {
        generation++;
        if (exists) {
          Execute(transaction, "DELETE FROM blocks WHERE session=$s AND entry=$e", source);
          DeleteEmptyPacks(transaction);
        }
        using SqliteCommand update = Command(transaction, """
          INSERT INTO sources(session,entry,identity,generation) VALUES($s,$e,$i,$g)
          ON CONFLICT(session,entry) DO UPDATE SET identity=$i,generation=$g,complete=0
          """, source);
        update.Parameters.AddWithValue("$g", generation);
        update.ExecuteNonQuery();
      }
      transaction.Commit();
      return new(source, generation);
    }
  }

  // Begin hides the old manifest and fences other builders. A crash before completion is a miss.
  internal TranscriptCacheToken BeginMessage(TranscriptCacheSource source) => Open(source, beginMessage: true)!;

  internal TranscriptCacheToken? BeginMessage(TranscriptCacheToken token) =>
      Open(token.Source, beginMessage: true, expectedGeneration: token.Generation);

  // Fence even a completed generation before deleting its manifest and packs.
  internal bool AbandonMessage(TranscriptCacheToken token) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      using SqliteCommand update = Command(transaction, """
        UPDATE sources SET identity='',generation=generation+1,complete=0,total=0
        WHERE session=$s AND entry=$e AND identity=$i AND generation=$g
        """, token.Source);
      update.Parameters.AddWithValue("$g", token.Generation);
      if (update.ExecuteNonQuery() != 1)
        return false;
      Execute(transaction, "DELETE FROM blocks WHERE session=$s AND entry=$e", token.Source);
      DeleteEmptyPacks(transaction);
      transaction.Commit();
      return true;
    }
  }

  internal bool CompleteMessage(TranscriptCacheToken token, int expectedCount) {
    ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      if (!CompleteMessage(transaction, token, expectedCount))
        return false;
      transaction.Commit();
      return true;
    }
  }

  private bool CompleteMessage(SqliteTransaction transaction, TranscriptCacheToken token, int expectedCount) {
    using SqliteCommand command = Command(transaction, """
      UPDATE sources SET complete=1,total=$count,layout_total=(SELECT COUNT(*) FROM blocks WHERE session=$s AND entry=$e AND anchorable=1) WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=0
      AND (SELECT COUNT(*) FROM blocks WHERE session=$s AND entry=$e)=$count
      AND (SELECT COUNT(DISTINCT ordinal) FROM blocks WHERE session=$s AND entry=$e)=$count
      AND NOT EXISTS (SELECT 1 FROM blocks WHERE session=$s AND entry=$e AND (ordinal < 0 OR ordinal >= $count))
      """, token.Source);
    command.Parameters.AddWithValue("$g", token.Generation);
    command.Parameters.AddWithValue("$count", expectedCount);
    if (command.ExecuteNonQuery() != 1)
      return false;
    Execute(transaction, """
      WITH ranked AS (SELECT block, ROW_NUMBER() OVER (ORDER BY ordinal) - 1 AS rank
        FROM blocks WHERE session=$s AND entry=$e AND anchorable=1)
      UPDATE blocks SET layout_order=(SELECT rank FROM ranked WHERE ranked.block=blocks.block)
      WHERE session=$s AND entry=$e AND anchorable=1
      """, token.Source);
    return true;
  }

  internal int? TotalLayoutBlocks(TranscriptCacheToken token) {
    lock (gate) {
      using SqliteCommand command = Command(null, """
        SELECT layout_total FROM sources WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=1
        AND (layout_total > 0 OR (total=0 AND NOT EXISTS (SELECT 1 FROM blocks WHERE session=$s AND entry=$e)))
        """, token.Source);
      command.Parameters.AddWithValue("$g", token.Generation);
      return command.ExecuteScalar() is long count and >= 0 and <= int.MaxValue ? (int)count : null;
    }
  }

  internal void RetractAll() {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      Execute(transaction, "UPDATE sources SET identity='',generation=generation+1,complete=0");
      Execute(transaction, "DELETE FROM packs");
      transaction.Commit();
      pendingTouches.Clear();
    }
  }

  internal void RetractSession(Guid sessionId) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      using SqliteCommand update = Command(transaction, "UPDATE sources SET identity='',generation=generation+1,complete=0 WHERE session=$s");
      update.Parameters.AddWithValue("$s", sessionId.ToString("D"));
      update.ExecuteNonQuery();
      using SqliteCommand delete = Command(transaction, "DELETE FROM blocks WHERE session=$s");
      delete.Parameters.AddWithValue("$s", sessionId.ToString("D"));
      delete.ExecuteNonQuery();
      DeleteEmptyPacks(transaction);
      transaction.Commit();
    }
  }

  // A batch is one immutable pack. Compression happens before the cache lock.
  internal bool Publish(TranscriptCacheToken token, IReadOnlyList<TranscriptCacheRecord> records, int? finalCount = null) {
    if (records.Count == 0)
      return finalCount is null || CompleteMessage(token, finalCount.Value);
    using var pack = new MemoryStream();
    Span<byte> compressed = stackalloc byte[BrotliEncoder.GetMaxCompressedLength(MaxBody)];
    var pages = new List<(TranscriptCacheRecord Record, int Offset, int Length, byte[] Hash)>();
    foreach (TranscriptCacheRecord record in records) {
      if (record.Body.Length is 0 or > MaxBody || record.SourceStart < 0 || record.SourceEnd < record.SourceStart)
        throw new ArgumentException("Invalid bounded transcript record.", nameof(records));
      int offset = checked((int)pack.Length);
      if (!BrotliEncoder.TryCompress(record.Body, compressed, out int length, quality: 1, window: 22))
        throw new InvalidDataException("Couldn't compress a bounded transcript record.");
      pack.Write(compressed[..length]);
      if (pack.Length > MaxPack)
        throw new ArgumentException("Compressed pack exceeds the limit.", nameof(records));
      pages.Add((record, offset, length, SHA256.HashData(record.Body)));
    }
    if (pack.Length > payloadBudget)
      return false;
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      using SqliteCommand valid = Command(transaction, "SELECT generation FROM sources WHERE session=$s AND entry=$e AND identity=$i AND complete=0", token.Source);
      if (valid.ExecuteScalar() is not long generation || generation != token.Generation)
        return false;
      FlushTouches(transaction);
      // Evict before allocating pages, not after reaching SQLite's hard page limit.
      Evict(transaction, Math.Max(0, payloadBudget - pack.Length));
      using SqliteCommand insertPack = Command(transaction, "INSERT INTO packs(data,accessed) VALUES($data,$time); SELECT last_insert_rowid();");
      insertPack.Parameters.AddWithValue("$data", pack.ToArray());
      insertPack.Parameters.AddWithValue("$time", DateTime.UtcNow.Ticks);
      long packId = (long)insertPack.ExecuteScalar()!;
      using SqliteCommand insert = Command(transaction, """
        INSERT INTO blocks(session,entry,block,ordinal,start,end,stamp,anchorable,pack,offset,length,decoded,hash)
        VALUES($s,$e,$block,$order,$start,$end,$stamp,$anchorable,$pack,$offset,$length,$decoded,$hash)
        """, token.Source);
      insert.Parameters.AddWithValue("$pack", packId);
      SqliteParameter block = insert.Parameters.Add("$block", SqliteType.Text);
      SqliteParameter order = insert.Parameters.Add("$order", SqliteType.Integer);
      SqliteParameter start = insert.Parameters.Add("$start", SqliteType.Integer);
      SqliteParameter end = insert.Parameters.Add("$end", SqliteType.Integer);
      SqliteParameter stamp = insert.Parameters.Add("$stamp", SqliteType.Text);
      insert.Parameters.AddWithValue("$anchorable", 1);
      SqliteParameter offset = insert.Parameters.Add("$offset", SqliteType.Integer);
      SqliteParameter length = insert.Parameters.Add("$length", SqliteType.Integer);
      SqliteParameter decoded = insert.Parameters.Add("$decoded", SqliteType.Integer);
      SqliteParameter hash = insert.Parameters.Add("$hash", SqliteType.Blob);
      insert.Prepare();
      foreach (var page in pages) {
        block.Value = page.Record.BlockId;
        order.Value = page.Record.Order;
        start.Value = page.Record.SourceStart;
        end.Value = page.Record.SourceEnd;
        stamp.Value = page.Record.ContentStamp;
        offset.Value = page.Offset;
        length.Value = page.Length;
        decoded.Value = page.Record.Body.Length;
        hash.Value = page.Hash;
        insert.ExecuteNonQuery();
      }
      // An invalid manifest must roll back the last pack and its evictions too.
      if (finalCount is { } count && !CompleteMessage(transaction, token, count))
        return false;
      transaction.Commit();
      pendingTouches.Clear();
      return true;
    }
  }

  // Tail when offset is null; otherwise begin at the block containing or preceding it.
  internal IReadOnlyList<TranscriptCacheRecord> ReadLayout(TranscriptCacheToken token, int? offset, int count, int before = 0) =>
      ReadPages(token, offset, count, before) ?? [];

  private List<TranscriptCacheRecord>? ReadPages(TranscriptCacheToken token, int? offset, int count, int before) {
    ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 193);
    var pages = new List<(string Id, int Order, int Start, int End, string Stamp, byte[] Data, int Decoded, byte[] Hash, int LayoutOrder)>();
    bool tail = offset is null;
    lock (gate) {
      string position = """
        AND b.layout_order >= MAX(0, COALESCE(
          (SELECT layout_order FROM blocks WHERE session=$s AND entry=$e AND anchorable=1 AND start <= $offset ORDER BY start DESC, ordinal DESC LIMIT 1), 0) - $before)
        """;
      if (offset is null) position = "";
      string order = "b.layout_order";
      string direction = tail ? " DESC" : " ASC";
      order += direction;
      using SqliteCommand query = Command(null, $"""
        SELECT b.block,b.ordinal,b.start,b.end,b.stamp,b.offset,b.length,b.decoded,b.hash,
          CASE WHEN b.length BETWEEN 1 AND $pageBytes AND length(p.data) <= $packBytes
              THEN substr(p.data,b.offset+1,b.length) END,p.id,b.anchorable,length(p.data),p.accessed,b.layout_order,b.ordinal
        FROM blocks b JOIN sources s ON s.session=b.session AND s.entry=b.entry
        JOIN packs p ON p.id=b.pack
        WHERE b.session=$s AND b.entry=$e AND s.identity=$i AND s.generation=$generation AND s.complete=1
        AND b.anchorable=1
        {position}
        ORDER BY {order} LIMIT $count
        """, token.Source);
      query.Parameters.AddWithValue("$generation", token.Generation);
      query.Parameters.AddWithValue("$offset", (object?)offset ?? DBNull.Value);
      query.Parameters.AddWithValue("$count", count);
      query.Parameters.AddWithValue("$before", before);
      query.Parameters.AddWithValue("$pageBytes", BrotliEncoder.GetMaxCompressedLength(MaxBody));
      query.Parameters.AddWithValue("$packBytes", MaxPack);
      long now = DateTime.UtcNow.Ticks;
      long refreshBefore = now - 10 * TimeSpan.TicksPerSecond;
      using SqliteDataReader reader = query.ExecuteReader();
      while (reader.Read()) {
        long start = reader.GetInt64(5), length = reader.GetInt64(6), decoded = reader.GetInt64(7);
        if (start is < 0 or > MaxPack || decoded is <= 0 or > MaxBody || reader[9] is not byte[] data
            || data.Length != length || start + length > reader.GetInt64(12) || reader[8] is not byte[] hash
            || reader.GetInt64(15) != reader.GetInt64(1)
            || reader.IsDBNull(14) || reader.GetInt64(14) is < 0 or > int.MaxValue)
          return null;
        pages.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
          reader.GetString(4), data, (int)decoded, hash, reader.GetInt32(14)));
        if (reader.GetInt64(13) < refreshBefore) {
          long id = reader.GetInt64(10);
          if (pendingTouches.Count < MaximumPendingTouches || pendingTouches.ContainsKey(id))
            pendingTouches[id] = now;
        }
      }
    }
    var result = new List<TranscriptCacheRecord>(pages.Count);
    foreach (var page in pages) {
      byte[] body = new byte[page.Decoded];
      if (!BrotliDecoder.TryDecompress(page.Data, body, out int written) || written != page.Decoded
          || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(body), page.Hash))
        return null;
      result.Add(new(page.Id, page.Order, page.Start, page.End, page.Stamp, body, page.LayoutOrder));
    }
    if (tail)
      result.Reverse();
    return result;
  }

  // Recency is a disposable eviction hint. A viewport cache hit should never
  // wait for a rollback-journal commit just to record an access. Fold bounded
  // hints into the next pack write (the only operation that needs eviction).
  private void FlushTouches(SqliteTransaction transaction) {
    if (pendingTouches.Count == 0)
      return;
    using SqliteCommand touch = Command(transaction, "UPDATE packs SET accessed=$time WHERE id=$id AND accessed<$time");
    SqliteParameter time = touch.Parameters.Add("$time", SqliteType.Integer);
    SqliteParameter id = touch.Parameters.Add("$id", SqliteType.Integer);
    touch.Prepare();
    foreach (var pending in pendingTouches) {
      id.Value = pending.Key;
      time.Value = pending.Value;
      touch.ExecuteNonQuery();
    }
  }

  private void Evict(SqliteTransaction transaction, long target) {
    const string victims = "SELECT id FROM (SELECT id, SUM(length(data)) OVER (ORDER BY accessed DESC, id DESC) AS total FROM packs) WHERE total > $budget";
    Execute(transaction, $"UPDATE sources SET complete=0 WHERE (session,entry) IN (SELECT session,entry FROM blocks WHERE pack IN ({victims}))", budgetValue: target);
    Execute(transaction, $"DELETE FROM packs WHERE id IN ({victims})", budgetValue: target);
  }

  private void DeleteEmptyPacks(SqliteTransaction transaction) =>
      Execute(transaction, "DELETE FROM packs WHERE NOT EXISTS (SELECT 1 FROM blocks WHERE blocks.pack=packs.id)");

  private void Execute(SqliteTransaction? transaction, string sql, TranscriptCacheSource? source = null, long? budgetValue = null) {
    using SqliteCommand command = Command(transaction, sql, source);
    if (budgetValue is not null)
      command.Parameters.AddWithValue("$budget", budgetValue.Value);
    command.ExecuteNonQuery();
  }

  private SqliteCommand Command(SqliteTransaction? transaction, string sql, TranscriptCacheSource? source = null) {
    SqliteCommand command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    if (source is not null) {
      command.Parameters.AddWithValue("$s", source.SessionId.ToString("D"));
      command.Parameters.AddWithValue("$e", source.EntryId.ToString("D"));
      command.Parameters.AddWithValue("$i", source.Identity);
    }
    return command;
  }

  public void Dispose() {
    lock (gate) {
      try {
        connection.Dispose();
      } finally {
        ownership.Dispose();
      }
    }
  }
}
