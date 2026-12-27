using System.Diagnostics;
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
      mcpCredentialsSupported = true, // Platform capability; credentialStorage reports current availability.
      status.Supervised, status.CurrentBuildId, trial = status.Trial?.CandidateBuildId,
      logAvailable = log.Available, log.Omitted
    };
  }

  [Command("logs", "Count retained server events and list the latest 50. Use --summary for counts only. " +
      "--since accepts 24h, 7d (s/m/h/d/w), build (supervised readiness), lifetime (server process start), " +
      "or an inclusive ISO timestamp. --until is exclusive and defaults to now. Durations end at --until. " +
      "Include a timezone, e.g. --since 2026-12-19T06:00+13:00 --until 2026-12-19T08:00+13:00.")]
  public object Logs(string? since = null, string? until = null, bool summary = false) {
    DateTimeOffset? readyAt = since == "build" ? builds.ReadCurrentBuildReadyAt() : null;
    DateTimeOffset startup = since == "lifetime" ? ServerStartedAt() : default;
    var window = LogWindow.Parse(since, until, DateTimeOffset.UtcNow, readyAt, startup);
    ProfileLog log = ProfileLog.Read(root, window, summary);
    return new {
      window.Since, window.Until, log.Available, log.OldestAvailable, log.Incomplete, log.Omitted,
      log.Total, log.Counts, events = summary ? null : log.Events
    };
  }

  private static DateTimeOffset ServerStartedAt() {
    using var server = Process.GetCurrentProcess();
    return server.StartTime.ToUniversalTime();
  }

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
