using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Compaction;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Metadata-only queries within one transaction, session and verified history revision.
internal sealed class TranscriptHistoryStorage(
    Database database, PrepassDetailsReader prepassDetails, SqliteTransaction transaction, Guid sessionId, long revision) {
  internal const string AnchorSql = """
    SELECT ordinal FROM execution_messages
    WHERE run_id = $run AND role = $kind AND message_id = $entry
        AND session_id = $session AND history_revision = $revision;
    """;
  internal const string LookaheadSql = """
    SELECT EXISTS (SELECT 1 FROM execution_messages
        WHERE session_id = $session AND history_revision = $revision AND ordinal < $first) AS has_before,
        EXISTS (SELECT 1 FROM execution_messages
        WHERE session_id = $session AND history_revision = $revision AND ordinal > $last) AS has_after;
    """;
  internal const string FirstUserOrdinalSql = """
    SELECT ordinal FROM execution_messages
    WHERE session_id = $session AND history_revision = $revision AND role = 0
    ORDER BY ordinal LIMIT 1;
    """;

  private const string MessageColumns = """
    ordinal, session_id, history_revision, run_id, role, message_id, request_id,
    first_chunk_index, end_chunk_index, created_at, call_id, tool_name, input_id
    """;

  // Select identities before joining metadata; never select body columns.
  internal static string WindowSql(bool ascending) => $$"""
    WITH window AS (
        SELECT {{MessageColumns}} FROM execution_messages
        WHERE session_id = $session AND history_revision = $revision
            AND ordinal {{(ascending ? ">=" : "<=")}} $boundary
        ORDER BY ordinal {{(ascending ? "ASC" : "DESC")}} LIMIT $limit
    )
    {{DescriptorSql(ascending)}}
    """;

  private static readonly string SelectedSql = $"""
    WITH window AS (
        SELECT {MessageColumns} FROM json_each($ordinals) keys
        CROSS JOIN execution_messages m ON m.ordinal = keys.value
        WHERE m.session_id = $session AND m.history_revision = $revision
    )
    {DescriptorSql(ascending: true)}
    """;

  private static string DescriptorSql(bool ascending) => $$"""
    SELECT m.ordinal, m.run_id, m.role, m.message_id, m.created_at,
        m.request_id, m.first_chunk_index, m.end_chunk_index,
        q.next_chunk_index, q.response_final, q.outcome AS request_outcome,
        r.stopping, r.outcome AS execution_outcome,
        m.call_id, CASE WHEN m.role = 3 THEN t.name ELSE m.tool_name END AS tool_name,
        t.started, CASE WHEN t.call_id IS NOT NULL THEN t.interrupted ELSE 0 END AS interrupted,
        t.outcome AS tool_outcome, t.started_at, t.ended_at,
        CASE WHEN t.call_id IS NOT NULL THEN t.background ELSE 0 END AS background,
        {{SameBatch("previous", "previous_tool", "m", "t")}} AS batched_with_previous,
        {{SameBatch("m", "t", "next", "next_tool")}} AS batched_with_next,
        CASE WHEN t.call_id IS NOT NULL THEN t.arguments_excerpt ELSE NULL END AS arguments_excerpt,
        c.reason AS compaction_reason, c.tokens_before, c.tokens_after,
        i.input_id AS question_input_id, sender_title.title AS sender_title,
        d.image_ids_json,
        CASE WHEN m.role <> 4 AND NOT EXISTS (SELECT 1 FROM execution_messages first
            WHERE first.session_id = m.session_id AND first.history_revision = m.history_revision
                AND first.run_id = m.run_id AND first.role <> 4 AND first.ordinal < m.ordinal)
            THEN COALESCE(r.llm_selection_json,
                (SELECT d.llm_selection_json FROM input_decisions d
                    WHERE d.session_id = r.session_id AND d.input_id = r.input_id)) END AS response_selection_json,
        CASE WHEN m.role <> 4 AND NOT EXISTS (SELECT 1 FROM execution_messages first
            WHERE first.session_id = m.session_id AND first.history_revision = m.history_revision
                AND first.run_id = m.run_id AND first.role <> 4 AND first.ordinal < m.ordinal)
            THEN r.created_at END AS response_started_at,
        CASE WHEN r.outcome = {{(int)ExecutionOutcome.Failed}} AND m.role <> 4 THEN NOT EXISTS (
            SELECT 1 FROM execution_messages later
            WHERE later.session_id = m.session_id AND later.history_revision = m.history_revision
                AND later.run_id = m.run_id AND later.role <> 4 AND later.ordinal > m.ordinal)
            ELSE 0 END AS ends_failed_run,
        CASE WHEN r.outcome = {{(int)ExecutionOutcome.Failed}} THEN coalesce(
            (SELECT substr(f.error, 1, 1024) FROM execution_requests f
                WHERE f.run_id = r.run_id AND f.outcome = {{(int)ExecutionOutcome.Failed}} ORDER BY f.request_index DESC LIMIT 1),
            substr(r.error, 1, 1024)) ELSE NULL END AS execution_error
    FROM window m
    JOIN execution_runs r ON r.run_id = m.run_id
    LEFT JOIN execution_requests q ON q.request_id = m.request_id
    LEFT JOIN execution_tools t ON t.request_id = m.request_id AND t.call_id = m.call_id
    LEFT JOIN execution_messages previous ON previous.ordinal = (
        SELECT neighbor.ordinal FROM execution_messages neighbor
        WHERE neighbor.session_id = $session AND neighbor.history_revision = $revision
            AND neighbor.ordinal < m.ordinal ORDER BY neighbor.ordinal DESC LIMIT 1)
    LEFT JOIN execution_tools previous_tool
        ON previous_tool.request_id = previous.request_id AND previous_tool.call_id = previous.call_id
    LEFT JOIN execution_messages next ON next.ordinal = (
        SELECT neighbor.ordinal FROM execution_messages neighbor
        WHERE neighbor.session_id = $session AND neighbor.history_revision = $revision
            AND neighbor.ordinal > m.ordinal ORDER BY neighbor.ordinal LIMIT 1)
    LEFT JOIN execution_tools next_tool ON next_tool.request_id = next.request_id AND next_tool.call_id = next.call_id
    LEFT JOIN session_compactions c ON c.compaction_id = m.message_id AND m.role = 4
    LEFT JOIN execution_inputs i ON m.role = 0 AND i.session_id = m.session_id AND i.input_id = m.input_id
        AND i.provenance = {{(int)InputProvenance.AgentQuestion}}
    LEFT JOIN session_prepass_title sender_title ON sender_title.session_id = i.sender_session_id
    LEFT JOIN input_decisions d ON m.role = 0 AND d.session_id = m.session_id AND d.input_id = m.input_id
    ORDER BY m.ordinal {{(ascending ? "ASC" : "DESC")}};
    """;

  // A call batch is visible before its next request exists. Extend its guide only to returns
  // claimed by that next request, never to calls emitted by the recipient itself.
  private static string SameBatch(string left, string leftTool, string right, string rightTool) => $$"""
      CASE
        -- Active reservations have transcript order before they are authorized to execute.
        WHEN {{left}}.role = 2 AND {{right}}.role = 2 THEN {{left}}.request_id = {{right}}.request_id
            AND (q.outcome IS NULL OR ({{leftTool}}.call_id IS NOT NULL AND {{rightTool}}.call_id IS NOT NULL))
        WHEN {{leftTool}}.call_id IS NULL OR {{rightTool}}.call_id IS NULL THEN 0
        WHEN {{left}}.role = 2 AND {{right}}.role = 3 THEN EXISTS (
            SELECT 1 FROM execution_tool_completions c
            JOIN execution_requests recipient ON recipient.request_id = c.claimed_request_id
            JOIN execution_requests origin ON origin.request_id = {{left}}.request_id
            WHERE c.completion_id = {{right}}.message_id AND recipient.run_id = origin.run_id
                AND recipient.request_index = origin.request_index + 1)
        WHEN {{left}}.role = 3 AND {{right}}.role = 3 THEN EXISTS (
            SELECT 1 FROM execution_tool_completions a JOIN execution_tool_completions b
                ON b.claimed_request_id = a.claimed_request_id
            WHERE a.completion_id = {{left}}.message_id AND b.completion_id = {{right}}.message_id)
        ELSE 0 END
      """;

  internal static TranscriptHistoryStorage Open(Database database, PrepassDetailsReader prepassDetails,
      SqliteTransaction transaction, Guid sessionId, long expectedRevision) {
    RequireRevision(database, transaction, sessionId, expectedRevision);
    return new(database, prepassDetails, transaction, sessionId, expectedRevision);
  }

  internal static void RequireRevision(Database database, SqliteTransaction transaction, Guid sessionId, long expectedRevision) {
    long revision = database.Scalar<long?>(transaction,
        "SELECT history_revision FROM sessions WHERE session_id = $session;", ("$session", sessionId))
        ?? throw new KeyNotFoundException("The session does not exist.");
    if (revision != expectedRevision)
      throw new HistoryRevisionConflictException(expectedRevision, revision);
  }

  internal long OrdinalOf(TranscriptEntryRef anchor) => database.Scalar<long?>(transaction, AnchorSql,
      ("$session", sessionId), ("$revision", revision),
      ("$run", anchor.ExecutionId), ("$kind", (int)anchor.Kind), ("$entry", anchor.EntryId))
      ?? throw new KeyNotFoundException("The entry does not belong to this session history.");

  internal List<TranscriptHistoryRow> Latest(int count) => Window(long.MaxValue, ascending: false, count);

  internal List<TranscriptHistoryRow> Before(long anchor, int count) => Window(anchor - 1, ascending: false, count);

  internal List<TranscriptHistoryRow> After(long anchor, int count) => StartingAt(anchor + 1, count);

  internal List<TranscriptHistoryRow> StartingAt(long anchor, int count) => Window(anchor, ascending: true, count);

  internal (bool Before, bool After) Neighbors(long first, long last) =>
      database.QuerySingleOrDefault(transaction, LookaheadSql, row => (row.Bool("has_before"), row.Bool("has_after")),
          ("$session", sessionId), ("$revision", revision), ("$first", first), ("$last", last));

  // Boundary summaries are fetched together for this bounded window. The initial boundary belongs to
  // the current revision's first user entry; each compaction marker carries its own boundary.
  internal Dictionary<long, IReadOnlyList<PrepassSummary>> BoundaryPrepassSummaries(
      List<TranscriptHistoryRow> rows) {
    List<(Guid Boundary, long Ordinal)> anchors = [.. rows
        .Where(row => row.Descriptor.Entry.Kind == TranscriptEntryKind.Compaction)
        .Select(row => (row.Descriptor.Entry.EntryId, row.Ordinal))];
    if (rows.Any(row => row.Descriptor.Entry.Kind == TranscriptEntryKind.User)
        && database.Scalar<long?>(transaction, FirstUserOrdinalSql,
            ("$session", sessionId), ("$revision", revision)) is { } firstUserOrdinal
        && rows.Exists(row => row.Ordinal == firstUserOrdinal))
      anchors.Add((Guid.Empty, firstUserOrdinal));
    if (anchors.Count == 0)
      return [];

    IReadOnlyList<PrepassSummary> summaries = prepassDetails.ReadSummaries(transaction, sessionId,
        anchors.Select(anchor => anchor.Boundary).ToArray());
    var byBoundary = summaries.ToLookup(summary => summary.BoundaryId);
    Dictionary<long, IReadOnlyList<PrepassSummary>> anchored = [];
    foreach (var (boundary, ordinal) in anchors) {
      PrepassSummary[] owned = [.. byBoundary[boundary]];
      if (owned.Length > 0)
        anchored[ordinal] = Array.AsReadOnly(owned);
    }
    return anchored;
  }

  internal List<TranscriptHistoryRow> Selected(IReadOnlyList<long> ordinals) => ReadRows(SelectedSql,
      ("$session", sessionId), ("$revision", revision),
      ("$ordinals", System.Text.Json.JsonSerializer.Serialize(ordinals)));

  private List<TranscriptHistoryRow> Window(long boundary, bool ascending, int count) => ReadRows(WindowSql(ascending),
      ("$session", sessionId), ("$revision", revision), ("$boundary", boundary), ("$limit", count));

  private List<TranscriptHistoryRow> ReadRows(string sql, params (string Name, object? Value)[] parameters) {
    var imageIds = new Dictionary<long, IReadOnlyList<Guid>>();
    List<TranscriptHistoryRow> rows = database.Query(transaction, sql, reader => {
      TranscriptHistoryRow row = ReadRow(reader);
      if (UserImageIds.Read(reader.NullableString("image_ids_json")) is { Count: > 0 } ids)
        imageIds.Add(row.Ordinal, ids);
      return row;
    }, parameters);
    if (imageIds.Count == 0)
      return rows;
    for (int index = 0; index < rows.Count; index++) {
      TranscriptHistoryRow row = rows[index];
      if (!imageIds.TryGetValue(row.Ordinal, out IReadOnlyList<Guid>? ids))
        continue;
      UserImage[] metadata = ids.Select(id => UserImageStorage.Find(database, transaction, sessionId, id)
          ?? throw new InvalidDataException("A stored user image is missing.")).ToArray();
      rows[index] = row with { Descriptor = row.Descriptor with { Images = Array.AsReadOnly(metadata) } };
    }
    return rows;
  }

  private TranscriptHistoryRow ReadRow(SqliteDataReader reader) {
    var reference = new TranscriptEntryRef(reader.Guid("run_id"), reader.Guid("message_id"),
        (TranscriptEntryKind)reader.Int("role"), revision);
    bool isTool = reference.Kind is TranscriptEntryKind.Tool or TranscriptEntryKind.ToolCompletion;
    bool isCompaction = reference.Kind == TranscriptEntryKind.Compaction;
    TranscriptTextFacts? text = isTool || isCompaction ? null : ReadTextFacts(reader, reference);
    TranscriptToolFacts? tool = isTool ? ReadToolFacts(reader) : null;
    TranscriptCompactionFacts? compaction = isCompaction ? new(
        (CompactionReason)reader.Int("compaction_reason"), reader.Long("tokens_before"), reader.Long("tokens_after")) : null;
    LlmSelection? selection = ReadResponseSelection(reader.NullableString("response_selection_json"));
    ResponseHeaderInfo? response = selection is null ? null : new ResponseHeaderInfo(selection.ModelId,
        PrepassDetailsReader.ReadReasoningEffort(selection), reader.NullableTimestamp("response_started_at"));
    TranscriptAgentQuestionFacts? agentQuestion = reader.NullableGuid("question_input_id") is null ? null :
        new(reader.NullableString("sender_title"));
    string? error = reader.NullableString("execution_error");
    var descriptor = new TranscriptEntryDescriptor(reference, reader.NullableTimestamp("created_at"), text, tool,
        compaction, response, AgentQuestion: agentQuestion, ExecutionError: reader.Bool("ends_failed_run") ? error : null);
    return new(reader.Long("ordinal"), descriptor, (ExecutionOutcome?)reader.NullableInt("execution_outcome"), error);
  }

  private static LlmSelection? ReadResponseSelection(string? json) {
    try {
      return LlmSelectionJson.Read(json);
    } catch (System.Text.Json.JsonException failure) {
      throw new InvalidDataException("A stored response model selection is invalid.", failure);
    }
  }

  internal static TranscriptTextFacts ReadTextFacts(SqliteDataReader reader, TranscriptEntryRef entry) {
    bool isUser = entry.Kind == TranscriptEntryKind.User;
    var message = new MessageRef(entry.ExecutionId, entry.EntryId,
        isUser ? MessageRole.User : MessageRole.Assistant, entry.HistoryRevision);
    if (isUser)
      return new(new(message, 0, 0), new(message, 1, 0), IsClosed: true, FinalOutputCommitted: false);

    long firstChunk = reader.Long("first_chunk_index");
    long nextChunk = reader.Long("next_chunk_index");
    long? savedEndChunk = reader.NullableLong("end_chunk_index");
    long endChunk = savedEndChunk ?? nextChunk;
    bool final = reader.Bool("response_final") && endChunk == nextChunk;
    bool closed = savedEndChunk is not null || final || reader.NullableInt("request_outcome") is not null
        || reader.Bool("stopping") || reader.NullableInt("execution_outcome") is not null;
    return new(new(message, firstChunk, 0), new(message, endChunk, 0), closed, final);
  }

  private static TranscriptToolFacts ReadToolFacts(SqliteDataReader reader) {
    bool authorized = reader.NullableInt("started") is not null;
    bool started = authorized && reader.Bool("started");
    bool executionSettled = reader.NullableInt("execution_outcome") is not null;
    bool executionStopping = reader.Bool("stopping");
    bool requestSettled = reader.NullableInt("request_outcome") is not null;
    ExecutionOutcome? outcome = (ExecutionOutcome?)reader.NullableInt("tool_outcome");
    bool closed = outcome is not null || executionSettled || (!started && executionStopping)
        || (!authorized && requestSettled);
    return new(reader.Guid("request_id"), reader.String("call_id"), reader.NullableString("tool_name"), started,
        reader.Bool("interrupted"), outcome, closed, reader.NullableTimestamp("started_at"), reader.NullableTimestamp("ended_at"),
        reader.Bool("background"), reader.Bool("batched_with_previous"), reader.Bool("batched_with_next"),
        reader.NullableString("arguments_excerpt"));
  }
}

internal sealed record TranscriptHistoryRow(
    long Ordinal, TranscriptEntryDescriptor Descriptor, ExecutionOutcome? Settlement, string? Error);
