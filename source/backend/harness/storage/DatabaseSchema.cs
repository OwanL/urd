using Microsoft.Data.Sqlite;

namespace Urd.Core.Storage;

// Creates or upgrades the durable schema before storage is opened to callers.
public static class DatabaseSchema {
  public const int CurrentVersion = 81;
  private const int SchemaVersion = CurrentVersion;

  private const string RunWorkingTimeColumn = "working_ms INTEGER CHECK (working_ms >= 0)";

  private const string ProviderConnectionColumns = """
      connection_id TEXT PRIMARY KEY NOT NULL,
      name TEXT NOT NULL,
      route INTEGER NOT NULL CHECK (route IN (0, 1, 2, 3, 4)),
      api INTEGER NOT NULL CHECK (api IN (0, 1)),
      endpoint TEXT NOT NULL,
      authentication INTEGER NOT NULL CHECK (authentication IN (0, 1, 2)),
      generation INTEGER NOT NULL CHECK (generation >= 0),
      credential_version INTEGER NOT NULL CHECK (credential_version >= 0),
      registration_json TEXT,
      credentials_json TEXT,
      disconnecting INTEGER NOT NULL CHECK (disconnecting IN (0, 1)),
      catalog_json TEXT,
      credentials_protected BLOB,
      CHECK (route <> 4 OR (authentication = 2 AND api = 1
          AND endpoint = 'https://opencode.ai/inference/go/openai/v1/')),
      CHECK (route <> 2 OR authentication IN (0, 1))
      """;

  // Keep the large payloads at the end of execution_tools, including on upgrades.
  private const string BackgroundCallsSchema = """
      ALTER TABLE sessions ADD COLUMN last_background_number INTEGER NOT NULL DEFAULT 0 CHECK (last_background_number >= 0);
      CREATE TABLE execution_background_calls (
          request_id TEXT NOT NULL,
          call_id TEXT NOT NULL,
          background_number INTEGER NOT NULL CHECK (background_number > 0),
          PRIMARY KEY (request_id, call_id),
          FOREIGN KEY (request_id, call_id) REFERENCES execution_tools(request_id, call_id) ON DELETE CASCADE
      ) STRICT, WITHOUT ROWID;
      """;

  // Only newly saved slow results have a header. Never rewrite previously sent model history.
  private const string ToolResultHeadersTable = """
      CREATE TABLE execution_tool_result_headers (
          request_id TEXT NOT NULL,
          call_id TEXT NOT NULL,
          header TEXT NOT NULL CHECK (length(header) > 0),
          PRIMARY KEY (request_id, call_id),
          FOREIGN KEY (request_id, call_id) REFERENCES execution_tools(request_id, call_id) ON DELETE CASCADE
      ) STRICT, WITHOUT ROWID;
      """;

  // Reconstruct legacy starts in dispatch order, independent of completion order and wall-clock changes.
  private const string BackfillBackgroundNumbers = """
      INSERT INTO execution_background_calls (request_id, call_id, background_number)
      SELECT t.request_id, t.call_id, row_number() OVER (
          PARTITION BY r.session_id ORDER BY r.ordinal, q.request_index, t.call_index)
      FROM execution_tools t JOIN execution_requests q ON q.request_id = t.request_id
      JOIN execution_runs r ON r.run_id = t.run_id
      WHERE t.background = 1 AND t.started = 1;
      UPDATE sessions SET last_background_number = counts.last_number FROM (
          SELECT r.session_id, max(b.background_number) AS last_number
          FROM execution_background_calls b JOIN execution_requests q ON q.request_id = b.request_id
          JOIN execution_runs r ON r.run_id = q.run_id GROUP BY r.session_id
      ) counts WHERE sessions.session_id = counts.session_id;
      """;

  private const string SessionPreparationsSchema = """
      CREATE TABLE session_preparations (
          session_id TEXT PRIMARY KEY NOT NULL,
          fingerprint BLOB CHECK (fingerprint IS NULL OR length(fingerprint) = 32)
      ) STRICT;
      -- A closed preparation retains its identity, not its settings or their fingerprint.
      CREATE TRIGGER session_preparation_closed AFTER DELETE ON sessions
      BEGIN UPDATE session_preparations SET fingerprint = NULL WHERE session_id = OLD.session_id; END;
      CREATE TRIGGER session_preparation_id_reserved BEFORE INSERT ON sessions
      WHEN EXISTS (SELECT 1 FROM session_preparations WHERE session_id = NEW.session_id)
      BEGIN SELECT RAISE(ABORT, 'session ID reserved by preparation'); END;
      """;

  private const string SessionPrepassTitleTable = """
      CREATE TABLE session_prepass_title (
          session_id TEXT NOT NULL PRIMARY KEY REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT REFERENCES execution_runs(run_id),
          title TEXT,
          CHECK (run_id IS NOT NULL OR title IS NOT NULL)
      ) STRICT;
      """;

  private const string SessionPrepassTitleIndex = """
      -- Final titles are unique addressable keys; the suffixing publish relies on this backstop.
      CREATE UNIQUE INDEX one_final_title ON session_prepass_title(title) WHERE title IS NOT NULL;
      """;

  private const string WorkingTimeBucketsTable = """
      CREATE TABLE session_working_time_buckets (
          session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          buckets_json TEXT NOT NULL
      ) STRICT;
      """;

  private const string AuxiliaryPreviewCheckpointTable = """
      CREATE TABLE auxiliary_preview_checkpoints (
          request_id TEXT PRIMARY KEY NOT NULL REFERENCES auxiliary_requests(request_id) ON DELETE CASCADE,
          boundary_id TEXT NOT NULL,
          category TEXT NOT NULL,
          output_text TEXT NOT NULL,
          reasoning_text TEXT NOT NULL,
          output_truncated INTEGER NOT NULL CHECK (output_truncated IN (0, 1)),
          reasoning_truncated INTEGER NOT NULL CHECK (reasoning_truncated IN (0, 1))
      ) STRICT;
      """;

  private const string ProviderPauseTable = """
      CREATE TABLE execution_pauses (
          pause_id TEXT PRIMARY KEY NOT NULL,
          primary_session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id) ON DELETE CASCADE,
          reason INTEGER NOT NULL CHECK (reason IN (1, 2)),
          provider_id TEXT NOT NULL,
          provider_name TEXT NOT NULL,
          purpose TEXT NOT NULL
      ) STRICT;
      """;

  private const string ExecutionPauseTable = """
      CREATE TABLE execution_pauses (
          pause_id TEXT PRIMARY KEY NOT NULL,
          primary_session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id) ON DELETE CASCADE,
          reason INTEGER NOT NULL CHECK (reason IN (1, 2, 3)),
          provider_id TEXT,
          provider_name TEXT,
          purpose TEXT NOT NULL,
          CHECK ((reason = 3 AND provider_id IS NULL AND provider_name IS NULL)
              OR (reason <> 3 AND provider_id IS NOT NULL AND provider_name IS NOT NULL))
      ) STRICT;
      """;

  private const string PauseIndexes = """
      CREATE INDEX execution_pauses_primary ON execution_pauses(primary_session_id);
      CREATE INDEX execution_pauses_run ON execution_pauses(run_id);
      """;

  private const string ResumeReceiptSchema = """
      CREATE TABLE execution_resume_receipts (
          operation_id TEXT PRIMARY KEY NOT NULL,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id) ON DELETE CASCADE,
          history_revision INTEGER NOT NULL,
          llm_selection_json TEXT NOT NULL
      ) STRICT;
      CREATE INDEX execution_resume_receipts_run ON execution_resume_receipts(run_id);
      CREATE TRIGGER execution_run_id_not_reserved BEFORE INSERT ON execution_runs
      WHEN EXISTS (SELECT 1 FROM execution_resume_receipts WHERE operation_id = NEW.run_id)
      BEGIN SELECT RAISE(ABORT, 'execution ID reserved by resume receipt'); END;
      CREATE TRIGGER resume_operation_id_not_reserved BEFORE INSERT ON execution_resume_receipts
      WHEN EXISTS (SELECT 1 FROM execution_runs WHERE run_id = NEW.operation_id)
      BEGIN SELECT RAISE(ABORT, 'resume operation ID reserved by execution'); END;
      """;

  private const string ResumeReceiptInterruptColumn =
      "ALTER TABLE execution_resume_receipts ADD COLUMN expected_interrupt_id TEXT;";

  private const string PauseResumeOperationColumn = """
      ALTER TABLE execution_pauses ADD COLUMN resume_operation_id TEXT
          REFERENCES execution_resume_receipts(operation_id) ON DELETE SET NULL;
      """;

  private const string PauseStreamTimeoutColumn = """
      ALTER TABLE execution_pauses ADD COLUMN stream_timeout INTEGER
          CHECK (stream_timeout IS NULL OR (reason = 1 AND stream_timeout IN (1, 2)));
      """;

  private const string PauseResumeOperationIndex = """
      CREATE INDEX execution_pauses_resume_operation ON execution_pauses(resume_operation_id) WHERE resume_operation_id IS NOT NULL;
      """;

  private const string SnoozedSessionsIndex = """
      CREATE INDEX sessions_snoozed_until ON sessions(snoozed_until_ms) WHERE snoozed_until_ms IS NOT NULL;
      """;

  private const string ProfileKeyBindingTable = """
      CREATE TABLE profile_key_binding (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
          profile_id TEXT NOT NULL CHECK (length(profile_id) = 36),
          slot_id TEXT NOT NULL CHECK (length(trim(slot_id)) > 0),
          fingerprint BLOB NOT NULL CHECK (length(fingerprint) = 32),
          cookies_protected INTEGER NOT NULL DEFAULT 0 CHECK (cookies_protected IN (0, 1))
      ) STRICT;
      """;

  private const string ProfileKeyBackendColumn = """
      ALTER TABLE profile_key_binding ADD COLUMN backend TEXT NOT NULL DEFAULT 'native'
          CHECK (backend IN ('native', 'systemd-credential-v1'));
      """;

  private const string BrowserLoginsTable = """
      CREATE TABLE browser_logins (
          origin_hash BLOB PRIMARY KEY NOT NULL CHECK (length(origin_hash) = 32),
          credentials_protected BLOB NOT NULL CHECK (length(credentials_protected) BETWEEN 1 AND 16384)
      ) STRICT, WITHOUT ROWID;
      """;

  private const string BrowserSitesTable = """
      CREATE TABLE browser_sites (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
          sites_protected BLOB NOT NULL CHECK (length(sites_protected) BETWEEN 1 AND 131072)
      ) STRICT;
      """;

  private const string McpServersTable = """
      CREATE TABLE mcp_servers (
          server_id TEXT PRIMARY KEY NOT NULL,
          name TEXT NOT NULL,
          url TEXT NOT NULL,
          authentication TEXT NOT NULL CHECK (authentication IN ('automatic', 'bearerToken', 'customHeader')),
          header_name TEXT,
          credential TEXT,
          oauth_tokens TEXT,
          tools_json TEXT NOT NULL,
          CHECK (
              (authentication = 'automatic' AND header_name IS NULL AND credential IS NULL)
              OR (authentication = 'bearerToken' AND header_name IS NULL AND credential IS NOT NULL)
              OR (authentication = 'customHeader' AND header_name IS NOT NULL
                  AND length(trim(header_name)) > 0 AND credential IS NOT NULL)
          )
      ) STRICT;
      """;

  private const string UserImagesTable = """
      CREATE TABLE user_images (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          image_id TEXT NOT NULL,
          source_hash TEXT NOT NULL,
          file_hash TEXT NOT NULL,
          media_type TEXT NOT NULL CHECK (media_type IN ('image/png', 'image/jpeg', 'image/webp')),
          byte_length INTEGER NOT NULL CHECK (byte_length > 0),
          width INTEGER NOT NULL CHECK (width > 0),
          height INTEGER NOT NULL CHECK (height > 0),
          PRIMARY KEY (session_id, image_id)
      ) STRICT;
      CREATE INDEX user_images_file ON user_images(file_hash);
      """;

  private const string MarkdownImagesTable = """
      CREATE TABLE markdown_images (
          message_ordinal INTEGER NOT NULL REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
          image_key TEXT NOT NULL,
          file_hash TEXT NOT NULL,
          media_type TEXT NOT NULL CHECK (media_type IN ('image/png', 'image/jpeg', 'image/webp', 'image/gif')),
          byte_length INTEGER NOT NULL CHECK (byte_length > 0),
          width INTEGER CHECK (width > 0),
          height INTEGER CHECK (height > 0),
          PRIMARY KEY (message_ordinal, image_key)
      ) STRICT;
      """;

  private const string MarkdownImagesIndex = "CREATE INDEX markdown_images_file ON markdown_images(file_hash);";

  private const string ClosedSessionDailyCountsTable = """
      CREATE TABLE closed_session_daily_counts (
          day TEXT PRIMARY KEY,
          count INTEGER NOT NULL CHECK (count >= 0)
      ) STRICT;
      """;

  private const string ClosedUsageSchema = """
      CREATE TABLE closed_session_usage (
          session_id TEXT PRIMARY KEY NOT NULL,
          first_started_at TEXT NOT NULL,
          last_started_at TEXT NOT NULL,
          last_finished_at TEXT,
          cost_nano_usd INTEGER NOT NULL CHECK (cost_nano_usd >= 0),
          requests INTEGER NOT NULL CHECK (requests > 0),
          estimated_requests INTEGER NOT NULL,
          unknown_requests INTEGER NOT NULL,
          errors INTEGER NOT NULL,
          input_tokens INTEGER,
          output_tokens INTEGER,
          reasoning_tokens INTEGER,
          total_tokens INTEGER
      ) STRICT;
      -- Global totals retain start-time attribution, but not request or session identities.
      CREATE TABLE closed_usage_totals (
          started_at TEXT NOT NULL,
          provider TEXT NOT NULL,
          model TEXT NOT NULL,
          purpose TEXT NOT NULL,
          cost_nano_usd INTEGER NOT NULL CHECK (cost_nano_usd >= 0),
          requests INTEGER NOT NULL CHECK (requests > 0),
          estimated_requests INTEGER NOT NULL,
          unknown_requests INTEGER NOT NULL,
          PRIMARY KEY (started_at, provider, model, purpose)
      ) STRICT, WITHOUT ROWID;
      CREATE VIEW open_usage_totals AS
      SELECT session_id, started_at, provider, model, purpose, COALESCE(cost_nano_usd, 0) AS cost_nano_usd,
          1 AS requests, is_estimate AS estimated_requests,
          CASE WHEN cost_nano_usd IS NULL OR problem IS NOT NULL THEN 1 ELSE 0 END AS unknown_requests,
          CASE WHEN finished_at IS NULL THEN 1 ELSE 0 END AS active_requests
      FROM usage_requests;
      CREATE VIEW global_usage_totals AS
      SELECT started_at, provider, model, purpose, cost_nano_usd, requests, estimated_requests, unknown_requests,
          active_requests FROM open_usage_totals
      UNION ALL
      SELECT started_at, provider, model, purpose, cost_nano_usd, requests, estimated_requests, unknown_requests,
          0 FROM closed_usage_totals;
      """;

  private const string ExecutionInputsTable = """
      CREATE TABLE execution_inputs (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          input_id TEXT NOT NULL,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          request_id TEXT REFERENCES execution_requests(request_id),
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          not_sent INTEGER NOT NULL DEFAULT 0 CHECK (not_sent IN (0, 1)),
          provenance INTEGER NOT NULL DEFAULT 0 CHECK (provenance IN (0, 1, 2, 3)), -- human, agent question, inherited context, assignment
          -- Attribution belongs to the recipient's history, even after the sender closes.
          sender_session_id TEXT,
          UNIQUE (session_id, input_id),
          FOREIGN KEY (session_id, input_id) REFERENCES input_decisions(session_id, input_id),
          CHECK ((provenance = 0 AND sender_session_id IS NULL)
              OR (provenance IN (1, 2, 3) AND sender_session_id IS NOT NULL))
      ) STRICT;
      """;

  private const string ExecutionInputsIndexes = """
      CREATE INDEX pending_execution_inputs ON execution_inputs(run_id, ordinal) WHERE request_id IS NULL AND outcome IS NULL;
      CREATE INDEX nonterminal_execution_inputs ON execution_inputs(run_id) WHERE outcome IS NULL;
      CREATE INDEX execution_inputs_request_order ON execution_inputs(request_id, ordinal) WHERE request_id IS NOT NULL;
      CREATE INDEX execution_inputs_not_sent_order ON execution_inputs(session_id, ordinal) WHERE not_sent = 1;
      CREATE TRIGGER execution_inputs_known_sender BEFORE INSERT ON execution_inputs
      WHEN NEW.sender_session_id IS NOT NULL BEGIN
          SELECT RAISE(ABORT, 'Unknown sender session')
          WHERE NOT EXISTS (SELECT 1 FROM sessions WHERE session_id = NEW.sender_session_id);
      END;
      CREATE TRIGGER execution_inputs_known_sender_update BEFORE UPDATE OF sender_session_id ON execution_inputs
      WHEN NEW.sender_session_id IS NOT NULL AND NEW.sender_session_id IS NOT OLD.sender_session_id BEGIN
          SELECT RAISE(ABORT, 'Unknown sender session')
          WHERE NOT EXISTS (SELECT 1 FROM sessions WHERE session_id = NEW.sender_session_id);
      END;
      """;

  // Response headers belong to the first non-compaction entry in each run.
  private const string RunHistoryOrderIndex = """
      CREATE INDEX execution_messages_run_history_order
          ON execution_messages(run_id, session_id, history_revision, ordinal) WHERE role <> 4;
      """;

  private const string SessionTreeIndex = "CREATE INDEX sessions_children ON sessions(parent_session_id);";

  // Avoid scanning unrelated history for each request deleted during chat closure.
  private const string RequestReferenceIndexes = """
      CREATE INDEX execution_tool_completions_claimed_request
          ON execution_tool_completions(claimed_request_id) WHERE claimed_request_id IS NOT NULL;
      CREATE INDEX session_compactions_first_kept_request ON session_compactions(first_kept_request_id);
      """;

  // Foreign-key checks also need to find settled inputs and runs, not just pending work.
  private const string RunReferenceIndexes = """
      CREATE INDEX execution_runs_queued_after_compaction
          ON execution_runs(queued_after_compaction) WHERE queued_after_compaction IS NOT NULL;
      CREATE INDEX execution_inputs_run ON execution_inputs(run_id);
      """;

  private const string QueuedAfterCompactionColumn = """
      queued_after_compaction TEXT REFERENCES execution_runs(run_id)
          CHECK (queued_after_compaction IS NULL OR (kind = 0 AND working_started_at IS NULL))
      """;

  private const string ActiveExecutionIndexes = """
      CREATE UNIQUE INDEX one_active_execution ON execution_runs(session_id)
          WHERE outcome IS NULL AND queued_after_compaction IS NULL;
      CREATE UNIQUE INDEX one_queued_execution_per_compaction ON execution_runs(queued_after_compaction)
          WHERE queued_after_compaction IS NOT NULL AND outcome IS NULL;
      """;

  private const string WorkspaceTabsSchema = """
      CREATE TABLE workspace_tab_revision (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
          revision INTEGER NOT NULL CHECK (revision >= 0)
      ) STRICT;
      INSERT INTO workspace_tab_revision VALUES (1, 0);
      CREATE TABLE workspace_tabs (
          session_id TEXT PRIMARY KEY REFERENCES sessions(session_id) ON DELETE CASCADE,
          position INTEGER NOT NULL CHECK (position >= 0),
          pinned INTEGER NOT NULL CHECK (pinned IN (0, 1))
      ) STRICT;
      """;

  // Each entry upgrades its source version to the next one. Schema 36 is the baseline.
  private static readonly Dictionary<int, string[]> migrations = new() {
    [36] = ["""
        CREATE TABLE setup_completion (
            singleton INTEGER PRIMARY KEY CHECK (singleton = 1)
        ) STRICT;
        INSERT INTO setup_completion (singleton) VALUES (1);
        """],
    [37] = [$$"""
        ALTER TABLE execution_inputs RENAME TO previous_execution_inputs;
        {{ExecutionInputsTable}}
        INSERT INTO execution_inputs SELECT * FROM previous_execution_inputs;
        DELETE FROM sqlite_sequence WHERE name = 'execution_inputs';
        UPDATE sqlite_sequence SET name = 'execution_inputs' WHERE name = 'previous_execution_inputs';
        DROP TABLE previous_execution_inputs;
        {{ExecutionInputsIndexes}}
        {{SessionTreeIndex}}
        {{ClosedUsageSchema}}
        """],
    [38] = ["""
        ALTER TABLE sessions ADD COLUMN owning_request_id TEXT
            CHECK (owning_request_id IS NULL OR (kind = 1 AND length(owning_request_id) > 0));
        CREATE UNIQUE INDEX sessions_owning_request
            ON sessions(parent_session_id, owning_call_id, owning_request_id)
            WHERE owning_call_id IS NOT NULL;
        CREATE INDEX execution_tools_subagent_started
            ON execution_tools(call_id, run_id)
            WHERE name = 'subagent' AND started = 1;
        """],
    [39] = ["""
        ALTER TABLE preferences ADD COLUMN lan_hosting_enabled INTEGER NOT NULL DEFAULT 0
            CHECK (lan_hosting_enabled IN (0, 1));
        """],
    [40] = [UserImagesTable + "\nALTER TABLE input_decisions ADD COLUMN image_ids_json TEXT;"],
    [41] = [McpServersTable],
    [42] = ["ALTER TABLE preferences ADD COLUMN source_ignores_json TEXT;"],
    [43] = ["""
        ALTER TABLE sessions ADD COLUMN snoozed_until_ms INTEGER CHECK (snoozed_until_ms IS NULL OR kind = 0);
        """ + "\n" + SnoozedSessionsIndex],
    [44] = ["""
        ALTER TABLE preferences ADD COLUMN max_subagent_depth INTEGER NOT NULL DEFAULT 4
            CHECK (max_subagent_depth >= 0 AND max_subagent_depth <= 2147483647);
        """],
    // Prepare the index changes after SQLite has applied the column definition.
    [45] = [$"ALTER TABLE execution_runs ADD COLUMN {QueuedAfterCompactionColumn};",
        "DROP INDEX one_active_execution;", ActiveExecutionIndexes],
    [46] = ["""
        CREATE TABLE next_provider_connections (
            connection_id TEXT PRIMARY KEY NOT NULL,
            name TEXT NOT NULL,
            route INTEGER NOT NULL CHECK (route IN (0, 1, 2, 3)),
            api INTEGER NOT NULL CHECK (api IN (0, 1)),
            endpoint TEXT NOT NULL,
            authentication INTEGER NOT NULL CHECK (authentication IN (0, 1, 2)),
            generation INTEGER NOT NULL CHECK (generation >= 0),
            credential_version INTEGER NOT NULL CHECK (credential_version >= 0),
            registration_json TEXT,
            credentials_json TEXT,
            disconnecting INTEGER NOT NULL CHECK (disconnecting IN (0, 1)),
            catalog_json TEXT,
            CHECK (route <> 2 OR authentication IN (0, 1))
        ) STRICT;
        INSERT INTO next_provider_connections SELECT * FROM provider_connections ORDER BY rowid;
        CREATE TABLE next_model_settings (
            connection_id TEXT NOT NULL REFERENCES next_provider_connections(connection_id) ON DELETE CASCADE,
            model_id TEXT NOT NULL,
            family INTEGER NOT NULL CHECK (family IN (0, 1, 2, 3)),
            supports_images INTEGER NOT NULL CHECK (supports_images IN (0, 1)),
            context_window INTEGER CHECK (context_window IS NULL OR context_window > 0),
            PRIMARY KEY (connection_id, model_id)
        ) STRICT;
        INSERT INTO next_model_settings SELECT * FROM model_settings;
        DROP TABLE model_settings;
        DROP TABLE provider_connections;
        ALTER TABLE next_provider_connections RENAME TO provider_connections;
        ALTER TABLE next_model_settings RENAME TO model_settings;
        """],
    [47] = ["ALTER TABLE preferences ADD COLUMN model_favorites_json TEXT;"],
    // Existing rows represent user-visible settings and remain explicit. Learned image rejections use false going forward.
    [48] = ["""
        ALTER TABLE model_settings ADD COLUMN family_explicit INTEGER NOT NULL DEFAULT 1
            CHECK (family_explicit IN (0, 1));
        """],
    [49] = [RequestReferenceIndexes],
    [50] = [RunReferenceIndexes],
    [51] = [WorkspaceTabsSchema],
    [52] = [ProviderPauseTable, PauseIndexes, ResumeReceiptSchema],
    [53] = [
      "ALTER TABLE execution_pauses RENAME TO provider_pauses;",
      ExecutionPauseTable,
      """
      INSERT INTO execution_pauses (pause_id, primary_session_id, run_id, reason, provider_id, provider_name, purpose)
      SELECT pause_id, primary_session_id, run_id, reason, provider_id, provider_name, purpose FROM provider_pauses;
      DROP TABLE provider_pauses;
      """,
      PauseIndexes
    ],
    [54] = [AuxiliaryPreviewCheckpointTable],
    [55] = [WorkingTimeBucketsTable],
    [56] = [SessionPreparationsSchema],
    [57] = ["ALTER TABLE preferences ADD COLUMN hidden_models_json TEXT;"],
    [58] = ["ALTER TABLE preferences ADD COLUMN ui_preferences_json TEXT;"],
    [59] = [RunHistoryOrderIndex],
    [60] = [$"ALTER TABLE execution_runs ADD COLUMN {RunWorkingTimeColumn};", TranscriptFoldStorage.Schema,
        TranscriptFoldStorage.LegacyBackfill],
    [61] = [TranscriptFoldPositions.LegacySchema, TranscriptFoldPositions.LegacyBackfill],
    // New reasoning effort strings use the existing JSON fields but aren't readable by older builds.
    [62] = [],
    [63] = [UsageRollups.Schema, UsageRollups.Backfill],
    [64] = ["ALTER TABLE markdown_images ADD COLUMN width INTEGER CHECK (width > 0);",
        "ALTER TABLE markdown_images ADD COLUMN height INTEGER CHECK (height > 0);"],
    [65] = [
      "ALTER TABLE markdown_images RENAME TO legacy_markdown_images;",
      MarkdownImagesTable,
      """
      INSERT INTO markdown_images (message_ordinal, image_key, file_hash, media_type, byte_length, width, height)
      SELECT message_ordinal, image_key, file_hash, media_type, byte_length, width, height FROM legacy_markdown_images;
      DROP TABLE legacy_markdown_images;
      """,
      MarkdownImagesIndex
    ],
    [66] = [
      "DROP TABLE transcript_fold_positions; DELETE FROM transcript_folds;",
      TranscriptFoldStorage.Backfill, TranscriptFoldStorage.IndexByAnswer, TranscriptFoldPositions.Schema,
      TranscriptFoldPositions.LegacyDisjointBackfill
    ],
    [67] = [PromptQueueStorage.Schema],
    [68] = [ClosedSessionDailyCountsTable],
    [69] = [ResumeReceiptInterruptColumn, PauseResumeOperationColumn, PauseResumeOperationIndex],
    [70] = ["ALTER TABLE provider_connections ADD COLUMN credentials_protected BLOB;", ProfileKeyBindingTable],
    [71] = [SessionOperationStorage.Schema],
    [72] = [ProfileKeyBackendColumn],
    [73] = [TranscriptFoldPositions.ReindexQuestions],
    [74] = [PauseStreamTimeoutColumn],
    [75] = [BackgroundCallsSchema, BackfillBackgroundNumbers],
    [76] = [BrowserLoginsTable],
    [77] = [BrowserSitesTable],
    [78] = [ToolResultHeadersTable],
    [79] = [
      "DROP INDEX one_final_title;",
      "ALTER TABLE session_prepass_title RENAME TO previous_session_prepass_title;",
      SessionPrepassTitleTable,
      """
      INSERT INTO session_prepass_title (session_id, run_id, title)
      SELECT session_id, run_id, title FROM previous_session_prepass_title;
      DROP TABLE previous_session_prepass_title;
      """,
      SessionPrepassTitleIndex
    ],
    [80] = [$$"""
        CREATE TABLE next_provider_connections (
        {{ProviderConnectionColumns}}
        ) STRICT;
        INSERT INTO next_provider_connections SELECT * FROM provider_connections ORDER BY rowid;
        CREATE TABLE next_model_settings (
            connection_id TEXT NOT NULL REFERENCES next_provider_connections(connection_id) ON DELETE CASCADE,
            model_id TEXT NOT NULL,
            family INTEGER NOT NULL CHECK (family IN (0, 1, 2, 3)),
            supports_images INTEGER NOT NULL CHECK (supports_images IN (0, 1)),
            context_window INTEGER CHECK (context_window IS NULL OR context_window > 0),
            family_explicit INTEGER NOT NULL DEFAULT 1 CHECK (family_explicit IN (0, 1)),
            PRIMARY KEY (connection_id, model_id)
        ) STRICT;
        INSERT INTO next_model_settings SELECT * FROM model_settings;
        DROP TABLE model_settings;
        DROP TABLE provider_connections;
        ALTER TABLE next_provider_connections RENAME TO provider_connections;
        ALTER TABLE next_model_settings RENAME TO model_settings;
        """]
  };

  internal static void Initialize(SqliteConnection connection) {
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    command.CommandText = "PRAGMA user_version;";
    long version = (long)command.ExecuteScalar()!;
    if (version == 0)
      CreateCurrentSchema(connection);
    else if (version < DatabaseMigrations.FirstSupportedVersion || version > SchemaVersion)
      throw DatabaseMigrations.UnsupportedVersion(version, SchemaVersion);
    else if (version < SchemaVersion)
      DatabaseMigrations.Upgrade(connection, SchemaVersion, migrations);

    command.CommandText = "PRAGMA journal_mode = WAL;";
    if (!string.Equals(command.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException("The session database could not enable WAL mode.");

    command.CommandText = "PRAGMA synchronous = NORMAL;";
    command.ExecuteNonQuery();
  }

  private static void CreateCurrentSchema(SqliteConnection connection) {
    using SqliteTransaction transaction = connection.BeginTransaction();
    using SqliteCommand command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*');";
    if ((long)command.ExecuteScalar()! != 0)
      throw new NotSupportedException(
          "An unversioned, nonempty database cannot be initialized as a session store. "
          + "Use a different data folder to start fresh.");

    command.CommandText = currentSchema;
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static readonly string currentSchema = $$"""
      -- Accounting survives history replacement and session retention independently.
      CREATE TABLE usage_requests (
          id TEXT NOT NULL PRIMARY KEY,
          session_id TEXT,
          started_at TEXT NOT NULL,
          finished_at TEXT,
          provider TEXT NOT NULL,
          model TEXT NOT NULL,
          purpose TEXT NOT NULL,
          cost_nano_usd INTEGER CHECK (cost_nano_usd >= 0),
          is_estimate INTEGER NOT NULL CHECK (is_estimate IN (0, 1)),
          problem TEXT,
          record_json TEXT NOT NULL
      ) STRICT;
      CREATE INDEX usage_requests_session_time ON usage_requests(session_id, started_at);
      CREATE INDEX usage_requests_time ON usage_requests(started_at);
      {{ClosedUsageSchema}}
      {{ClosedSessionDailyCountsTable}}
      CREATE TABLE sessions (
          session_id TEXT NOT NULL PRIMARY KEY,
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          working_directory TEXT,
          kind INTEGER NOT NULL DEFAULT 0 CHECK (kind IN (0, 1)), -- SessionKind: primary, subagent
          parent_session_id TEXT REFERENCES sessions(session_id),
          owning_call_id TEXT,
          owning_request_id TEXT CHECK (
              owning_request_id IS NULL OR (kind = 1 AND length(owning_request_id) > 0)),
          subagent_providers_json TEXT,
          completed_working_ms INTEGER NOT NULL DEFAULT 0 CHECK (completed_working_ms >= 0),
          working_time_incomplete INTEGER NOT NULL DEFAULT 0 CHECK (working_time_incomplete IN (0, 1)),
          position_version INTEGER NOT NULL DEFAULT 0 CHECK (position_version >= 0),
          snoozed_until_ms INTEGER CHECK (snoozed_until_ms IS NULL OR kind = 0),
          CHECK ((kind = 0 AND parent_session_id IS NULL AND owning_call_id IS NULL)
              OR (kind = 1 AND parent_session_id IS NOT NULL AND parent_session_id <> session_id
                  AND owning_call_id IS NOT NULL AND length(owning_call_id) > 0))
      ) STRICT;
      {{SessionTreeIndex}}
      {{UsageRollups.Schema}}
      {{SessionPreparationsSchema}}
      {{WorkingTimeBucketsTable}}
      {{WorkspaceTabsSchema}}
      {{SnoozedSessionsIndex}}
      {{UserImagesTable}}
      CREATE UNIQUE INDEX sessions_owning_request
          ON sessions(parent_session_id, owning_call_id, owning_request_id)
          WHERE owning_call_id IS NOT NULL;
      CREATE TABLE session_starting_context (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          boundary_id TEXT NOT NULL,
          context_json TEXT NOT NULL,
          PRIMARY KEY (session_id, boundary_id)
      ) STRICT;
      CREATE TABLE session_starting_context_active (
          session_id TEXT NOT NULL PRIMARY KEY REFERENCES sessions(session_id) ON DELETE CASCADE,
          boundary_id TEXT NOT NULL,
          FOREIGN KEY (session_id, boundary_id)
              REFERENCES session_starting_context(session_id, boundary_id) ON DELETE CASCADE
      ) STRICT;
      {{SessionPrepassTitleTable}}
      {{SessionPrepassTitleIndex}}
      CREATE TABLE session_pruning_status (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          boundary_id TEXT NOT NULL,
          category TEXT NOT NULL CHECK (category IN ('tools', 'skills', 'instructions')),
          state TEXT NOT NULL CHECK (state IN ('running', 'completed', 'fallback', 'cancelled', 'interrupted')),
          total INTEGER NOT NULL CHECK (total >= 0),
          retained INTEGER NOT NULL CHECK (retained >= 0 AND retained <= total),
          error TEXT,
          PRIMARY KEY (session_id, boundary_id, category)
      ) STRICT;
      CREATE TABLE session_prepass_details (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT NOT NULL,
          boundary_id TEXT NOT NULL,
          category TEXT NOT NULL CHECK (category IN ('tools', 'skills', 'instructions', 'title')),
          state TEXT NOT NULL CHECK (state IN ('running', 'completed', 'fallback', 'cancelled', 'interrupted', 'failed')),
          started_at TEXT NOT NULL,
          finished_at TEXT,
          llm_selection_json TEXT,
          used_session_model INTEGER NOT NULL DEFAULT 0 CHECK (used_session_model IN (0, 1)),
          candidates_json TEXT,
          results_json TEXT,
          reasoning_text TEXT NOT NULL DEFAULT '',
          output_text TEXT NOT NULL DEFAULT '',
          reasoning_truncated INTEGER NOT NULL DEFAULT 0 CHECK (reasoning_truncated IN (0, 1)),
          output_truncated INTEGER NOT NULL DEFAULT 0 CHECK (output_truncated IN (0, 1)),
          error TEXT,
          PRIMARY KEY (session_id, boundary_id, category),
          FOREIGN KEY (session_id, run_id) REFERENCES execution_runs(session_id, run_id) ON DELETE CASCADE,
          CHECK ((state = 'running' AND finished_at IS NULL)
              OR (state <> 'running' AND finished_at IS NOT NULL))
      ) STRICT;
      CREATE INDEX session_prepass_details_running ON session_prepass_details(session_id, run_id) WHERE state = 'running';
      CREATE TABLE session_creation (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          session_id TEXT NOT NULL UNIQUE REFERENCES sessions(session_id) ON DELETE CASCADE
      ) STRICT;
      CREATE TABLE input_decisions (
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          input_id TEXT NOT NULL,
          expected_history_revision INTEGER NOT NULL CHECK (expected_history_revision >= 0),
          original_text_utf8 BLOB NOT NULL,
          image_ids_json TEXT,
          superseded INTEGER NOT NULL DEFAULT 0 CHECK (superseded IN (0, 1)),
          decision INTEGER NOT NULL CHECK (decision IN (1, 2)),
          run_id TEXT,
          refusal_reason INTEGER CHECK (refusal_reason IN (1, 2, 3, 4)),
          llm_selection_json TEXT NOT NULL,
          PRIMARY KEY (session_id, input_id),
          CHECK (
              (decision = 1 AND run_id IS NOT NULL
                  AND run_id <> '00000000-0000-0000-0000-000000000000' AND refusal_reason IS NULL)
              OR (decision = 2 AND run_id IS NULL AND refusal_reason IS NOT NULL)
          )
      ) STRICT;
      CREATE TABLE message_edits (
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          operation_id TEXT NOT NULL,
          submission_hash TEXT NOT NULL,
          history_revision INTEGER NOT NULL CHECK (history_revision > 0),
          run_id TEXT NOT NULL,
          PRIMARY KEY (session_id, operation_id)
      ) STRICT;
      CREATE TABLE execution_runs (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          run_id TEXT NOT NULL UNIQUE,
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          input_id TEXT,
          kind INTEGER NOT NULL DEFAULT 0 CHECK (kind IN (0, 1, 2)),
          llm_selection_json TEXT,
          continuation_expected_history_revision INTEGER CHECK (
              continuation_expected_history_revision IS NULL OR continuation_expected_history_revision >= 0),
          continuation_expected_last_execution_id TEXT,
          continuation_omitted_request_id TEXT,
          compaction_focus TEXT,
          error TEXT,
          stopping INTEGER NOT NULL DEFAULT 0 CHECK (stopping IN (0, 1)),
          working_started_at TEXT,
          {{RunWorkingTimeColumn}},
          {{QueuedAfterCompactionColumn}},
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
          UNIQUE (session_id, input_id),
          UNIQUE (session_id, run_id),
          FOREIGN KEY (session_id, input_id) REFERENCES input_decisions(session_id, input_id),
          CHECK (
              (kind = 0 AND input_id IS NOT NULL AND continuation_expected_history_revision IS NULL
                  AND continuation_expected_last_execution_id IS NULL AND continuation_omitted_request_id IS NULL
                  AND compaction_focus IS NULL)
              OR (kind = 1 AND input_id IS NULL AND llm_selection_json IS NOT NULL
                  AND continuation_expected_history_revision IS NULL AND continuation_expected_last_execution_id IS NULL
                  AND continuation_omitted_request_id IS NULL)
              OR (kind = 2 AND input_id IS NULL AND llm_selection_json IS NOT NULL AND compaction_focus IS NULL
                  AND continuation_expected_history_revision IS NOT NULL
                  AND continuation_expected_last_execution_id IS NOT NULL
                  AND continuation_expected_last_execution_id <> '00000000-0000-0000-0000-000000000000'))
      ) STRICT;
      {{ExecutionPauseTable}}
      {{PauseIndexes}}
      {{ResumeReceiptSchema}}
      {{ResumeReceiptInterruptColumn}}
      {{PauseResumeOperationColumn}}
      {{PauseResumeOperationIndex}}
      {{PauseStreamTimeoutColumn}}
      CREATE TABLE execution_requests (
          request_id TEXT PRIMARY KEY NOT NULL,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          request_index INTEGER NOT NULL DEFAULT 0 CHECK (request_index >= 0),
          attempt INTEGER NOT NULL DEFAULT 1 CHECK (attempt IN (1, 2)),
          usage_json TEXT,
          compaction_id TEXT REFERENCES session_compactions(compaction_id),
          response_id TEXT,
          next_chunk_index INTEGER NOT NULL DEFAULT 0 CHECK (next_chunk_index >= 0),
          response_final INTEGER NOT NULL DEFAULT 0 CHECK (response_final IN (0, 1)),
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          error TEXT,
          UNIQUE (run_id, request_index)
      ) STRICT;
      CREATE TABLE execution_output (
          request_id TEXT NOT NULL REFERENCES execution_requests(request_id),
          chunk_index INTEGER NOT NULL CHECK (chunk_index >= 0),
          text_utf8 BLOB NOT NULL CHECK (length(text_utf8) <= {{StorageText.MaximumBytes}}),
          is_final INTEGER NOT NULL CHECK (is_final IN (0, 1)),
          PRIMARY KEY (request_id, chunk_index)
      ) STRICT;
      {{ExecutionInputsTable}}
      {{ExecutionInputsIndexes}}
      {{PromptQueueStorage.Schema}}
      {{SessionOperationStorage.Schema}}
      CREATE TABLE execution_messages (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          role INTEGER NOT NULL CHECK (role IN (0, 1, 2, 3, 4)),
          message_id TEXT NOT NULL,
          input_id TEXT,
          request_id TEXT REFERENCES execution_requests(request_id),
          first_chunk_index INTEGER NOT NULL DEFAULT 0 CHECK (first_chunk_index >= 0),
          end_chunk_index INTEGER,
          created_at TEXT,
          call_id TEXT,
          tool_name TEXT,
          layout_weight INTEGER NOT NULL DEFAULT 256 CHECK (layout_weight > 0),
          UNIQUE (run_id, role, message_id),
          UNIQUE (role, request_id, call_id),
          FOREIGN KEY (session_id, input_id) REFERENCES input_decisions(session_id, input_id),
          CHECK (end_chunk_index IS NULL OR end_chunk_index >= first_chunk_index),
          CHECK ((role = 0 AND input_id IS NOT NULL AND request_id IS NOT NULL AND call_id IS NULL
                      AND tool_name IS NULL AND end_chunk_index IS NULL)
              OR (role = 1 AND input_id IS NULL AND request_id IS NOT NULL AND call_id IS NULL
                      AND tool_name IS NULL)
              OR (role IN (2, 3) AND input_id IS NULL AND request_id IS NOT NULL AND end_chunk_index IS NULL
                      AND call_id IS NOT NULL)
              OR (role = 4 AND input_id IS NULL AND request_id IS NULL
                      AND call_id IS NULL AND tool_name IS NULL AND end_chunk_index IS NULL))
      ) STRICT;
      {{MarkdownImagesTable}}
      {{MarkdownImagesIndex}}
      CREATE TABLE transcript_position_totals (
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          entry_count INTEGER NOT NULL CHECK (entry_count >= 0),
          total_weight INTEGER NOT NULL CHECK (total_weight >= 0),
          PRIMARY KEY (session_id, history_revision)
      ) STRICT;
      CREATE TABLE transcript_positions (
          entry_ordinal INTEGER PRIMARY KEY REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          rank INTEGER NOT NULL CHECK (rank >= 0),
          kind INTEGER NOT NULL CHECK (kind IN (0, 1, 2, 3, 4)),
          weight INTEGER NOT NULL CHECK (weight > 0),
          prefix_weight INTEGER NOT NULL CHECK (prefix_weight >= 0),
          UNIQUE (session_id, history_revision, rank)
      ) STRICT;
      CREATE INDEX transcript_positions_weight ON transcript_positions(session_id, history_revision, prefix_weight);
      CREATE INDEX transcript_positions_prompts ON transcript_positions(session_id, history_revision, rank) WHERE kind = 0;
      {{TranscriptFoldStorage.Schema}}
      {{TranscriptFoldPositions.Schema}}
      -- All entry writers, including multi-input placement, publish positions atomically.
      CREATE TRIGGER transcript_position_append AFTER INSERT ON execution_messages BEGIN
          INSERT INTO transcript_position_totals (session_id, history_revision, entry_count, total_weight)
          VALUES (NEW.session_id, NEW.history_revision, 0, 0) ON CONFLICT DO NOTHING;
          INSERT INTO transcript_positions (entry_ordinal, session_id, history_revision, rank, kind, weight, prefix_weight)
          SELECT NEW.ordinal, NEW.session_id, NEW.history_revision, entry_count, NEW.role, NEW.layout_weight, total_weight
          FROM transcript_position_totals
          WHERE session_id = NEW.session_id AND history_revision = NEW.history_revision;
          UPDATE transcript_position_totals SET entry_count = entry_count + 1, total_weight = total_weight + NEW.layout_weight
          WHERE session_id = NEW.session_id AND history_revision = NEW.history_revision;
          UPDATE sessions SET position_version = position_version + 1 WHERE session_id = NEW.session_id;
      END;
      -- Streaming changes only the active tail: no suffix maintenance or historical correction API.
      CREATE TRIGGER transcript_position_tail AFTER UPDATE OF layout_weight ON execution_messages BEGIN
          SELECT RAISE(ABORT, 'Only the transcript tail weight can change.')
          WHERE EXISTS (SELECT 1 FROM transcript_positions p JOIN transcript_position_totals t
              ON t.session_id = p.session_id AND t.history_revision = p.history_revision
              WHERE p.entry_ordinal = NEW.ordinal AND p.rank <> t.entry_count - 1);
          UPDATE transcript_positions SET weight = NEW.layout_weight WHERE entry_ordinal = NEW.ordinal;
          UPDATE transcript_position_totals SET total_weight = total_weight + NEW.layout_weight - OLD.layout_weight
          WHERE session_id = NEW.session_id AND history_revision = NEW.history_revision;
          UPDATE sessions SET position_version = position_version + 1 WHERE session_id = NEW.session_id;
      END;
      CREATE TRIGGER transcript_position_revision AFTER UPDATE OF history_revision ON sessions
      WHEN NEW.history_revision <> OLD.history_revision BEGIN
          UPDATE sessions SET position_version = position_version + 1 WHERE session_id = NEW.session_id;
      END;
      CREATE TABLE execution_tools (
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          request_id TEXT NOT NULL REFERENCES execution_requests(request_id),
          call_index INTEGER NOT NULL CHECK (call_index >= 0),
          call_id TEXT NOT NULL,
          name TEXT NOT NULL,
          arguments_excerpt TEXT NOT NULL DEFAULT '{}',
          started INTEGER NOT NULL DEFAULT 0 CHECK (started IN (0, 1)),
          interrupted INTEGER NOT NULL DEFAULT 0 CHECK (interrupted IN (0, 1)),
          background INTEGER NOT NULL DEFAULT 0 CHECK (background IN (0, 1)),
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          started_at TEXT,
          ended_at TEXT,
          arguments_json TEXT NOT NULL,
          result_json TEXT,
          error TEXT,
          PRIMARY KEY (request_id, call_id),
          UNIQUE (request_id, call_index),
          UNIQUE (run_id, call_id)
      ) STRICT;
      {{BackgroundCallsSchema}}
      {{ToolResultHeadersTable}}
      CREATE INDEX execution_tools_subagent_started
          ON execution_tools(call_id, run_id)
          WHERE name = 'subagent' AND started = 1;
      CREATE TABLE execution_tool_completions (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          completion_id TEXT NOT NULL UNIQUE,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          request_id TEXT NOT NULL,
          call_id TEXT NOT NULL,
          created_at TEXT NOT NULL,
          claimed_request_id TEXT REFERENCES execution_requests(request_id),
          published INTEGER NOT NULL DEFAULT 0 CHECK (published IN (0, 1)),
          UNIQUE (request_id, call_id),
          FOREIGN KEY (request_id, call_id) REFERENCES execution_tools(request_id, call_id)
      ) STRICT;
      CREATE INDEX execution_tool_completions_undelivered
          ON execution_tool_completions(session_id, history_revision, ordinal) WHERE claimed_request_id IS NULL;
      CREATE INDEX execution_tool_completions_unpublished
          ON execution_tool_completions(session_id, history_revision, ordinal) WHERE published = 0;
      CREATE TABLE execution_provider_context (
          request_id TEXT PRIMARY KEY NOT NULL REFERENCES execution_requests(request_id),
          response_json TEXT NOT NULL
      ) STRICT;
      -- Auxiliary conversations retain prepass facts without entering the main model transcript.
      CREATE TABLE auxiliary_conversations (
          conversation_id TEXT NOT NULL PRIMARY KEY,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id) ON DELETE CASCADE,
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          purpose TEXT NOT NULL CHECK (length(purpose) > 0),
          llm_selection_json TEXT NOT NULL,
          input_json TEXT NOT NULL,
          created_at TEXT NOT NULL,
          retired_at TEXT,
          parent_outcome INTEGER CHECK (parent_outcome IN (0, 1, 2)),
          CHECK ((retired_at IS NULL AND parent_outcome IS NULL)
              OR (retired_at IS NOT NULL AND parent_outcome IS NOT NULL))
      ) STRICT;
      CREATE INDEX auxiliary_conversations_parent ON auxiliary_conversations(run_id, conversation_id);
      CREATE TABLE auxiliary_requests (
          request_id TEXT NOT NULL PRIMARY KEY,
          conversation_id TEXT NOT NULL REFERENCES auxiliary_conversations(conversation_id) ON DELETE CASCADE,
          request_index INTEGER NOT NULL CHECK (request_index >= 0),
          next_chunk_index INTEGER NOT NULL DEFAULT 0 CHECK (next_chunk_index >= 0),
          response_final INTEGER NOT NULL DEFAULT 0 CHECK (response_final IN (0, 1)),
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          error TEXT,
          usage_json TEXT,
          provider_response_json TEXT,
          created_at TEXT NOT NULL,
          completed_at TEXT,
          UNIQUE (conversation_id, request_index),
          UNIQUE (conversation_id, request_id),
          CHECK ((outcome IS NULL AND completed_at IS NULL)
              OR (outcome IS NOT NULL AND completed_at IS NOT NULL))
      ) STRICT;
      {{AuxiliaryPreviewCheckpointTable}}
      CREATE TABLE auxiliary_output (
          conversation_id TEXT NOT NULL,
          request_id TEXT NOT NULL,
          chunk_index INTEGER NOT NULL CHECK (chunk_index >= 0),
          response_id TEXT NOT NULL,
          text_utf8 BLOB NOT NULL CHECK (length(text_utf8) <= {{StorageText.MaximumBytes}}),
          is_final INTEGER NOT NULL CHECK (is_final IN (0, 1)),
          PRIMARY KEY (request_id, chunk_index),
          FOREIGN KEY (conversation_id, request_id)
              REFERENCES auxiliary_requests(conversation_id, request_id) ON DELETE CASCADE
      ) STRICT;
      CREATE TABLE auxiliary_observed_calls (
          conversation_id TEXT NOT NULL REFERENCES auxiliary_conversations(conversation_id) ON DELETE CASCADE,
          request_id TEXT NOT NULL,
          observed_index INTEGER NOT NULL CHECK (observed_index >= 0),
          next_chunk_index INTEGER NOT NULL CHECK (next_chunk_index >= 0),
          call_id TEXT NOT NULL,
          name TEXT,
          PRIMARY KEY (conversation_id, call_id),
          UNIQUE (request_id, observed_index),
          FOREIGN KEY (conversation_id, request_id)
              REFERENCES auxiliary_requests(conversation_id, request_id) ON DELETE CASCADE
      ) STRICT;
      CREATE TABLE auxiliary_tools (
          conversation_id TEXT NOT NULL REFERENCES auxiliary_conversations(conversation_id) ON DELETE CASCADE,
          request_id TEXT NOT NULL,
          call_index INTEGER NOT NULL CHECK (call_index >= 0),
          call_id TEXT NOT NULL,
          name TEXT NOT NULL,
          arguments_excerpt TEXT NOT NULL DEFAULT '{}',
          started INTEGER NOT NULL DEFAULT 0 CHECK (started IN (0, 1)),
          interrupted INTEGER NOT NULL DEFAULT 0 CHECK (interrupted IN (0, 1)),
          outcome INTEGER CHECK (outcome IN (0, 1, 2)),
          started_at TEXT,
          ended_at TEXT,
          arguments_json TEXT NOT NULL,
          result_json TEXT,
          error TEXT,
          PRIMARY KEY (conversation_id, call_id),
          UNIQUE (request_id, call_index),
          FOREIGN KEY (conversation_id, request_id)
              REFERENCES auxiliary_requests(conversation_id, request_id) ON DELETE CASCADE
      ) STRICT;
      CREATE INDEX auxiliary_tools_request_order ON auxiliary_tools(request_id, call_index);
      CREATE TABLE session_compactions (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          compaction_id TEXT NOT NULL UNIQUE,
          session_id TEXT NOT NULL REFERENCES sessions(session_id),
          history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
          first_kept_request_id TEXT NOT NULL REFERENCES execution_requests(request_id),
          first_kept_message_index INTEGER NOT NULL CHECK (first_kept_message_index >= 0),
          first_kept_run_ordinal INTEGER NOT NULL,
          first_kept_request_index INTEGER NOT NULL CHECK (first_kept_request_index >= 0),
          reason INTEGER NOT NULL CHECK (reason IN (0, 1, 2)),
          tokens_before INTEGER NOT NULL CHECK (tokens_before >= 0),
          tokens_after INTEGER NOT NULL CHECK (tokens_after >= 0 AND tokens_after < tokens_before),
          created_at TEXT NOT NULL,
          summary TEXT NOT NULL
      ) STRICT;
      CREATE INDEX session_compactions_latest ON session_compactions(session_id, history_revision, ordinal DESC);
      {{RequestReferenceIndexes}}
      {{RunReferenceIndexes}}
      CREATE TABLE provider_connections (
          {{ProviderConnectionColumns}}
      ) STRICT;
      {{ProfileKeyBindingTable}}
      {{ProfileKeyBackendColumn}}
      {{BrowserLoginsTable}}
      {{BrowserSitesTable}}
      CREATE TABLE model_settings (
          connection_id TEXT NOT NULL REFERENCES provider_connections(connection_id) ON DELETE CASCADE,
          model_id TEXT NOT NULL,
          family INTEGER NOT NULL CHECK (family IN (0, 1, 2, 3)),
          supports_images INTEGER NOT NULL CHECK (supports_images IN (0, 1)),
          context_window INTEGER CHECK (context_window IS NULL OR context_window > 0),
          family_explicit INTEGER NOT NULL DEFAULT 1 CHECK (family_explicit IN (0, 1)),
          PRIMARY KEY (connection_id, model_id)
      ) STRICT;
      CREATE TABLE provider_host (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
          host_id TEXT NOT NULL
      ) STRICT;
      {{McpServersTable}}
      CREATE TABLE setup_completion (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1)
      ) STRICT;
      CREATE TABLE preferences (
          singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
          working_directory TEXT,
          compaction_trigger_token_count INTEGER CHECK (
              compaction_trigger_token_count IS NULL
              OR (compaction_trigger_token_count > 0 AND compaction_trigger_token_count <= 2147483647)),
          model_choices_json TEXT,
          subagent_providers_json TEXT,
          protected_resources_json TEXT,
          lan_hosting_enabled INTEGER NOT NULL DEFAULT 0 CHECK (lan_hosting_enabled IN (0, 1)),
          source_ignores_json TEXT,
          max_subagent_depth INTEGER NOT NULL DEFAULT 4
              CHECK (max_subagent_depth >= 0 AND max_subagent_depth <= 2147483647),
          model_favorites_json TEXT,
          hidden_models_json TEXT,
          ui_preferences_json TEXT
      ) STRICT;
      CREATE INDEX execution_runs_history_order ON execution_runs(session_id, history_revision, ordinal DESC);
      CREATE INDEX continuation_omitted_requests ON execution_runs(session_id, history_revision, continuation_omitted_request_id)
          WHERE continuation_omitted_request_id IS NOT NULL;
      CREATE INDEX execution_runs_terminal_order ON execution_runs(session_id, ordinal DESC) WHERE outcome IS NOT NULL;
      {{ActiveExecutionIndexes}}
      CREATE UNIQUE INDEX one_unfinished_request ON execution_requests(run_id) WHERE outcome IS NULL;
      CREATE INDEX execution_messages_history_order ON execution_messages(session_id, history_revision, ordinal DESC);
      CREATE INDEX execution_messages_request_order ON execution_messages(request_id, role, first_chunk_index);
      {{RunHistoryOrderIndex}}
      PRAGMA user_version = {{SchemaVersion}};
      """;
}
