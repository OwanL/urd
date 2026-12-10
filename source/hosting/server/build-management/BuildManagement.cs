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
  private readonly BuildHostStateStore? stateStore;
  private readonly BuildRunner? runner;
  private BuildTrialState? pending;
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
    if (!string.IsNullOrEmpty(statePath) && !string.IsNullOrEmpty(buildsRoot) && !string.IsNullOrEmpty(buildId))
      stateStore = new BuildHostStateStore(statePath);
    if (stateStore is not null)
      runner = new BuildRunner(buildsRoot!, sourceRoot ?? "");
  }

  internal async Task<BuildsStatus> StatusAsync() {
    int sessions = await activeSessions();
    lock (gate) {
      BuildHostState state = stateStore?.Read() ?? new BuildHostState();
      // The running child is the current build for clients, even before it is kept.
      string? current = stateStore is null ? null : buildId;
      string? previous = state.ActiveTrial?.PreviousBuildId ?? state.PreviousBuildId;
      return new BuildsStatus(stateStore is not null, current, DatabaseSchema.CurrentVersion,
          stateStore is null ? null : buildsRoot, stateStore is null ? null : sourceRoot, sessions,
          BuildTrial.FromState(state.ActiveTrial), state.LastOutcome, runner?.Snapshot() ?? BuildJobSnapshot.Idle,
          stateStore is null ? [] : BuildCatalog.ListBuilds(buildsRoot!, current, previous, supervisorBuildId));
    }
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

  internal async Task<IResult> ConfirmAsync() {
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
        if (trial is null || !CanDecide(trial)) {
          error = Error(409, "There is no confirmable trial for this server.");
          return state;
        }
        backup = trial.DbBackupPath;
        cookieBackup = trial.CookieBackup;
        return state with {
          CurrentBuildId = trial.CandidateBuildId,
          PreviousBuildId = trial.PreviousBuildId,
          ActiveTrial = null,
          LastOutcome = new BuildSwitchOutcome(trial.AttemptId, trial.CandidateBuildId, trial.PreviousBuildId,
              "promoted", "Confirmed by user", DateTimeOffset.UtcNow, null)
        };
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
