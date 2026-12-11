using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class Schema36UpgradeSmokeTests {
  [Fact]
  public void OpeningHistoricalSchema36UpgradesAndPreservesTheProfile() {
    using var database = new TemporaryDatabase();
    Guid session = Guid.NewGuid(), input = Guid.NewGuid(), run = Guid.NewGuid();
    Guid request = Guid.NewGuid(), response = Guid.NewGuid(), provider = Guid.NewGuid();
    const string prompt = "A synthetic prompt.";
    const string answer = "A synthetic reply.";
    const string endpoint = "https://schema-36.example.invalid/v1/";
    const string model = "fixture-model";
    const string timestamp = "2026-11-20T00:00:00.000Z";
    // The seed uses schema-36 columns and JSON, not current writers, and contains no credentials.
    string selection = $$"""
        {"Connection":{"Id":"{{provider:D}}","Name":"Fixture provider","Route":2,"Api":0,
        "Endpoint":"{{endpoint}}","Authentication":0},"ModelId":"{{model}}","ReasoningEffort":null,
        "Family":1,"SupportsImages":true,"ContextWindow":32768}
        """;
    using Stream schema = typeof(Schema36UpgradeSmokeTests).Assembly.GetManifestResourceStream("Urd.Backend.Tests.Schema36.sql")
        ?? throw new InvalidOperationException("The historical schema 36 fixture is missing.");
    using var reader = new StreamReader(schema);
    // Build the historical fixture atomically; the production upgrade still runs separately.
    database.Execute("PRAGMA foreign_keys = ON; BEGIN;\n" + reader.ReadToEnd() + "\n" + $$"""
      INSERT INTO preferences (singleton, compaction_trigger_token_count) VALUES (1, 4096);
      INSERT INTO provider_connections
          (connection_id, name, route, api, endpoint, authentication, generation, credential_version, disconnecting)
      VALUES ('{{provider:D}}', 'Fixture provider', 2, 0, '{{endpoint}}', 0, 0, 0, 0);
      INSERT INTO model_settings (connection_id, model_id, family, supports_images, context_window)
      VALUES ('{{provider:D}}', '{{model}}', 1, 1, 32768);
      INSERT INTO sessions (session_id, history_revision) VALUES ('{{session:D}}', 0);
      INSERT INTO session_creation (session_id) VALUES ('{{session:D}}');
      INSERT INTO input_decisions
          (session_id, input_id, expected_history_revision, original_text_utf8, decision, run_id, llm_selection_json)
      VALUES ('{{session:D}}', '{{input:D}}', 0, CAST('{{prompt}}' AS BLOB), 1, '{{run:D}}', '{{selection}}');
      INSERT INTO execution_runs (session_id, run_id, history_revision, input_id, outcome, created_at)
      VALUES ('{{session:D}}', '{{run:D}}', 0, '{{input:D}}', 0, '{{timestamp}}');
      INSERT INTO execution_requests (request_id, run_id, response_id, next_chunk_index, response_final, outcome)
      VALUES ('{{request:D}}', '{{run:D}}', '{{response:D}}', 1, 1, 0);
      INSERT INTO execution_inputs (session_id, input_id, run_id, request_id, outcome)
      VALUES ('{{session:D}}', '{{input:D}}', '{{run:D}}', '{{request:D}}', 0);
      INSERT INTO execution_output (request_id, chunk_index, text_utf8, is_final)
      VALUES ('{{request:D}}', 0, CAST('{{answer}}' AS BLOB), 1);
      INSERT INTO execution_messages
          (session_id, history_revision, run_id, role, message_id, input_id, request_id, end_chunk_index, created_at, layout_weight)
      VALUES ('{{session:D}}', 0, '{{run:D}}', 0, '{{input:D}}', '{{input:D}}', '{{request:D}}', NULL, '{{timestamp}}',
              256 + length(CAST('{{prompt}}' AS BLOB))),
             ('{{session:D}}', 0, '{{run:D}}', 1, '{{response:D}}', NULL, '{{request:D}}', 1, '{{timestamp}}',
              256 + length(CAST('{{answer}}' AS BLOB)));
      COMMIT;
      """);
    Assert.Equal(36L, database.Scalar("PRAGMA user_version;")); // raw-sql: prove the source is still at the historical baseline

    using UrdStore upgraded = UrdStore.Open(database.Path);
    using var fresh = new TemporaryDatabase();
    using UrdStore current = UrdStore.Open(fresh.Path);
    Assert.Equal(fresh.Scalar("PRAGMA user_version;"), database.Scalar("PRAGMA user_version;")); // raw-sql: startup must reach the same version as a fresh profile
    Assert.Null(database.Scalar("PRAGMA foreign_key_check;")); // raw-sql: rebuilt tables must preserve foreign key integrity
    Assert.True(upgraded.IsSetupComplete());
    Assert.Equal(4096, new PreferenceManager(upgraded).Read().CompactionTriggerTokenCount);
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));

    var connection = new ProviderConnection(provider, "Fixture provider", ProviderRoute.Custom,
        LlmApi.OpenAIResponses, new Uri(endpoint), AuthenticationMethod.None);
    Assert.Equal(connection, Assert.Single(upgraded.Providers.List()));
    Assert.Equal(new ModelSettings(provider, model, ModelFamily.Anthropic, true, 32768),
        Assert.Single(upgraded.ModelSettings.List(provider)));

    var receipt = Assert.IsType<UserMessageReceipt>(upgraded.UserMessages.ReadReceipt(session, input));
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    Assert.Equal(run, receipt.ExecutionId);
    Assert.Equal(prompt, receipt.Submission.Text);
    Assert.Equal(new LlmSelection(connection, model, null, ModelFamily.Anthropic, true, 32768), receipt.Submission.LlmSelection);
    Assert.Equal(new StoredDelivery(input, run, request, ExecutionOutcome.Completed), Assert.Single(StoredDeliveries.Read(database)));

    TranscriptHistoryPage history = upgraded.History.Read(session, new(TranscriptHistoryMode.Latest, 0));
    Assert.Collection(history.Entries,
        entry => Assert.Equal(new TranscriptEntryRef(run, input, TranscriptEntryKind.User, 0), entry.Entry),
        entry => {
          Assert.Equal(new TranscriptEntryRef(run, response, TranscriptEntryKind.Text, 0), entry.Entry);
          var text = Assert.IsType<TranscriptTextFacts>(entry.Text);
          Assert.Equal(answer, upgraded.Content.Read(session, text.From).Text);
        });
    Assert.Equal(new SessionExecutionResult(run, ExecutionOutcome.Completed), Assert.Single(history.Settlements));
  }
}
