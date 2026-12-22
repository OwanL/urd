import { requestJson } from "../http/Requests.ts";

export interface BuildEntry {
  readonly buildId: string;
  readonly builtAtUtc: string | null;
  readonly rid: string | null;
  readonly schemaVersion: number | null;
  readonly gitCommit: string | null;
  readonly gitBranch: string | null;
  readonly gitDirty: boolean | null;
  readonly isCurrent: boolean;
  readonly isPrevious: boolean;
  readonly isLatest: boolean;
  readonly isHost: boolean;
  readonly schemaCompatible: boolean;
  readonly canDelete?: boolean;
}

export interface BuildTrial {
  readonly attemptId: string;
  readonly candidateBuildId: string;
  readonly previousBuildId: string;
  readonly requestedAtUtc: string;
  readonly startedAtUtc: string | null;
  readonly readyAtUtc: string | null;
  readonly deadlineUtc: string | null;
  readonly phase: "pending" | "starting" | "awaiting-confirmation" | "confirmed" | "rolling-back";
}

export interface BuildSwitchOutcome {
  readonly attemptId: string;
  readonly targetBuildId: string;
  readonly previousBuildId: string | null;
  readonly reason: string;
  readonly completedAtUtc: string;
  readonly startupLogTail: string | null;
  readonly status: "promoted" | "rolled-back" | "failed";
}

export interface BuildJob {
  readonly state: "idle" | "running" | "succeeded" | "failed";
  readonly startedAtUtc: string | null;
  readonly completedAtUtc: string | null;
  readonly exitCode: number | null;
  readonly producedBuildId: string | null;
  readonly error: string | null;
  readonly log: string;
}

export interface BuildsStatus {
  readonly supervised: boolean;
  readonly currentBuildId: string | null;
  readonly currentSchemaVersion: number;
  readonly buildsRoot: string | null;
  readonly sourceRoot: string | null;
  readonly activeSessions: number;
  readonly trial: BuildTrial | null;
  readonly lastOutcome: BuildSwitchOutcome | null;
  readonly buildJob: BuildJob;
  readonly builds: readonly BuildEntry[];
}

export interface BuildSwitchReceipt {
  readonly status: "switching";
  readonly targetBuildId: string;
  readonly attemptId: string;
}

export interface BuildRollbackReceipt {
  readonly status: "rolling-back";
  readonly targetBuildId: string;
}

export class BuildsClient {
  private readonly origin: string;

  constructor(origin: URL) {
    this.origin = origin.origin;
  }

  getStatus(signal?: AbortSignal): Promise<BuildsStatus> {
    return requestJson(this.url(), "GET", undefined, signal);
  }

  startBuild(): Promise<BuildJob> {
    return requestJson(this.url("/build"), "POST", {});
  }

  deleteBuild(buildId: string): Promise<BuildsStatus> {
    return requestJson(this.url("/delete"), "POST", { buildId });
  }

  switchBuild(buildId: string): Promise<BuildSwitchReceipt> {
    return requestJson(this.url("/switch"), "POST", { buildId });
  }

  confirmTrial(): Promise<BuildsStatus> {
    return requestJson(this.url("/confirm"), "POST", {});
  }

  rollbackTrial(): Promise<BuildRollbackReceipt> {
    return requestJson(this.url("/rollback"), "POST", {});
  }

  private url(path = ""): URL {
    return new URL(`/api/builds${path}`, this.origin);
  }
}
