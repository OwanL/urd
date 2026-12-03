using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Context;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

internal sealed partial class SessionStorage {
  internal SessionPreparationStatus PreparePrimary(Guid sessionId, string? requestedDirectory,
      Guid[]? subagentProviders, Func<string?> resolveNewDirectory) {
    byte[] fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
      workingDirectory = requestedDirectory,
      connectionIds = subagentProviders
    }));
    if (database.Read(transaction => ComparePreparation(transaction, sessionId, fingerprint)) is { } retained)
      return retained;

    // Resolve and validate the filesystem path without holding the SQLite gate.
    string? directory = resolveNewDirectory();
    return database.Write(transaction => {
      if (ComparePreparation(transaction, sessionId, fingerprint) is { } existing)
        return existing;

      InsertSession(transaction, sessionId, directory, SessionKind.Primary, null, null, null, subagentProviders);
      database.Execute(transaction, "INSERT INTO session_preparations (session_id, fingerprint) VALUES ($id, $fingerprint);",
          ("$id", sessionId), ("$fingerprint", fingerprint));
      return SessionPreparationStatus.Prepared;
    });
  }

  private SessionPreparationStatus? ComparePreparation(SqliteTransaction transaction, Guid sessionId, byte[] fingerprint) {
    if (ReadPreparation(transaction, sessionId) is { } retained) {
      SessionPreparationStatus status = retained.Status;
      return status == SessionPreparationStatus.Closed || fingerprint.AsSpan().SequenceEqual(retained.Fingerprint)
          ? status : SessionPreparationStatus.Conflict;
    }

    return database.Scalar<bool>(transaction, "SELECT EXISTS(SELECT 1 FROM sessions WHERE session_id = $id);", ("$id", sessionId))
        ? SessionPreparationStatus.Conflict : null;
  }

  internal SessionPreparationStatus? ReadPreparation(Guid sessionId) =>
      database.Read(transaction => ReadPreparation(transaction, sessionId)?.Status);

  // An unaccepted preparation has no entry in discovery or the shared tab arrangement.
  internal bool IsPendingPreparation(Guid sessionId) => ReadPreparation(sessionId) == SessionPreparationStatus.Prepared;

  private PreparationEntry? ReadPreparation(SqliteTransaction transaction, Guid sessionId) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT p.fingerprint, c.session_id IS NOT NULL AS visible
        FROM session_preparations p LEFT JOIN session_creation c ON c.session_id = p.session_id
        WHERE p.session_id = $id;
        """, row => new PreparationEntry(row.IsDBNull(0) ? null : (byte[])row["fingerprint"], row.Bool("visible")),
        ("$id", sessionId));

  // Called only inside the transaction that accepts a new human message.
  internal bool PromotePreparation(SqliteTransaction transaction, Guid sessionId) => database.Execute(transaction, """
      INSERT INTO session_creation (session_id)
      SELECT p.session_id FROM session_preparations p WHERE p.session_id = $id AND p.fingerprint IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM session_creation c WHERE c.session_id = p.session_id);
      """, ("$id", sessionId)) != 0;

  private sealed record PreparationEntry(byte[]? Fingerprint, bool Visible) {
    internal SessionPreparationStatus Status {
      get {
        if (Fingerprint is null)
          return SessionPreparationStatus.Closed;
        return Visible ? SessionPreparationStatus.Visible : SessionPreparationStatus.Prepared;
      }
    }
  }
}
