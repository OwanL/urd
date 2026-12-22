using System.Text.Json;

namespace Urd.Server;

internal static class SqlCommand {
  internal const string Help = """
      Usage: urd sql [--cache | --instructions] [--tables | --schema [table] | <query>] [--data-root <absolute directory>]
      Read one SQLite query from an argument or redirected stdin. Requires a running profile.
      Default: profile history and settings. --cache: transcript rendering. --instructions: indexed paths.
      Caches are unavailable until Urd creates them. Use --tables or --schema [table] with either selector.
      JSON: version, columns, rows. Blobs use {"base64":"…"}. Limits: 16 KiB request, 64 KiB reply, 500 rows.
      Raw data includes other chats and stored credentials, possibly plaintext. Nothing is decrypted.
      Bash inputs and results can enter chat history and model context. Select only the fields you need.

      urd sql --tables
      urd sql --schema execution_tools
      urd sql 'SELECT session_id, title FROM session_creation LEFT JOIN session_prepass_title USING (session_id) ORDER BY ordinal DESC LIMIT 10'
      urd sql 'SELECT name, error FROM execution_tools WHERE error IS NOT NULL ORDER BY ended_at DESC LIMIT 5'
      urd sql --cache 'SELECT count(*) AS packs FROM packs'
      urd sql --instructions 'SELECT count(*) AS paths FROM resource_paths'

      In Urd Bash, sql defaults to the invoking profile. Quote the query so SQLite binds $session
      to the current chat or agent ID instead of Bash expanding it.
      Recent human prompts in the current history (closing a chat deletes its details):
      urd sql <<'SQL'
      SELECT m.ordinal, CAST(d.original_text_utf8 AS TEXT) AS prompt
      FROM execution_messages m
      JOIN sessions s USING (session_id, history_revision)
      JOIN execution_inputs i USING (session_id, input_id)
      JOIN input_decisions d USING (session_id, input_id)
      WHERE m.session_id = $session AND m.role = 0 AND i.provenance = 0
      ORDER BY m.ordinal DESC LIMIT 5;
      SQL
      """;

  internal static async Task<int> RunAsync(string[] args, string? root, TextWriter output, TextWriter error,
      TextReader? input = null) {
    if (args is ["--help" or "-h"]) {
      await output.WriteLineAsync(Help);
      return 0;
    }
    int Fail(string message, int exit = 2) {
      error.WriteLine(message);
      return exit;
    }
    if (root is null || !Path.IsPathFullyQualified(root))
      return Fail("SQL requires an absolute profile directory. Append --data-root <absolute directory>.");
    if (!ProfileDiscovery.Supported)
      return Fail("Profile SQL is unavailable on this platform.", 1);

    string target = "profile";
    if (args is ["--cache" or "--instructions", ..]) {
      target = args[0][2..];
      args = args[1..];
    }
    if (input is not null) {
      char[] buffer = new char[ProfileDiscovery.MaximumRequest + 1];
      int length = await input.ReadBlockAsync(buffer.AsMemory());
      if (length > 0 && args.Length != 0)
        return Fail("Provide SQL as an argument or on stdin, not both.");
      if (length > 0)
        args = [new string(buffer, 0, length)];
    }
    const string schema = "SELECT type, name, sql FROM sqlite_schema WHERE sql IS NOT NULL";
    string? query = args switch {
      ["--tables"] => "SELECT type, name FROM sqlite_schema WHERE type IN ('table', 'view') ORDER BY name",
      ["--schema"] => schema + " ORDER BY name",
      ["--schema", var name] when name.Length > 0 && !name.StartsWith("--", StringComparison.Ordinal) =>
          schema + " AND tbl_name = $table COLLATE NOCASE ORDER BY name",
      [var text] when !text.StartsWith("--", StringComparison.Ordinal) || text.Contains('\n') => text,
      _ => null
    };
    if (string.IsNullOrWhiteSpace(query) || query.Contains('\0'))
      return Fail("Expected one query, --tables or --schema [table]. See urd sql --help.");
    string? inherited = Environment.GetEnvironmentVariable(ProfileCommand.RootVariable);
    string session = inherited is not null && Path.IsPathFullyQualified(inherited) && ProfileChannel.SameDirectory(root, inherited)
        ? Environment.GetEnvironmentVariable("URD_SESSION_ID") ?? "" : "";
    string[] request = ["sql", target, query, session, args.Length == 2 ? args[1] : ""];
    if (JsonSerializer.SerializeToUtf8Bytes(request).Length > ProfileDiscovery.MaximumRequest)
      return Fail("SQL request exceeds 16 KiB after JSON encoding. Shorten the query.", 1);
    var response = await ProfileDiscovery.QueryAsync(root, request);
    if (response?.Result is not { } result)
      return Fail("Could not verify the selected profile. Check that Urd is running with SQL support.", 1);
    using var reply = JsonDocument.Parse(result);
    if (reply.RootElement.TryGetProperty("Error", out var message))
      return Fail(message.GetString()!, 1);
    await output.WriteLineAsync(FormatResult(reply.RootElement));
    return 0;
  }

  // Keep the profile protocol stable when the CLI and server come from different builds.
  private static string FormatResult(JsonElement result) => JsonSerializer.Serialize(new {
    version = result.GetProperty("Version"),
    columns = result.GetProperty("Columns"),
    rows = result.GetProperty("Rows").EnumerateArray().Select(row => row.EnumerateArray().Select(FormatCell))
  });

  private static object FormatCell(JsonElement cell) => cell.ValueKind == JsonValueKind.Object
      ? new { base64 = cell.GetProperty("Base64").GetBytesFromBase64() } : cell;
}
