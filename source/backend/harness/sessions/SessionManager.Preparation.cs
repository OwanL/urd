using Urd.Core.Preferences;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  internal Task<SessionPreparationStatus> PreparePrimaryAsync(Guid sessionId,
      string? workingDirectory, IReadOnlyList<Guid>? connectionIds) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));

    string? requestedDirectory = workingDirectory is null ? null : PreferenceManager.NormalizeWorkingDirectoryPath(workingDirectory);
    Guid[]? providers = PreferenceManager.NormalizeSubagentProviders(connectionIds);
    return registry.RunOpenAsync(() => store.Sessions.PreparePrimary(sessionId, requestedDirectory, providers, () => {
      string? path = requestedDirectory;
      if (path is null && toolCatalog.ProvidesWorkingDirectory)
        path = preferences.Read(fallbackWorkingDirectory).WorkingDirectory;
      string? verifiedDirectory = path is null ? null : PreferenceManager.NormalizeWorkingDirectory(path);
      return toolCatalog.ProvidesWorkingDirectory ? verifiedDirectory : null;
    }));
  }

  internal Task<SessionPreparationStatus?> ReadPreparationAsync(Guid sessionId, CancellationToken cancellation = default) =>
      registry.RunOpenAsync(() => store.Sessions.ReadPreparation(sessionId), cancellation);

  // Called only by the admission that added the discovery entry.
  internal void NotifyPrimaryPromoted(Guid sessionId) => Notify(SessionCreated, sessionId);
}
