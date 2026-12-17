using System.Diagnostics;
using System.Globalization;
using Urd.Core.Storage;

namespace Urd.Server;

// Coordinates in-process requests with the supervisor's durable trial state.
internal sealed class BuildManagement : IAsyncDisposable {
  private readonly object gate = new();
  private readonly string dataRoot;
  private readonly Func<Task<int>> activeSessions;
  private readonly Action requestShutdown;
  private readonly string? buildsRoot;
  private readonly string? sourceRoot;
  private readonly string? buildId;
  private readonly string? attemptId;
  private readonly string? supervisorBuildId;
  private readonly string? statePath;
  private readonly BuildHostStateStore? stateStore;
  private readonly BuildRunner? runner;
  private BuildTrialState? pending;
  private int requestedExit;
  private bool stopping;
  private bool rollingBack;

  internal BuildManagement(string dataRoot, Func<Task<int>> activeSessions, Action requestShutdown)
      : this(dataRoot, activeSessions, requestShutdown, SupervisedStatePath(),
          Environment.GetEnvironmentVariable(BuildHostProtocol.BuildsRoot), Environment.GetEnvironmentVariable(BuildHostProtocol.SourceRoot),
          Environment.GetEnvironmentVariable(BuildHostProtocol.BuildId), Environment.GetEnvironmentVariable(BuildHostProtocol.AttemptId),
          Environment.GetEnvironmentVariable(BuildHostProtocol.SupervisorBuildId)) { }

  internal BuildManagement(string dataRoot, Func<Task<int>> activeSessions, Action requestShutdown, string? statePath,
      string? buildsRoot, string? sourceRoot, string? buildId, string? attemptId, string? supervisorBuildId) {
    this.dataRoot = dataRoot;
    this.activeSessions = activeSessions;
    this.requestShutdown = requestShutdown;
    this.buildsRoot = buildsRoot;
    this.sourceRoot = sourceRoot;
    this.buildId = buildId;
    this.attemptId = attemptId;
    this.supervisorBuildId = supervisorBuildId;
    this.statePath = statePath;
    if (!string.IsNullOrEmpty(statePath) && !string.IsNullOrEmpty(buildsRoot) && !string.IsNullOrEmpty(buildId))
      stateStore = new BuildHostStateStore(statePath);
    if (stateStore is not null)
      runner = new BuildRunner(buildsRoot!, sourceRoot ?? "");
  }

  internal async Task<BuildsStatus> StatusAsync() {
    int sessions = await activeSessions();
    lock (gate)
      return StatusLocked(sessions, stateStore?.Read() ?? new BuildHostState());
  }

  private BuildsStatus StatusLocked(int sessions, BuildHostState state) {
    bool supervised = stateStore is not null;
    // The running child is the current build for clients, even before it is kept.
    string? current = supervised ? buildId : null;
    string? previous = state.ActiveTrial?.PreviousBuildId ?? state.PreviousBuildId;
    BuildEntry[] entries = !supervised ? [] : BuildCatalog.ListBuilds(buildsRoot!, current, previous, supervisorBuildId)
        .Select(entry => entry with { CanDelete = CanDeleteBuild(entry.BuildId, state) }).ToArray();
    return new BuildsStatus(supervised, current, DatabaseSchema.CurrentVersion,
        supervised ? buildsRoot : null, supervised ? sourceRoot : null, sessions,
        BuildTrial.FromState(state.ActiveTrial), state.LastOutcome, runner?.Snapshot() ?? BuildJobSnapshot.Idle, entries);
  }

  internal IResult StartBuild() {
    lock (gate) {
      if (stateStore is null || runner is null || string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
        return Error(400, "Build source is unavailable.");
      if (stopping || stateStore.Read().ActiveTrial is not null)
        return Error(409, "A build switch is in progress.");
      if (!runner.TryStart(out BuildJobSnapshot snapshot))
        return Error(409, "A build is already running.");
      return Results.Json(snapshot, statusCode: 202);
    }
  }

  internal IResult Switch(string? target) {
    lock (gate) {
      if (stateStore is null)
        return Error(400, "This server is not supervised.");
      if (string.IsNullOrWhiteSpace(target))
        return Error(400, "A build ID is required.");
      BuildHostState state = stateStore.Read();
      if (stopping || state.ActiveTrial is not null || runner?.IsRunning() == true)
        return Error(409, "A build or switch is already in progress.");
      if (state.CurrentBuildId is null || state.CurrentBuildId != buildId)
        return Error(409, "This server is not the current build.");
      if (target == state.CurrentBuildId || target == buildId)
        return Error(400, "The selected build is already running.");
      if (BuildCatalog.ResolveBuildDirectory(buildsRoot!, target) is null)
        return Error(400, "The selected build is invalid.");
      BuildEntry? entry = BuildCatalog.ListBuilds(buildsRoot!, state.CurrentBuildId, state.PreviousBuildId,
          supervisorBuildId).FirstOrDefault(item => item.BuildId == target);
      if (entry is null || !entry.SchemaCompatible)
        return Error(400, "The selected build is not compatible with this profile.");
      string id = Guid.NewGuid().ToString("N");
      string backupPath = Path.Combine(dataRoot, "host-backups", id + ".sqlite");
      pending = new BuildTrialState(id, target, state.CurrentBuildId, DateTimeOffset.UtcNow, null, null, null,
          BuildHostProtocol.Pending, backupPath);
      stopping = true;
      requestShutdown();
      return Results.Json(new { status = "switching", targetBuildId = target, attemptId = id }, statusCode: 202);
    }
  }

  internal async Task<IResult> DeleteAsync(string target) {
    if (stateStore is null || runner is null)
      return Error(400, "This server is not supervised.");
    int sessions = await activeSessions();
    lock (gate) {
      BuildHostState state = stateStore.Read();
      if (stopping || state.ActiveTrial is not null || state.CurrentBuildId != buildId)
        return Error(409, "A build switch is in progress.");
      try {
        // Share the build-job lock even when another profile starts the build.
        using FileStream? lease = runner.TryAcquireLease();
        if (lease is null)
          return Error(409, "The builds folder is busy.");
        if (BuildCatalog.ResolveBuildDirectory(buildsRoot!, target) is not { } directory ||
            !Directory.EnumerateDirectories(buildsRoot!).Select(Path.GetFileName).Contains(target, StringComparer.Ordinal))
          return Error(404, "The selected build was not found.");
        if (!CanDeleteBuild(target, state))
          return Error(409, "The selected build is in use and cannot be deleted.");
        Directory.Delete(directory, recursive: true);
      } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
        return Error(500, "Could not delete the selected build.");
      }
      return Results.Ok(StatusLocked(sessions, state));
    }
  }

  private bool CanDeleteBuild(string id, BuildHostState state) {
    if (string.Equals(id, buildId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, state.CurrentBuildId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, supervisorBuildId, StringComparison.OrdinalIgnoreCase))
      return false;
    string directory = Path.Combine(buildsRoot!, id);
    return !ContainsPath(directory, dataRoot) && !ContainsPath(directory, sourceRoot) && !ContainsPath(directory, statePath);
  }

  private static bool ContainsPath(string directory, string? path) {
    if (string.IsNullOrEmpty(path))
      return false;
    string relative = Path.GetRelativePath(directory, path);
    return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
  }

  internal bool Portable { get; init; }
  internal string? StopId { get; private set; }

  internal string? StopPortable() {
    lock (gate) {
      if (!Portable || stateStore is not null || stopping)
        return null;
      StopId = Guid.NewGuid().ToString("N");
      stopping = true;
      requestShutdown();
      return StopId;
    }
  }

  internal async Task<string?> ApplyAsync(string[] args) {
    if (args is ["keep", var keep]) {
      IResult result = await ConfirmAsync(keep);
      return result is IStatusCodeHttpResult { StatusCode: 200 } ? keep : null;
    }
    lock (gate) {
      if (stateStore is null || stopping || runner?.IsRunning() == true)
        return null;
      if (args is ["switch", var target]) {
        Switch(target);
        return pending?.AttemptId;
      }
      BuildHostState state = stateStore.Read();
      if (args is ["rollback", var attempt] && attempt == attemptId) {
        Rollback();
        return rollingBack ? attempt : null;
      }
      if (args is not ["stop" or "restart"])
        return null;
      if (state.ActiveTrial is { } trial) {
        if (!CanDecide(trial) || state.CurrentBuildId != trial.PreviousBuildId)
          return null;
        Rollback();
        if (!rollingBack)
          return null;
      } else {
        if (state.CurrentBuildId != buildId)
          return null;
        stopping = true;
        requestShutdown();
      }
      requestedExit = args[0] == "stop" ? BuildHostProtocol.StopRequestedExitCode : BuildHostProtocol.RestartRequestedExitCode;
      return args[0] == "restart" ? state.CurrentBuildId : buildId;
    }
  }

  internal Task<IResult> ConfirmAsync() => ConfirmAsync(null);

  private async Task<IResult> ConfirmAsync(string? expectedAttempt) {
    string? backup = null;
    BuildCookieBackup? cookieBackup = null;
    IResult? error = null;
    lock (gate) {
      if (stateStore is null)
        return Error(400, "This server is not supervised.");
      if (stopping)
        return Error(409, "Shutdown is already in progress.");
      stateStore.Update(state => {
        BuildTrialState? trial = state.ActiveTrial;
        if (trial is null || !CanDecide(trial) || (expectedAttempt is not null && trial.AttemptId != expectedAttempt)) {
          error = Error(409, "There is no confirmable trial for this server.");
          return state;
        }
        backup = trial.DbBackupPath;
        cookieBackup = trial.CookieBackup;
        return state.Promote(trial);
      });
    }
    if (error is not null)
      return error;
    BuildHostRestore.TryDeleteBackup(backup, cookieBackup);
    return Results.Ok(await StatusAsync());
  }

  internal IResult Rollback() {
    lock (gate) {
      if (stateStore is null)
        return Error(400, "This server is not supervised.");
      if (stopping)
        return Error(409, "Shutdown is already in progress.");
      string? target = null;
      stateStore.Update(state => {
        BuildTrialState? trial = state.ActiveTrial;
        if (trial is null || !CanDecide(trial))
          return state;
        target = trial.PreviousBuildId;
        return state with { ActiveTrial = trial with { Phase = BuildHostProtocol.RollingBack } };
      });
      if (target is null)
        return Error(409, "There is no rollbackable trial for this server.");
      rollingBack = true;
      stopping = true;
      requestShutdown();
      return Results.Json(new { status = "rolling-back", targetBuildId = target }, statusCode: 202);
    }
  }

  // Called only after sessions and listeners have drained, while the store is still open.
  internal int FinishShutdown(UrdStore store) {
    lock (gate) {
      if (requestedExit != 0)
        return requestedExit;
      if (rollingBack)
        return BuildHostProtocol.RollbackRequestedExitCode;
      if (pending is null || stateStore is null)
        return 0;
      BuildHostRestore.EnsureBackupDirectory(pending.DbBackupPath);
      store.BackupTo(pending.DbBackupPath);
      BuildCookieBackup cookieBackup;
      try {
        cookieBackup = BuildHostRestore.CaptureCookies(dataRoot, BuildHostRestore.CookieBackupPath(pending.DbBackupPath));
      } catch {
        BuildHostRestore.TryDeleteBackup(pending.DbBackupPath, null);
        throw;
      }
      BuildTrialState readyTrial = pending with { CookieBackup = cookieBackup };
      bool published = false;
      stateStore.Update(state => {
        if (state.ActiveTrial is not null || state.CurrentBuildId != readyTrial.PreviousBuildId)
          return state;
        published = true;
        return state with { ActiveTrial = readyTrial };
      });
      if (!published) {
        BuildHostRestore.TryDeleteBackup(readyTrial.DbBackupPath, readyTrial.CookieBackup);
        throw new InvalidOperationException("Build state changed before the switch could be published.");
      }
      return BuildHostProtocol.SwitchRequestedExitCode;
    }
  }

  private bool CanDecide(BuildTrialState trial) => trial.AttemptId == attemptId && trial.CandidateBuildId == buildId &&
      trial.Phase == BuildHostProtocol.AwaitingConfirmation && trial.DeadlineUtc > DateTimeOffset.UtcNow;

  private static string? SupervisedStatePath() {
    string? path = Environment.GetEnvironmentVariable(BuildHostProtocol.State);
    if (string.IsNullOrEmpty(path) || !File.Exists(path) ||
        !int.TryParse(Environment.GetEnvironmentVariable(BuildHostProtocol.Pid), NumberStyles.None,
            CultureInfo.InvariantCulture, out int pid) || pid <= 1 || pid == Environment.ProcessId)
      return null;
    try {
      using Process host = Process.GetProcessById(pid);
      return host.HasExited ? null : path;
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
      return null;
    }
  }

  private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

  public async ValueTask DisposeAsync() {
    if (runner is not null)
      await runner.DisposeAsync();
  }
}
