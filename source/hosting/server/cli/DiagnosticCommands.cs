using Urd.Core.Storage;

namespace Urd.Server;

internal sealed class DiagnosticCommands(string root, Uri origin, BuildManagement builds, UrdStore store, ProfileSecrets secrets) {
  [Command("status", "Print the verified URL. Use --verbose for profile, setup, credential storage, trial and log status.")]
  public async Task<object> Status(bool verbose = false) {
    // The client handles plain status directly from the verified greeting.
    if (!verbose)
      throw new CliException("Expected status --verbose.");
    ProfileLog log = ProfileLog.Read(root);
    BuildsStatus status = await builds.StatusAsync();
    return new {
      origin = origin.GetLeftPart(UriPartial.Authority), dataRoot = root,
      serverVersion = CliVersion.Value, protocol = ProfileDiscovery.Version,
      setup = store.ReadSetupStatus(), credentialStorage = secrets.Status.State,
      mcpCredentialsSupported = OperatingSystem.IsWindows(),
      status.Supervised, status.CurrentBuildId, trial = status.Trial?.CandidateBuildId,
      logAvailable = log.Available, log.Omitted
    };
  }

  [Command("logs", "List recent server events without raw log contents.")]
  public ProfileLog Logs() => ProfileLog.Read(root);

  [Command("builds", "List installed builds and the active trial.")]
  public async Task<object> Builds() {
    // BuildJob and LastOutcome contain raw logs. Only expose build identities and compatibility.
    BuildsStatus status = await builds.StatusAsync();
    return new {
      status.Supervised, status.CurrentBuildId, status.CurrentSchemaVersion,
      trial = status.Trial?.CandidateBuildId, attemptId = status.Trial?.AttemptId,
      builds = status.Builds.Take(100).Select(entry => new {
        entry.BuildId, entry.IsCurrent, entry.IsPrevious, entry.SchemaCompatible
      }),
      omitted = Math.Max(0, status.Builds.Count - 100)
    };
  }
}
