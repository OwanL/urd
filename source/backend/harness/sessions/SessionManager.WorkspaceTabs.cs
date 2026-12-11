using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
#pragma warning disable S3264 // Each subscriber is isolated from session settlement and other subscribers.
  internal event Action<Guid, long>? WorkspaceTabReturned;
#pragma warning restore S3264

  internal void ReturnWorkspaceTab(Guid sessionId) {
    long? revision;
    try {
      revision = store.WorkspaceTabs.ReturnToEnd(sessionId);
    } catch (SqliteException failure) {
      Trace.TraceWarning("Could not return workspace tab for session {0}: {1}", sessionId, failure);
      return;
    }
    if (revision is not { } changed || WorkspaceTabReturned is not { } observers)
      return;
    foreach (Action<Guid, long> observer in observers.GetInvocationList().Cast<Action<Guid, long>>()) {
      try {
        observer(sessionId, changed);
      } catch {
        // A subscriber cannot disrupt settlement or prevent delivery to other subscribers.
      }
    }
  }
}
