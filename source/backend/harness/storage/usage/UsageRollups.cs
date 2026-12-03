namespace Urd.Core.Storage;

// Local attribution and strict descendant totals are separate so a helper's own cost stays distinct.
internal static class UsageRollups {
  private const string Columns = "cost_nano_usd, requests, priced_requests, estimated_requests, unknown_requests, active_requests";

  internal static readonly string Schema = $$"""
      CREATE TABLE session_usage_rollups (
          session_id TEXT NOT NULL,
          descendants INTEGER NOT NULL CHECK (descendants IN (0, 1)),
          cost_nano_usd INTEGER NOT NULL CHECK (cost_nano_usd >= 0),
          requests INTEGER NOT NULL CHECK (requests >= 0),
          priced_requests INTEGER NOT NULL CHECK (priced_requests BETWEEN 0 AND requests),
          estimated_requests INTEGER NOT NULL CHECK (estimated_requests BETWEEN 0 AND requests),
          unknown_requests INTEGER NOT NULL CHECK (unknown_requests BETWEEN 0 AND requests),
          active_requests INTEGER NOT NULL CHECK (active_requests BETWEEN 0 AND requests),
          PRIMARY KEY (session_id, descendants)
      ) STRICT, WITHOUT ROWID;
      CREATE INDEX empty_usage_rollups ON session_usage_rollups (requests) WHERE requests = 0;

      CREATE TRIGGER usage_rollup_insert AFTER INSERT ON usage_requests WHEN NEW.session_id IS NOT NULL BEGIN
        {{Apply("NEW.session_id", $"SELECT {Contribution("NEW")}")}}
      END;
      CREATE TRIGGER usage_rollup_immutable_attribution BEFORE UPDATE OF session_id ON usage_requests
      WHEN OLD.session_id IS NOT NEW.session_id BEGIN
        SELECT RAISE(ABORT, 'usage request session attribution cannot change');
      END;
      CREATE TRIGGER usage_rollup_update AFTER UPDATE OF cost_nano_usd, is_estimate, problem, finished_at ON usage_requests
      WHEN NEW.session_id IS NOT NULL BEGIN
        {{Apply("NEW.session_id", $$"""
          SELECT {{MapColumns(column => $"next.{column} - prior.{column}")}}
          FROM (SELECT {{Contribution("NEW")}}) next CROSS JOIN (SELECT {{Contribution("OLD")}}) prior
          """)}}
      END;
      CREATE TRIGGER usage_rollup_delete AFTER DELETE ON usage_requests WHEN OLD.session_id IS NOT NULL BEGIN
        {{Apply("OLD.session_id", $"SELECT {MapColumns(column => $"-{column}")} FROM (SELECT {Contribution("OLD")})")}}
        DELETE FROM session_usage_rollups WHERE requests = 0;
      END;
      -- A ledger request can carry an ID before a session exists. Creating a helper attaches those local totals.
      CREATE TRIGGER usage_rollup_attach AFTER INSERT ON sessions WHEN NEW.parent_session_id IS NOT NULL BEGIN
        {{Apply("NEW.parent_session_id", $$"""
          SELECT {{Columns}} FROM session_usage_rollups WHERE session_id = NEW.session_id AND descendants = 0
          """, initialScope: 1)}}
      END;
      """;

  // Backfill reads almost every attributed row. The time index would scatter table reads by session.
  internal static readonly string Backfill = $$"""
      INSERT INTO session_usage_rollups (session_id, descendants, {{Columns}})
      SELECT session_id, 0, {{MapColumns(column => $"SUM({column})")}}
      FROM (SELECT session_id, {{Contribution("u")}} FROM usage_requests u NOT INDEXED WHERE session_id IS NOT NULL)
      GROUP BY session_id;

      WITH RECURSIVE ancestry(local_id, ancestor_id) AS (
        SELECT local.session_id, s.parent_session_id
        FROM session_usage_rollups local JOIN sessions s USING (session_id)
        WHERE local.descendants = 0 AND s.parent_session_id IS NOT NULL
        UNION ALL
        SELECT a.local_id, s.parent_session_id FROM ancestry a JOIN sessions s ON s.session_id = a.ancestor_id
        WHERE s.parent_session_id IS NOT NULL
      )
      INSERT INTO session_usage_rollups (session_id, descendants, {{Columns}})
      SELECT ancestor_id, 1, {{MapColumns(column => $"SUM(local.{column})")}}
      FROM ancestry JOIN session_usage_rollups local ON local.session_id = local_id AND local.descendants = 0
      GROUP BY ancestor_id;
      """;

  // The predicates match open_usage_totals, plus priced requests distinguish no quote from a zero quote.
  private static string Contribution(string row) => $"""
      COALESCE({row}.cost_nano_usd, 0) AS cost_nano_usd, 1 AS requests,
      {row}.cost_nano_usd IS NOT NULL AS priced_requests, {row}.is_estimate AS estimated_requests,
      ({row}.cost_nano_usd IS NULL OR {row}.problem IS NOT NULL) AS unknown_requests,
      {row}.finished_at IS NULL AS active_requests
      """;

  private static string Apply(string session, string delta, int initialScope = 0) => $$"""
      INSERT INTO session_usage_rollups (session_id, descendants, {{Columns}})
      WITH RECURSIVE scopes(session_id, descendants) AS (
        SELECT {{session}}, {{initialScope}}
        UNION ALL
        SELECT s.parent_session_id, 1 FROM scopes JOIN sessions s USING (session_id)
        WHERE s.parent_session_id IS NOT NULL
      ), delta({{Columns}}) AS ({{delta}})
      SELECT scopes.session_id, scopes.descendants,
          {{MapColumns(column => $"COALESCE(prior.{column}, 0) + delta.{column}")}}
      FROM delta CROSS JOIN scopes LEFT JOIN session_usage_rollups prior USING (session_id, descendants)
      WHERE {{MapColumns(column => $"delta.{column} <> 0", " OR ")}}
      ON CONFLICT (session_id, descendants) DO UPDATE SET {{MapColumns(column => $"{column} = excluded.{column}")}};
      """;

  private static string MapColumns(Func<string, string> map, string separator = ", ") =>
      string.Join(separator, Columns.Split(", ").Select(map));
}
