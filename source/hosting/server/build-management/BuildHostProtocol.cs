namespace Urd.Server;

internal static class BuildHostProtocol {
  internal const int StopRequestedExitCode = 44;
  internal const int RestartRequestedExitCode = 45;
  internal const string Generation = "URD_HOST_GENERATION";
  internal const int SwitchRequestedExitCode = 42;
  internal const int RollbackRequestedExitCode = 43;

  internal const string State = "URD_HOST_STATE";
  internal const string BuildsRoot = "URD_HOST_BUILDS_ROOT";
  internal const string SourceRoot = "URD_HOST_SOURCE_ROOT";
  internal const string BuildId = "URD_HOST_BUILD_ID";
  internal const string AttemptId = "URD_HOST_ATTEMPT_ID";
  internal const string SupervisorBuildId = "URD_HOST_SUPERVISOR_BUILD_ID";
  internal const string Pid = "URD_HOST_PID";

  internal const string Pending = "pending";
  internal const string Starting = "starting";
  internal const string AwaitingConfirmation = "awaiting-confirmation";
  internal const string Confirmed = "confirmed";
  internal const string RollingBack = "rolling-back";
}

internal sealed record BuildHostState(string? CurrentBuildId = null, string? PreviousBuildId = null,
    BuildTrialState? ActiveTrial = null, BuildSwitchOutcome? LastOutcome = null, DateTimeOffset? CurrentBuildReadyAtUtc = null) {
  internal BuildHostState Promote(BuildTrialState trial) => this with {
    CurrentBuildId = trial.CandidateBuildId,
    CurrentBuildReadyAtUtc = trial.ReadyAtUtc,
    PreviousBuildId = trial.PreviousBuildId,
    ActiveTrial = null,
    LastOutcome = new(trial.AttemptId, trial.CandidateBuildId, trial.PreviousBuildId,
        "promoted", "Confirmed by user", DateTimeOffset.UtcNow, null)
  };
}

internal sealed record BuildCookieBackup(bool Existed, string? BackupPath);

internal sealed record BuildTrialState(string AttemptId, string CandidateBuildId, string PreviousBuildId,
    DateTimeOffset RequestedAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? ReadyAtUtc, DateTimeOffset? DeadlineUtc,
    string Phase, string DbBackupPath, BuildCookieBackup? CookieBackup = null);

internal sealed record BuildTrial(string AttemptId, string CandidateBuildId, string PreviousBuildId,
    DateTimeOffset RequestedAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? ReadyAtUtc, DateTimeOffset? DeadlineUtc,
    string Phase) {
  internal static BuildTrial? FromState(BuildTrialState? trial) => trial is null ? null : new(trial.AttemptId,
      trial.CandidateBuildId, trial.PreviousBuildId, trial.RequestedAtUtc, trial.StartedAtUtc, trial.ReadyAtUtc,
      trial.DeadlineUtc, trial.Phase);
}

internal sealed record BuildSwitchOutcome(string AttemptId, string TargetBuildId, string PreviousBuildId, string Status,
    string Reason, DateTimeOffset CompletedAtUtc, string? StartupLogTail);

internal sealed record BuildManifest(int Version, string BuildId, string? Rid, DateTimeOffset BuiltAtUtc, int? SchemaVersion,
    string? GitCommit, string? GitBranch, bool? GitDirty);

internal sealed record BuildEntry(string BuildId, DateTimeOffset BuiltAtUtc, string? Rid, int? SchemaVersion,
    string? GitCommit, string? GitBranch, bool? GitDirty, bool IsCurrent, bool IsPrevious, bool IsLatest, bool IsHost,
    bool SchemaCompatible, bool CanDelete = false);

internal sealed record BuildJobSnapshot(string State, DateTimeOffset? StartedAtUtc, DateTimeOffset? CompletedAtUtc,
    string? ProducedBuildId, int? ExitCode, string? Error, string Log) {
  internal static BuildJobSnapshot Idle { get; } = new("idle", null, null, null, null, null, "");
}

internal sealed record BuildsStatus(bool Supervised, string? CurrentBuildId, int CurrentSchemaVersion,
    string? BuildsRoot, string? SourceRoot, int ActiveSessions, BuildTrial? Trial, BuildSwitchOutcome? LastOutcome,
    BuildJobSnapshot BuildJob, IReadOnlyList<BuildEntry> Builds);
