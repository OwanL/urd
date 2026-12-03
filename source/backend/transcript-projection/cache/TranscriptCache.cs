using System.IO.Compression;
using System.Security.Cryptography;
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
      CREATE TABLE IF NOT EXISTS support_index (
        session TEXT NOT NULL, entry TEXT NOT NULL, block TEXT NOT NULL,
        owner_entry TEXT NOT NULL, message TEXT NOT NULL, entry_order INTEGER NOT NULL, ordinal INTEGER NOT NULL,
        kind INTEGER NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, digest TEXT NOT NULL,
        PRIMARY KEY(session, entry, block, owner_entry, message, entry_order, kind, start, end, digest),
        FOREIGN KEY(session, entry, block) REFERENCES blocks(session, entry, block) ON DELETE CASCADE);
      CREATE INDEX IF NOT EXISTS support_lookup ON support_index(session, entry, owner_entry, message, entry_order, kind, start, end, digest, ordinal);
      CREATE INDEX IF NOT EXISTS packs_lru ON packs(accessed);
      CREATE TABLE IF NOT EXISTS list_layouts (
        session TEXT NOT NULL, entry TEXT NOT NULL, origin INTEGER NOT NULL,
        first_order INTEGER NOT NULL, end_order INTEGER NOT NULL, loose INTEGER NOT NULL,
        PRIMARY KEY(session, entry, origin));
      CREATE INDEX IF NOT EXISTS list_layouts_order ON list_layouts(session, entry, first_order);
      """;
      configure.ExecuteNonQuery();
      return database;
    } catch {
      database.Dispose();
      throw;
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

  internal void WaitForReadTurn() {
    Monitor.Enter(gate);
    Monitor.Exit(gate);
  }

  internal Task ReadAfterTurnAsync(Action read, CancellationToken cancellation) => Task.Run(() => {
    lock (gate) {
      cancellation.ThrowIfCancellationRequested();
      read();
    }
  }, cancellation);

  private static string VersionedPath(string path, int representationVersion) => $"{path}.v{representationVersion}";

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
  internal TranscriptCacheToken Open(TranscriptCacheSource source) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
      using SqliteCommand query = Command(transaction, "SELECT identity, generation FROM sources WHERE session=$s AND entry=$e", source);
      using SqliteDataReader reader = query.ExecuteReader();
      bool exists = reader.Read();
      string? identity = exists ? reader.GetString(0) : null;
      long generation = exists ? reader.GetInt64(1) : 0;
      reader.Close();
      if (!exists || identity != source.Identity) {
        generation++;
        if (exists) {
          Execute(transaction, "DELETE FROM blocks WHERE session=$s AND entry=$e", source);
          Execute(transaction, "DELETE FROM list_layouts WHERE session=$s AND entry=$e", source);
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

  // Retain the generation tombstone so an in-flight writer cannot resurrect data.
  internal void Retract(Guid sessionId, Guid entryId) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      var source = new TranscriptCacheSource(sessionId, entryId, "");
      Execute(transaction, "DELETE FROM blocks WHERE session=$s AND entry=$e", source);
      Execute(transaction, "DELETE FROM list_layouts WHERE session=$s AND entry=$e", source);
      Execute(transaction, """
        INSERT INTO sources(session,entry,identity,generation) VALUES($s,$e,'',1)
        ON CONFLICT(session,entry) DO UPDATE SET identity='',generation=generation+1,complete=0
        """, source);
      DeleteEmptyPacks(transaction);
      transaction.Commit();
    }
  }

  // Begin hides the old manifest and fences other builders. A crash before completion is a miss.
  internal TranscriptCacheToken? BeginMessage(TranscriptCacheToken token) {
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      using SqliteCommand update = Command(transaction, "UPDATE sources SET generation=generation+1,complete=0 WHERE session=$s AND entry=$e AND identity=$i AND generation=$g", token.Source);
      update.Parameters.AddWithValue("$g", token.Generation);
      if (update.ExecuteNonQuery() != 1)
        return null;
      Execute(transaction, "DELETE FROM blocks WHERE session=$s AND entry=$e", token.Source);
      Execute(transaction, "DELETE FROM list_layouts WHERE session=$s AND entry=$e", token.Source);
      DeleteEmptyPacks(transaction);
      transaction.Commit();
      return token with { Generation = token.Generation + 1 };
    }
  }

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
      Execute(transaction, "DELETE FROM list_layouts WHERE session=$s AND entry=$e", token.Source);
      DeleteEmptyPacks(transaction);
      transaction.Commit();
      return true;
    }
  }

  internal bool CompleteMessage(TranscriptCacheToken token, int expectedCount) {
    ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);
    lock (gate) {
      using SqliteTransaction transaction = connection.BeginTransaction();
      using SqliteCommand command = Command(transaction, """
        UPDATE sources SET complete=1,total=$count,layout_total=(SELECT COUNT(*) FROM blocks WHERE session=$s AND entry=$e AND anchorable=1) WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=0
        AND (SELECT COUNT(*) FROM blocks WHERE session=$s AND entry=$e)=$count
        AND (SELECT COUNT(DISTINCT ordinal) FROM blocks WHERE session=$s AND entry=$e)=$count
        AND NOT EXISTS (SELECT 1 FROM blocks WHERE session=$s AND entry=$e AND (ordinal < 0 OR ordinal >= $count))
        AND NOT EXISTS (SELECT 1 FROM list_layouts WHERE session=$s AND entry=$e AND end_order > $count)
        AND NOT EXISTS (
          SELECT 1 FROM (SELECT first_order, LAG(end_order) OVER (ORDER BY first_order, origin) AS previous_end
            FROM list_layouts WHERE session=$s AND entry=$e)
          WHERE previous_end > first_order)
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
      transaction.Commit();
      return true;
    }
  }

  internal bool Invalidate(TranscriptCacheToken token) {
    lock (gate) {
      using var command = Command(null, """
        UPDATE sources SET complete=0,generation=generation+1 WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=1
        """, token.Source);
      command.Parameters.AddWithValue("$g", token.Generation);
      return command.ExecuteNonQuery() == 1;
    }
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

  internal int? TotalBlocks(TranscriptCacheToken token) {
    lock (gate) {
      using SqliteCommand command = Command(null, """
        SELECT total FROM sources
        WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=1
        AND (total <> 0 OR NOT EXISTS (SELECT 1 FROM blocks WHERE session=$s AND entry=$e))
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
      Execute(transaction, "DELETE FROM list_layouts");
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
      using SqliteCommand deleteLayouts = Command(transaction, "DELETE FROM list_layouts WHERE session=$s");
      deleteLayouts.Parameters.AddWithValue("$s", sessionId.ToString("D"));
      deleteLayouts.ExecuteNonQuery();
      DeleteEmptyPacks(transaction);
      transaction.Commit();
    }
  }

  // Remove only the unpublished suffix affected by a late grammar flip.
  // Packs already written remain immutable and the manifest stays hidden.
  internal bool ReplaceSuffix(TranscriptCacheToken token, int firstOrder) {
    lock (gate) {
      using var transaction = connection.BeginTransaction();
      using var valid = Command(transaction, """
        SELECT generation FROM sources WHERE session=$s AND entry=$e AND identity=$i AND complete=0
        """, token.Source);
      if (valid.ExecuteScalar() is not long generation || generation != token.Generation) return false;
      using var delete = Command(transaction, """
        DELETE FROM blocks WHERE session=$s AND entry=$e AND ordinal >= $first;
        DELETE FROM list_layouts WHERE session=$s AND entry=$e AND first_order >= $first;
        """, token.Source);
      delete.Parameters.AddWithValue("$first", firstOrder);
      delete.ExecuteNonQuery();
      DeleteEmptyPacks(transaction);
      transaction.Commit();
      return true;
    }
  }

  // Repair only manifest rows. Existing compressed bodies, including suffix packs,
  // remain immutable. A different block count requires reranking suffix metadata.
  internal bool ApplyReferenceRepairs(TranscriptCacheToken token, IReadOnlyList<TranscriptMarkdownReferenceRepair> repairs) {
    lock (gate) {
      using var transaction = connection.BeginTransaction();
      using var valid = Command(transaction, """
        SELECT generation FROM sources WHERE session=$s AND entry=$e AND identity=$i AND complete=0
        """, token.Source);
      if (valid.ExecuteScalar() is not long generation || generation != token.Generation) return false;
      using var overlap = Command(transaction, """
        SELECT end_order FROM list_layouts WHERE session=$s AND entry=$e AND first_order < $end
        ORDER BY first_order DESC LIMIT 1
        """, token.Source);
      var overlapEnd = overlap.Parameters.Add("$end", SqliteType.Integer);
      using var packs = Command(transaction, """
        SELECT DISTINCT pack FROM blocks WHERE session=$s AND entry=$e AND ordinal >= $first AND ordinal < $end
        """, token.Source);
      var packsFirst = packs.Parameters.Add("$first", SqliteType.Integer);
      var packsEnd = packs.Parameters.Add("$end", SqliteType.Integer);
      using var delete = Command(transaction, """
        DELETE FROM blocks WHERE session=$s AND entry=$e AND ordinal >= $first AND ordinal < $end
        """, token.Source);
      var deleteFirst = delete.Parameters.Add("$first", SqliteType.Integer);
      var deleteEnd = delete.Parameters.Add("$end", SqliteType.Integer);
      using var shift = Command(transaction, """
        UPDATE blocks SET ordinal=ordinal+$delta WHERE session=$s AND entry=$e AND ordinal >= $end;
        UPDATE support_index SET ordinal=ordinal+$delta WHERE session=$s AND entry=$e AND ordinal >= $end;
        UPDATE list_layouts SET first_order=first_order+$delta,end_order=end_order+$delta
          WHERE session=$s AND entry=$e AND first_order >= $end;
        """, token.Source);
      var shiftEnd = shift.Parameters.Add("$end", SqliteType.Integer);
      var shiftDelta = shift.Parameters.Add("$delta", SqliteType.Integer);
      var affectedPacks = new HashSet<long>();
      foreach (var repair in repairs) {
        int end = checked(repair.FirstOrder + repair.OldCount);
        // Open-list overlays should not intersect independently repaired roots.
        // Refuse ambiguous overlays rather than authorize a wrong layout.
        overlapEnd.Value = end;
        if (overlap.ExecuteScalar() is long layoutEnd && layoutEnd > repair.FirstOrder) return false;
        packsFirst.Value = deleteFirst.Value = repair.FirstOrder;
        packsEnd.Value = deleteEnd.Value = end;
        using (var reader = packs.ExecuteReader()) {
          while (reader.Read()) affectedPacks.Add(reader.GetInt64(0));
        }
        if (delete.ExecuteNonQuery() != repair.OldCount) return false;
        int delta = repair.Blocks.Count - repair.OldCount;
        if (delta != 0) {
          shiftEnd.Value = end;
          shiftDelta.Value = delta;
          shift.ExecuteNonQuery();
        }
      }
      using var clean = Command(transaction, """
        DELETE FROM packs WHERE id=$pack AND NOT EXISTS (SELECT 1 FROM blocks WHERE pack=$pack)
        """);
      var packId = clean.Parameters.Add("$pack", SqliteType.Integer);
      foreach (long id in affectedPacks) {
        packId.Value = id;
        clean.ExecuteNonQuery();
      }
      transaction.Commit();
      return true;
    }
  }

  // Changes are accumulated by construct origin; records remain immutable.
  internal bool Apply(TranscriptCacheToken token, TranscriptMarkdownListLayout layout) {
    if (layout.SourceStart < 0 || layout.FirstOrder < 0 || layout.EndOrder <= layout.FirstOrder)
      throw new ArgumentException("Invalid list layout range.", nameof(layout));
    lock (gate) {
      using SqliteCommand command = Command(null, """
        INSERT INTO list_layouts(session,entry,origin,first_order,end_order,loose)
        SELECT $s,$e,$origin,$first,$end,$loose FROM sources
        WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=0
        ON CONFLICT(session,entry,origin) DO UPDATE SET
          first_order=MIN(first_order,excluded.first_order), end_order=MAX(end_order,excluded.end_order), loose=excluded.loose
        """, token.Source);
      command.Parameters.AddWithValue("$g", token.Generation);
      command.Parameters.AddWithValue("$origin", layout.SourceStart);
      command.Parameters.AddWithValue("$first", layout.FirstOrder);
      command.Parameters.AddWithValue("$end", layout.EndOrder);
      command.Parameters.AddWithValue("$loose", layout.Loose ? 1 : 0);
      return command.ExecuteNonQuery() == 1;
    }
  }

  // A null result is a miss, including an excessive number of intersecting layouts.
  internal IReadOnlyList<TranscriptMarkdownListLayout>? ReadLayouts(TranscriptCacheToken token, int firstOrder, int endOrder) {
    ArgumentOutOfRangeException.ThrowIfNegative(firstOrder);
    ArgumentOutOfRangeException.ThrowIfLessThan(endOrder, firstOrder);
    const int maxLayouts = 1024;
    lock (gate) {
      using SqliteCommand valid = Command(null, """
        SELECT total FROM sources WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=1
        """, token.Source);
      valid.Parameters.AddWithValue("$g", token.Generation);
      if (valid.ExecuteScalar() is not long total || total is < 0 or > int.MaxValue || endOrder > total)
        return null;
      if (firstOrder == endOrder)
        return [];
      // Provisional list groups do not overlap: the previous group closes before
      // another starts. Descending first_order finds the predecessor with one
      // indexed seek, without scanning layouts from the beginning of a message.
      using SqliteCommand query = Command(null, """
        SELECT origin,first_order,end_order,loose FROM list_layouts
        WHERE session=$s AND entry=$e AND first_order < $end
        ORDER BY first_order DESC LIMIT $limit
        """, token.Source);
      query.Parameters.AddWithValue("$end", endOrder);
      query.Parameters.AddWithValue("$limit", maxLayouts + 1);
      using SqliteDataReader reader = query.ExecuteReader();
      var layouts = new List<TranscriptMarkdownListLayout>();
      while (reader.Read()) {
        long origin = reader.GetInt64(0), first = reader.GetInt64(1), end = reader.GetInt64(2), loose = reader.GetInt64(3);
        if (origin is < 0 or > int.MaxValue || first < 0 || end < first || end > total || loose is < 0 or > 1)
          return null;
        if (end <= firstOrder)
          break;
        if (layouts.Count == maxLayouts)
          return null;
        layouts.Add(new((int)origin, (int)first, (int)end, loose == 1));
      }
      return layouts;
    }
  }

  // A batch is one immutable pack. Compression happens before the cache lock.
  internal bool Publish(TranscriptCacheToken token, IReadOnlyList<TranscriptCacheRecord> records) {
    if (records.Count == 0)
      return true;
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
      SqliteParameter anchorable = insert.Parameters.Add("$anchorable", SqliteType.Integer);
      SqliteParameter offset = insert.Parameters.Add("$offset", SqliteType.Integer);
      SqliteParameter length = insert.Parameters.Add("$length", SqliteType.Integer);
      SqliteParameter decoded = insert.Parameters.Add("$decoded", SqliteType.Integer);
      SqliteParameter hash = insert.Parameters.Add("$hash", SqliteType.Blob);
      insert.Prepare();
      using SqliteCommand support = Command(transaction, """
        INSERT INTO support_index(session,entry,block,owner_entry,message,entry_order,ordinal,kind,start,end,digest)
        VALUES($s,$e,$block,$owner,$message,$entryOrder,$ordinal,$kind,$start,$end,$digest)
        """, token.Source);
      var supportBlock = support.Parameters.Add("$block", SqliteType.Text);
      var owner = support.Parameters.Add("$owner", SqliteType.Text);
      var message = support.Parameters.Add("$message", SqliteType.Text);
      var entryOrder = support.Parameters.Add("$entryOrder", SqliteType.Integer);
      var supportOrdinal = support.Parameters.Add("$ordinal", SqliteType.Integer);
      var kind = support.Parameters.Add("$kind", SqliteType.Integer);
      var supportStart = support.Parameters.Add("$start", SqliteType.Integer);
      var supportEnd = support.Parameters.Add("$end", SqliteType.Integer);
      var digest = support.Parameters.Add("$digest", SqliteType.Text);
      support.Prepare();
      foreach (var page in pages) {
        block.Value = page.Record.BlockId;
        order.Value = page.Record.Order;
        start.Value = page.Record.SourceStart;
        end.Value = page.Record.SourceEnd;
        stamp.Value = page.Record.ContentStamp;
        anchorable.Value = page.Record.Anchorable ? 1 : 0;
        offset.Value = page.Offset;
        length.Value = page.Length;
        decoded.Value = page.Record.Body.Length;
        hash.Value = page.Hash;
        insert.ExecuteNonQuery();
        if (page.Record.SupportKeys is not null) {
          foreach (var key in page.Record.SupportKeys.Distinct()) {
            if (!key.Valid || page.Record.Anchorable)
              throw new ArgumentException("Invalid transcript support index key.", nameof(records));
            supportBlock.Value = page.Record.BlockId;
            owner.Value = key.Identity.EntryId.ToString("D");
            message.Value = key.Identity.MessageId.ToString("D");
            entryOrder.Value = key.Identity.EntryOrder;
            supportOrdinal.Value = page.Record.Order;
            kind.Value = (int)key.Kind;
            supportStart.Value = key.Source.Start;
            supportEnd.Value = key.Source.End;
            digest.Value = key.Digest;
            support.ExecuteNonQuery();
          }
        }
      }
      transaction.Commit();
      pendingTouches.Clear();
      return true;
    }
  }

  // Tail when offset is null; otherwise begin at the block containing or preceding it.
  internal IReadOnlyList<TranscriptCacheRecord> Read(TranscriptCacheToken token, int? offset, int count) =>
      ReadPages(token, offset, count, layoutOnly: false, supportKey: null, afterOrder: -1) ?? [];

  internal IReadOnlyList<TranscriptCacheRecord> ReadLayout(TranscriptCacheToken token, int? offset, int count) =>
      ReadPages(token, offset, count, layoutOnly: true, supportKey: null, afterOrder: -1) ?? [];

  internal IReadOnlyList<TranscriptCacheRecord>? ReadSupport(TranscriptCacheToken token, TranscriptSupportKey key, int afterOrder, int count) {
    ArgumentOutOfRangeException.ThrowIfLessThan(afterOrder, -1);
    if (!key.Valid)
      throw new ArgumentException("Invalid transcript support key.", nameof(key));
    return ReadPages(token, null, count, layoutOnly: false, supportKey: key, afterOrder: afterOrder);
  }

  private List<TranscriptCacheRecord>? ReadPages(TranscriptCacheToken token, int? offset, int count,
      bool layoutOnly, TranscriptSupportKey? supportKey, int afterOrder) {
    ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 97);
    var pages = new List<(string Id, int Order, int Start, int End, string Stamp, byte[] Data, int Decoded, byte[] Hash, bool Anchorable, int? LayoutOrder)>();
    bool tail = supportKey is null && offset is null;
    lock (gate) {
      if (supportKey is not null) {
        using var valid = Command(null, """
          SELECT 1 FROM sources WHERE session=$s AND entry=$e AND identity=$i AND generation=$g AND complete=1
          """, token.Source);
        valid.Parameters.AddWithValue("$g", token.Generation);
        if (valid.ExecuteScalar() is null) return null;
      }
      string position = layoutOnly ? """
        AND b.layout_order >= COALESCE(
          (SELECT layout_order FROM blocks WHERE session=$s AND entry=$e AND anchorable=1 AND start <= $offset ORDER BY start DESC, ordinal DESC LIMIT 1), 0)
        """ : """
        AND b.ordinal >= COALESCE(
          (SELECT ordinal FROM blocks WHERE session=$s AND entry=$e AND anchorable=1 AND start <= $offset ORDER BY start DESC, ordinal DESC LIMIT 1),
          (SELECT MIN(ordinal) FROM blocks WHERE session=$s AND entry=$e AND ($layoutOnly=0 OR anchorable=1)))
        """;
      if (offset is null) position = "";
      string from = supportKey is null ? "blocks b" : """
        support_index x INDEXED BY support_lookup CROSS JOIN blocks b
        """;
      string supportFilter = supportKey is null ? "" : """
        AND x.session=$s AND x.entry=$e AND x.block=b.block AND x.session=b.session AND x.entry=b.entry
        AND x.owner_entry=$owner AND x.message=$message AND x.entry_order=$entryOrder
        AND x.kind=$kind AND x.start=$supportStart AND x.end=$supportEnd AND x.digest=$digest AND x.ordinal > $after
        """;
      string order = layoutOnly ? "b.layout_order" : "b.ordinal";
      string direction = tail ? " DESC" : " ASC";
      order = supportKey is not null ? "x.ordinal ASC" : order + direction;
      using SqliteCommand query = Command(null, $"""
        SELECT b.block,b.ordinal,b.start,b.end,b.stamp,b.offset,b.length,b.decoded,b.hash,
          CASE WHEN b.length BETWEEN 1 AND $pageBytes AND length(p.data) <= $packBytes
              THEN substr(p.data,b.offset+1,b.length) END,p.id,b.anchorable,length(p.data),p.accessed,b.layout_order,{(supportKey is null ? "b.ordinal" : "x.ordinal")}
        FROM {from} JOIN sources s ON s.session=b.session AND s.entry=b.entry
        JOIN packs p ON p.id=b.pack
        WHERE b.session=$s AND b.entry=$e AND s.identity=$i AND s.generation=$generation AND s.complete=1
        {(layoutOnly ? "AND b.anchorable=1" : "")}
        {position}
        {supportFilter}
        ORDER BY {order} LIMIT $count
        """, token.Source);
      query.Parameters.AddWithValue("$generation", token.Generation);
      query.Parameters.AddWithValue("$offset", (object?)offset ?? DBNull.Value);
      query.Parameters.AddWithValue("$layoutOnly", layoutOnly ? 1 : 0);
      query.Parameters.AddWithValue("$count", count);
      query.Parameters.AddWithValue("$pageBytes", BrotliEncoder.GetMaxCompressedLength(MaxBody));
      query.Parameters.AddWithValue("$packBytes", MaxPack);
      if (supportKey is { } key) {
        query.Parameters.AddWithValue("$owner", key.Identity.EntryId.ToString("D"));
        query.Parameters.AddWithValue("$message", key.Identity.MessageId.ToString("D"));
        query.Parameters.AddWithValue("$entryOrder", key.Identity.EntryOrder);
        query.Parameters.AddWithValue("$kind", (int)key.Kind);
        query.Parameters.AddWithValue("$supportStart", key.Source.Start);
        query.Parameters.AddWithValue("$supportEnd", key.Source.End);
        query.Parameters.AddWithValue("$digest", key.Digest);
        query.Parameters.AddWithValue("$after", afterOrder);
      }
      long now = DateTime.UtcNow.Ticks;
      long refreshBefore = now - 10 * TimeSpan.TicksPerSecond;
      using SqliteDataReader reader = query.ExecuteReader();
      while (reader.Read()) {
        long start = reader.GetInt64(5), length = reader.GetInt64(6), decoded = reader.GetInt64(7);
        if (start is < 0 or > MaxPack || decoded is <= 0 or > MaxBody || reader[9] is not byte[] data
            || data.Length != length || start + length > reader.GetInt64(12) || reader[8] is not byte[] hash
            || reader.GetInt64(15) != reader.GetInt64(1)
            || (layoutOnly && (reader.IsDBNull(14) || reader.GetInt64(14) is < 0 or > int.MaxValue)))
          return null;
        pages.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
          reader.GetString(4), data, (int)decoded, hash, reader.GetInt32(11) != 0,
          reader.IsDBNull(14) ? null : reader.GetInt32(14)));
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
      result.Add(new(page.Id, page.Order, page.Start, page.End, page.Stamp, body, page.Anchorable, page.LayoutOrder));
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
    Execute(transaction, $"DELETE FROM list_layouts WHERE (session,entry) IN (SELECT session,entry FROM blocks WHERE pack IN ({victims}))", budgetValue: target);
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
