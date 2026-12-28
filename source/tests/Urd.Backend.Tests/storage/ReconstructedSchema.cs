using System.Globalization;
using System.Text;
using Urd.Backend.Tests.Support;
using Xunit;

namespace Urd.Backend.Tests.Storage;

// Targeted fixtures, not historical snapshots. Each case removes newer objects needed to
// replay its upgrade; the independent frozen schema-36 fixture verifies the baseline itself.
internal static class ReconstructedSchema {
  private static readonly (int Source, string Sql)[] ReverseAdditions = [
    (79, """
        DROP INDEX one_final_title;
        ALTER TABLE session_prepass_title RENAME TO newer_session_prepass_title;
        CREATE TABLE session_prepass_title (
            session_id TEXT NOT NULL PRIMARY KEY REFERENCES sessions(session_id) ON DELETE CASCADE,
            run_id TEXT NOT NULL REFERENCES execution_runs(run_id),
            title TEXT
        ) STRICT;
        INSERT INTO session_prepass_title (session_id, run_id, title)
        SELECT session_id, run_id, title FROM newer_session_prepass_title;
        DROP TABLE newer_session_prepass_title;
        CREATE UNIQUE INDEX one_final_title ON session_prepass_title(title) WHERE title IS NOT NULL;
        """),
    (78, "DROP TABLE execution_tool_result_headers;"),
    (77, "DROP TABLE browser_sites;"),
    (76, "DROP TABLE browser_logins;"),
    (75, "DROP TABLE execution_background_calls; ALTER TABLE sessions DROP COLUMN last_background_number;"),
    (74, "ALTER TABLE execution_pauses DROP COLUMN stream_timeout;"),
    (72, "ALTER TABLE profile_key_binding DROP COLUMN backend;"),
    (71, """
        DROP TABLE prompt_queue_control;
        DROP TABLE prompt_queue_resumes;
        DROP TABLE session_input_generations;
        DROP TABLE session_operation_interrupts;
        """),
    (70, "DROP TABLE profile_key_binding; ALTER TABLE provider_connections DROP COLUMN credentials_protected;"),
    (69, """
        DROP INDEX execution_pauses_resume_operation;
        ALTER TABLE execution_pauses DROP COLUMN resume_operation_id;
        ALTER TABLE execution_resume_receipts DROP COLUMN expected_interrupt_id;
        """),
    (68, "DROP TABLE closed_session_daily_counts;"),
    (67, "DROP TABLE prompt_queue;"),
    (64, "ALTER TABLE markdown_images DROP COLUMN width; ALTER TABLE markdown_images DROP COLUMN height;"),
    (63, """
        DROP TRIGGER usage_rollup_insert;
        DROP TRIGGER usage_rollup_immutable_attribution;
        DROP TRIGGER usage_rollup_update;
        DROP TRIGGER usage_rollup_delete;
        DROP TRIGGER usage_rollup_attach;
        DROP TABLE session_usage_rollups;
        """),
    (60, """
        DROP TABLE transcript_fold_positions;
        DROP TABLE transcript_folds;
        ALTER TABLE execution_runs DROP COLUMN working_ms;
        """),
    (59, "DROP INDEX execution_messages_run_history_order;"),
    (58, "ALTER TABLE preferences DROP COLUMN ui_preferences_json;"),
    (57, "ALTER TABLE preferences DROP COLUMN hidden_models_json;"),
    (56, """
        DROP TRIGGER session_preparation_closed;
        DROP TRIGGER session_preparation_id_reserved;
        DROP TABLE session_preparations;
        """),
    (55, "DROP TABLE session_working_time_buckets;"),
    (54, "DROP TABLE auxiliary_preview_checkpoints;"),
    (52, """
        DROP TRIGGER execution_run_id_not_reserved;
        DROP TABLE execution_resume_receipts;
        DROP TABLE execution_pauses;
        """),
    (51, "DROP TABLE workspace_tabs; DROP TABLE workspace_tab_revision;"),
    (50, "DROP INDEX execution_runs_queued_after_compaction; DROP INDEX execution_inputs_run;"),
    (49, "DROP INDEX execution_tool_completions_claimed_request; DROP INDEX session_compactions_first_kept_request;"),
    (48, "ALTER TABLE model_settings DROP COLUMN family_explicit;"),
    (47, "ALTER TABLE preferences DROP COLUMN model_favorites_json;"),
    (45, """
        DROP INDEX one_active_execution;
        DROP INDEX one_queued_execution_per_compaction;
        ALTER TABLE execution_runs DROP COLUMN queued_after_compaction;
        CREATE UNIQUE INDEX one_active_execution ON execution_runs(session_id) WHERE outcome IS NULL;
        """),
    (44, "ALTER TABLE preferences DROP COLUMN max_subagent_depth;"),
    (43, "DROP INDEX sessions_snoozed_until; ALTER TABLE sessions DROP COLUMN snoozed_until_ms;"),
    (42, "ALTER TABLE preferences DROP COLUMN source_ignores_json;"),
    (41, "DROP TABLE mcp_servers;"),
    (40, "ALTER TABLE input_decisions DROP COLUMN image_ids_json; DROP TABLE user_images;"),
    (39, "ALTER TABLE preferences DROP COLUMN lan_hosting_enabled;"),
    (38, """
        DROP INDEX sessions_owning_request;
        DROP INDEX execution_tools_subagent_started;
        ALTER TABLE sessions DROP COLUMN owning_request_id;
        """),
    (37, """
        DROP INDEX sessions_children;
        DROP VIEW global_usage_totals;
        DROP VIEW open_usage_totals;
        DROP TABLE closed_usage_totals;
        DROP TABLE closed_session_usage;
        """),
    (36, "DROP TABLE setup_completion;")
  ];

  internal static void RecreateSchema(this TemporaryDatabase database, int version, string changes = "") {
    // Batch fixture writes, then close this connection before any production migration or retry.
    // Foreign keys stay off only while reshaping the fixture so dropping tables cannot cascade.
    var sql = new StringBuilder("PRAGMA foreign_keys = OFF; BEGIN IMMEDIATE;\n");
    foreach ((int source, string reverse) in ReverseAdditions) {
      if (source >= version)
        sql.AppendLine(reverse);
    }
    if (version is 46 or 80)
      sql.AppendLine(RestoreProviderRoute(database, version));
    if (version <= 37)
      sql.AppendLine(RestoreSenderForeignKey(database));
    sql.AppendLine(changes);
    sql.AppendLine(string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {version}; COMMIT;"));
    database.Execute(sql.ToString());
  }

  private static string RestoreSenderForeignKey(TemporaryDatabase database) {
    string inputs = database.SchemaSql("execution_inputs");
    string legacy = inputs.Replace("sender_session_id TEXT,", "sender_session_id TEXT REFERENCES sessions(session_id),",
        StringComparison.Ordinal);
    Assert.NotEqual(inputs, legacy);
    var indexes = database.ReadRows("""
      SELECT sql FROM sqlite_schema WHERE type = 'index' AND tbl_name = 'execution_inputs'
          AND name <> 'execution_inputs_run' AND sql IS NOT NULL;
      """, row => row.GetString(0));
    return $"""
      ALTER TABLE execution_inputs RENAME TO newer_inputs;
      {legacy};
      INSERT INTO execution_inputs SELECT * FROM newer_inputs;
      DROP TABLE newer_inputs;
      {string.Join(";\n", indexes)};
      """;
  }

  private static string RestoreProviderRoute(TemporaryDatabase database, int version) {
    string connections = database.SchemaSql("provider_connections");
    string priorRoutes = version == 46 ? "route IN (0, 1, 2)" : "route IN (0, 1, 2, 3)";
    string legacy = connections.Replace("route IN (0, 1, 2, 3, 4)", priorRoutes, StringComparison.Ordinal);
    Assert.NotEqual(connections, legacy);
    legacy = RemoveOpenCodeGoConstraint(legacy);
    string laterColumns = version == 46 ? """
        ALTER TABLE provider_connections DROP COLUMN credentials_protected;
        ALTER TABLE model_settings DROP COLUMN family_explicit;
        """ : string.Empty;
    return $"""
      DROP TABLE model_settings;
      DROP TABLE provider_connections;
      {legacy};
      {database.SchemaSql("model_settings")};
      {laterColumns}
      """;
  }

  private static string RemoveOpenCodeGoConstraint(string schema) {
    int checkStart = schema.IndexOf("CHECK (route <> 4 OR", StringComparison.Ordinal);
    Assert.True(checkStart >= 0);
    int checkEnd = schema.IndexOf(")),", checkStart, StringComparison.Ordinal);
    Assert.True(checkEnd >= checkStart);
    return schema.Remove(checkStart, checkEnd + 3 - checkStart);
  }
}
