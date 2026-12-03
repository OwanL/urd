using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Source-byte weights deliberately avoid parsing, width-dependent geometry and body reads.
// Each entry costs 256 units; text adds its exact UTF-8 byte count. Tools stay compact,
// independent of argument/result size. Streaming adds bytes only to the active tail.
internal sealed class TranscriptPositionReader(Database database, TranscriptHistoryReader history) {
  private readonly FoldedTranscriptPositionReader folded = new(database, history);

  internal const string LocateSql = """
    SELECT p.rank, p.weight, p.prefix_weight, m.run_id, m.message_id, p.kind
    FROM transcript_positions p JOIN execution_messages m ON m.ordinal = p.entry_ordinal
    WHERE p.session_id = $session AND p.history_revision = $revision AND p.prefix_weight <= $offset
    ORDER BY p.prefix_weight DESC LIMIT 1;
    """;
  internal const string AnchorSql = """
    SELECT p.rank, p.weight, p.prefix_weight, m.run_id, m.message_id, p.kind
    FROM execution_messages m JOIN transcript_positions p ON p.entry_ordinal = m.ordinal
    WHERE m.run_id = $run AND m.role = $kind AND m.message_id = $entry
        AND m.session_id = $session AND m.history_revision = $revision;
    """;
  internal const string PositionedTextSql = """
    SELECT p.rank, p.weight, p.prefix_weight, m.run_id, m.message_id, p.kind,
        m.first_chunk_index, m.end_chunk_index, q.next_chunk_index, q.response_final,
        q.outcome AS request_outcome, r.stopping, r.outcome AS execution_outcome
    FROM execution_messages m
    JOIN transcript_positions p ON p.entry_ordinal = m.ordinal AND p.session_id = m.session_id
        AND p.history_revision = m.history_revision AND p.kind = m.role
    JOIN execution_runs r ON r.run_id = m.run_id
    JOIN execution_requests q ON q.request_id = m.request_id
    WHERE m.run_id = $run AND m.role = $kind AND m.message_id = $entry
        AND m.session_id = $session AND m.history_revision = $revision;
    """;
  internal static readonly string PromptsSql = $"""
    SELECT p.rank, p.weight, p.prefix_weight, m.run_id, m.message_id, p.kind
    FROM transcript_positions p JOIN execution_messages m ON m.ordinal = p.entry_ordinal
    WHERE p.session_id = $session AND p.history_revision = $revision AND p.kind = {(int)TranscriptEntryKind.User}
        AND p.rank > $after AND NOT EXISTS (SELECT 1 FROM execution_inputs i
            WHERE i.session_id = m.session_id AND i.input_id = m.input_id
                AND i.provenance = {(int)InputProvenance.AgentQuestion})
    ORDER BY p.rank LIMIT $limit;
    """;
  internal const string WindowSql = """
    SELECT p.rank, p.weight, p.prefix_weight, m.run_id, m.message_id, p.kind
    FROM transcript_positions p JOIN execution_messages m ON m.ordinal = p.entry_ordinal
    WHERE p.session_id = $session AND p.history_revision = $revision AND p.rank >= $first
    ORDER BY p.rank LIMIT 60;
    """;

  // Position state changes on appends as well as history replacement. The expected history
  // revision fences identity; positionVersion reports which same-revision state was read.
  internal TranscriptPositionState Summary(Guid sessionId, long expectedHistoryRevision) {
    Validate(sessionId, expectedHistoryRevision);
    return database.Read(transaction => State(transaction, sessionId, expectedHistoryRevision));
  }

  // Offset is a nonnegative abstract weight offset. Stale totals/end offsets clamp to
  // the current tail. Fraction resolution and lookup share a snapshot so concurrent appends
  // cannot change the target halfway through a normalized seek.
  internal TranscriptPositionWindow Locate(Guid sessionId, long expectedHistoryRevision, long weightOffset) {
    Validate(sessionId, expectedHistoryRevision);
    ArgumentOutOfRangeException.ThrowIfNegative(weightOffset);
    return database.Read(transaction => {
      TranscriptPositionState state = State(transaction, sessionId, expectedHistoryRevision);
      return Locate(transaction, state, weightOffset);
    });
  }

  internal TranscriptPositionWindow LocateFraction(Guid sessionId, long expectedHistoryRevision, double fraction,
      IReadOnlySet<Guid>? openWork = null) {
    Validate(sessionId, expectedHistoryRevision);
    if (!double.IsFinite(fraction) || fraction is < 0 or > 1)
      throw new ArgumentOutOfRangeException(nameof(fraction));
    return database.Read(transaction => {
      TranscriptPositionState state = State(transaction, sessionId, expectedHistoryRevision);
      long? workVersion = openWork is null ? null : folded.Version(transaction, state);
      if (workVersion is > 0 && openWork is not null)
        return folded.Read(transaction, state, workVersion.Value, openWork, fraction);

      long offset = 0;
      if (state.EntryCount != 0 && fraction > 0) {
        if (fraction >= 1)
          offset = state.TotalWeight - 1;
        else
          offset = (long)Math.Floor(fraction * state.TotalWeight);
      }
      return Locate(transaction, state, offset) with { WorkVersion = workVersion };
    });
  }

  internal TranscriptPromptPage Prompts(Guid sessionId, long expectedHistoryRevision,
      long? afterRank = null, int limit = 60) {
    Validate(sessionId, expectedHistoryRevision);
    if (afterRank is < 0)
      throw new ArgumentOutOfRangeException(nameof(afterRank));
    if (limit is < 1 or > 60)
      throw new ArgumentOutOfRangeException(nameof(limit));
    return database.Read<TranscriptPromptPage>(transaction => {
      TranscriptPositionState state = State(transaction, sessionId, expectedHistoryRevision);
      using SqliteCommand command = database.Command(transaction, PromptsSql,
          ("$session", sessionId), ("$revision", state.HistoryRevision), ("$after", afterRank ?? -1),
          ("$limit", limit + 1));
      using SqliteDataReader reader = command.ExecuteReader();
      var prompts = new List<TranscriptPosition>(limit);
      while (prompts.Count < limit && reader.Read())
        prompts.Add(Position(reader, state.HistoryRevision));
      long? next = reader.Read() ? prompts[^1].Rank : null;
      return new(state, prompts, next);
    });
  }

  // Exact identity resolution, state, weights and descriptors share one read snapshot.
  internal TranscriptPositionWindow LocateEntry(Guid sessionId, long expectedHistoryRevision,
      TranscriptEntryRef entry, IReadOnlySet<Guid>? openWork = null) {
    Validate(sessionId, expectedHistoryRevision);
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.ExecutionId == Guid.Empty || entry.EntryId == Guid.Empty || !Enum.IsDefined(entry.Kind)
        || entry.HistoryRevision != expectedHistoryRevision)
      throw new ArgumentException("Transcript positioning requires an exact entry in the expected revision.", nameof(entry));
    return LocateEntry(sessionId, expectedHistoryRevision, entry,
        "The entry does not belong to this session history.", openWork);
  }

  // For formatting, read only the requested text extent and its authoritative byte weight.
  // Both must come from the same snapshot: an active text entry can grow during execution.
  internal TranscriptPositionedText ReadText(Guid sessionId, TranscriptEntryRef entry) {
    ArgumentNullException.ThrowIfNull(entry);
    Validate(sessionId, entry.HistoryRevision);
    if (entry.ExecutionId == Guid.Empty || entry.EntryId == Guid.Empty
        || entry.Kind is not (TranscriptEntryKind.User or TranscriptEntryKind.Text))
      throw new ArgumentException("Transcript text requires an exact text entry.", nameof(entry));
    return database.Read(transaction => {
      TranscriptHistoryStorage.RequireRevision(database, transaction, sessionId, entry.HistoryRevision);
      return database.QuerySingleOrDefault(transaction, PositionedTextSql,
          row => new TranscriptPositionedText(Position(row, entry.HistoryRevision),
              TranscriptHistoryStorage.ReadTextFacts(row, entry)),
          ("$run", entry.ExecutionId), ("$kind", (int)entry.Kind), ("$entry", entry.EntryId),
          ("$session", sessionId), ("$revision", entry.HistoryRevision))
          ?? throw new KeyNotFoundException("The entry has no authoritative transcript position.");
    });
  }

  // Prompt activation remains deliberately user-only; general positioning shares its exact resolver.
  internal TranscriptPositionWindow ActivatePrompt(Guid sessionId, long expectedHistoryRevision,
      TranscriptEntryRef prompt) {
    Validate(sessionId, expectedHistoryRevision);
    ArgumentNullException.ThrowIfNull(prompt);
    if (prompt.Kind != TranscriptEntryKind.User || prompt.ExecutionId == Guid.Empty || prompt.EntryId == Guid.Empty
        || prompt.HistoryRevision != expectedHistoryRevision)
      throw new ArgumentException("Prompt activation requires an exact user entry in the expected revision.", nameof(prompt));
    return LocateEntry(sessionId, expectedHistoryRevision, prompt, "The prompt does not belong to this session history.");
  }

  private TranscriptPositionWindow LocateEntry(Guid sessionId, long expectedHistoryRevision,
      TranscriptEntryRef entry, string missingEntryMessage, IReadOnlySet<Guid>? openWork = null) => database.Read(transaction => {
    TranscriptPositionState state = State(transaction, sessionId, expectedHistoryRevision);
    TranscriptPosition target = database.QuerySingleOrDefault(transaction, AnchorSql,
        row => Position(row, state.HistoryRevision),
        ("$run", entry.ExecutionId), ("$kind", (int)entry.Kind), ("$entry", entry.EntryId),
        ("$session", sessionId), ("$revision", state.HistoryRevision))
        ?? throw new KeyNotFoundException(missingEntryMessage);
    long? workVersion = openWork is null ? null : folded.Version(transaction, state);
    return workVersion is > 0 && openWork is not null
        ? folded.Read(transaction, state, workVersion.Value, openWork, fraction: 0, exact: target)
        : Around(transaction, state, target) with { WorkVersion = workVersion };
  });

  private TranscriptPositionWindow Locate(SqliteTransaction transaction, TranscriptPositionState state, long weightOffset) {
    if (state.EntryCount == 0)
      return new(state, null, [], false, false, []);
    using SqliteCommand command = database.Command(transaction, LocateSql,
        ("$session", state.SessionId), ("$revision", state.HistoryRevision),
        ("$offset", Math.Min(weightOffset, state.TotalWeight - 1)));
    TranscriptPosition target;
    using (SqliteDataReader reader = command.ExecuteReader()) {
      reader.Read();
      target = Position(reader, state.HistoryRevision);
    }
    return Around(transaction, state, target);
  }

  private TranscriptPositionWindow Around(SqliteTransaction transaction, TranscriptPositionState state,
      TranscriptPosition target) {
    TranscriptHistoryPage page = history.Read(transaction, state.SessionId,
        new(TranscriptHistoryMode.Around, state.HistoryRevision, target.Entry));
    long first = Math.Max(0, Math.Min(target.Rank - 29, state.EntryCount - 60));
    using SqliteCommand command = database.Command(transaction, WindowSql,
        ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$first", first));
    using SqliteDataReader reader = command.ExecuteReader();
    var entries = new List<TranscriptPositionedEntry>(page.Entries.Count);
    foreach (TranscriptEntryDescriptor descriptor in page.Entries) {
      reader.Read();
      TranscriptPosition position = Position(reader, state.HistoryRevision);
      if (position.Entry != descriptor.Entry)
        throw new InvalidOperationException("Transcript positions do not match history order.");
      entries.Add(new(descriptor, position));
    }
    return new(state, target, entries, page.HasBefore, page.HasAfter, page.Settlements);
  }

  internal TranscriptPositionState State(SqliteTransaction transaction, Guid session, long expectedRevision) {
    TranscriptPositionState state = database.QuerySingleOrDefault(transaction, """
      SELECT s.history_revision, s.position_version,
          COALESCE(t.entry_count, 0) AS entry_count, COALESCE(t.total_weight, 0) AS total_weight
      FROM sessions s LEFT JOIN transcript_position_totals t
          ON t.session_id = s.session_id AND t.history_revision = s.history_revision
      WHERE s.session_id = $session;
      """, row => new TranscriptPositionState(session, row.Long("history_revision"), row.Long("position_version"),
          row.Long("entry_count"), row.Long("total_weight")), ("$session", session))
          ?? throw new KeyNotFoundException("The session does not exist.");
    if (state.HistoryRevision != expectedRevision)
      throw new HistoryRevisionConflictException(expectedRevision, state.HistoryRevision);
    return state;
  }

  internal static TranscriptPosition Position(SqliteDataReader reader, long revision) => new(
      new(reader.Guid("run_id"), reader.Guid("message_id"), (TranscriptEntryKind)reader.Int("kind"), revision),
      reader.Long("rank"), reader.Long("weight"), reader.Long("prefix_weight"));

  private static void Validate(Guid sessionId, long expectedRevision) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("A session identity is required.", nameof(sessionId));
    ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
  }
}
