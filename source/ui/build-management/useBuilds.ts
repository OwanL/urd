import { useEffect, useMemo, useRef, useState } from "preact/hooks";
import { requestErrorDescription } from "../http/ErrorMessages.ts";
import { RequestError } from "../http/RequestError.ts";
import type { BuildsClient, BuildsStatus } from "./BuildsClient.ts";

export type BuildAction = "building" | "deleting" | "switching" | "confirming" | "rolling-back";

type RestartAction = Extract<BuildAction, "switching" | "rolling-back">;

export interface BuildReconnect {
  readonly action: RestartAction;
  readonly targetBuildId: string;
}

interface BuildsSnapshot {
  readonly status: BuildsStatus | null;
  readonly loading: boolean;
  readonly error: string | null;
  readonly busyAction: BuildAction | null;
  readonly reconnecting: BuildReconnect | null;
  readonly dismissedReadyBuildId: string | null;
  readonly countdownSeconds: number | null;
}

export interface BuildsState extends BuildsSnapshot {
  refresh(): Promise<void>;
  startBuild(): Promise<void>;
  switchBuild(id: string): Promise<void>;
  deleteBuild(id: string): Promise<void>;
  confirmTrial(): Promise<void>;
  rollbackTrial(): Promise<void>;
  dismissReadyBuild(id: string): void;
}

type BuildsTransport = Pick<
  BuildsClient,
  "getStatus" | "startBuild" | "deleteBuild" | "switchBuild" | "confirmTrial" | "rollbackTrial"
>;

const buildPollDelay = 1_500;
const reconnectPollDelay = 1_000;
const uncertainRestartWindow = 10_000;
const reloadPage = () => window.location.reload();

// Keep this hook mounted with Workspace so a switch and the trial countdown survive tab changes.
export function useBuilds(client: BuildsTransport, reload = reloadPage): BuildsState {
  const reloadRef = useRef(reload);
  reloadRef.current = reload;
  const tracker = useMemo(() => new BuildsTracker(client, () => reloadRef.current()), [client]);
  const [, render] = useState(0);
  useEffect(() => tracker.mount(() => render((version) => version + 1)), [tracker]);
  return {
    ...tracker.snapshot,
    refresh: tracker.refresh,
    startBuild: tracker.startBuild,
    switchBuild: tracker.switchBuild,
    deleteBuild: tracker.deleteBuild,
    confirmTrial: tracker.confirmTrial,
    rollbackTrial: tracker.rollbackTrial,
    dismissReadyBuild: tracker.dismissReadyBuild,
  };
}

class BuildsTracker {
  snapshot: BuildsSnapshot = {
    status: null,
    loading: true,
    error: null,
    busyAction: null,
    reconnecting: null,
    dismissedReadyBuildId: null,
    countdownSeconds: null,
  };

  private notify: (() => void) | null = null;
  private read: { controller: AbortController; finished: Promise<void> } | null = null;
  private pollTimer: ReturnType<typeof setTimeout> | undefined;
  private countdownTimer: ReturnType<typeof setTimeout> | undefined;
  private restart: { wasAway: boolean; probeUntil: number | null } | null = null;
  private actionError: string | null = null;
  private lifetime = 0;

  private readonly client: BuildsTransport;
  private readonly reload: () => void;

  constructor(client: BuildsTransport, reload: () => void) {
    this.client = client;
    this.reload = reload;
  }

  mount(notify: () => void): () => void {
    this.notify = notify;
    void this.refresh();
    window.addEventListener("focus", this.refreshOnFocus);
    document.addEventListener("visibilitychange", this.refreshWhenVisible);
    return () => {
      this.lifetime++;
      this.notify = null;
      this.cancelRead();
      clearTimeout(this.pollTimer);
      clearTimeout(this.countdownTimer);
      window.removeEventListener("focus", this.refreshOnFocus);
      document.removeEventListener("visibilitychange", this.refreshWhenVisible);
    };
  }

  refresh = (): Promise<void> => {
    if (!this.notify || this.snapshot.busyAction) return Promise.resolve();
    if (this.read) return this.read.finished;
    clearTimeout(this.pollTimer);
    const controller = new AbortController();
    const finished = Promise.resolve().then(() => this.readStatus(controller));
    this.read = { controller, finished };
    if (!this.snapshot.status) this.patch({ loading: true });
    return finished;
  };

  startBuild = (): Promise<void> =>
    this.command(
      "building",
      "Could not confirm that a build started.",
      () => this.client.startBuild(),
      (buildJob) => {
        const status = this.snapshot.status;
        if (status) this.publishStatus({ ...status, buildJob });
      },
    );

  deleteBuild = (id: string): Promise<void> =>
    this.command(
      "deleting",
      "Could not confirm that the build was deleted.",
      () => this.client.deleteBuild(id),
      (status) => this.publishStatus(status),
    );

  switchBuild = (id: string): Promise<void> =>
    this.command(
      "switching",
      "Could not confirm the switch request.",
      () => this.client.switchBuild(id),
      ({ targetBuildId }) => this.waitForRestart({ action: "switching", targetBuildId }),
      { action: "switching", targetBuildId: id },
    );

  confirmTrial = (): Promise<void> =>
    this.command(
      "confirming",
      "Could not confirm the trial.",
      () => this.client.confirmTrial(),
      (status) => this.publishStatus(status),
    );

  rollbackTrial = (): Promise<void> =>
    this.command(
      "rolling-back",
      "Could not confirm the rollback request.",
      () => this.client.rollbackTrial(),
      ({ targetBuildId }) => this.waitForRestart({ action: "rolling-back", targetBuildId }),
      this.snapshot.status?.trial
        ? { action: "rolling-back", targetBuildId: this.snapshot.status.trial.previousBuildId }
        : undefined,
    );

  dismissReadyBuild = (id: string): void => {
    if (readyBuildId(this.snapshot.status) === id) this.patch({ dismissedReadyBuildId: id });
  };

  private refreshOnFocus = () => void this.refresh();

  private refreshWhenVisible = () => {
    if (document.visibilityState === "visible") void this.refresh();
  };

  private cancelRead(): void {
    this.read?.controller.abort();
    this.read = null;
  }

  private async readStatus(controller: AbortController): Promise<void> {
    if (controller.signal.aborted) return;
    try {
      const status = await this.client.getStatus(
        AbortSignal.any([controller.signal, AbortSignal.timeout(10_000)]),
      );
      if (!controller.signal.aborted) this.publishStatus(status);
    } catch (cause) {
      if (controller.signal.aborted) return;
      if (this.restart) {
        this.restart.wasAway = true;
      } else {
        this.patch({ error: this.actionError ?? describeFailure(cause, "Could not load builds.") });
      }
    } finally {
      if (!controller.signal.aborted) {
        this.read = null;
        this.patch({ loading: false });
        this.schedulePoll();
      }
    }
  }

  private async command<T>(
    action: BuildAction,
    fallback: string,
    request: () => Promise<T>,
    apply: (result: T) => void,
    possibleRestart?: BuildReconnect,
  ): Promise<void> {
    if (!this.notify || this.snapshot.busyAction || this.restart) return;
    const lifetime = this.lifetime;
    clearTimeout(this.pollTimer);
    this.cancelRead();
    this.actionError = null;
    this.patch({ busyAction: action, loading: false, error: null });
    try {
      const result = await request();
      if (lifetime === this.lifetime) apply(result);
    } catch (cause) {
      if (lifetime !== this.lifetime) return;
      this.actionError = describeFailure(cause, fallback);
      this.patch({ error: this.actionError });
      // The host may go away after accepting a restart but before its response gets here.
      // Check status only; never send the command again.
      if (!(cause instanceof RequestError) && possibleRestart)
        this.waitForRestart(possibleRestart, Date.now() + uncertainRestartWindow);
    } finally {
      if (lifetime === this.lifetime) {
        this.patch({ busyAction: null });
        if (!this.restart && (this.actionError || !this.snapshot.status)) void this.refresh();
        else this.schedulePoll();
      }
    }
  }

  private waitForRestart(reconnecting: BuildReconnect, probeUntil: number | null = null): void {
    this.restart = { wasAway: false, probeUntil };
    this.patch({ reconnecting });
  }

  private publishStatus(status: BuildsStatus): void {
    const previous = this.snapshot.status;
    const changedBuild = previous !== null && previous.currentBuildId !== status.currentBuildId;
    const newOutcome =
      status.lastOutcome !== null &&
      status.lastOutcome.attemptId !== (previous?.lastOutcome?.attemptId ?? null);
    // A fast restart or immediate startup crash can finish before the next poll fails.
    // A response from the old build before shutdown still has the old outcome; a new
    // completed outcome with no active trial means the switch already resolved.
    if (
      changedBuild ||
      this.restart?.wasAway ||
      (this.restart !== null && newOutcome && status.trial === null)
    ) {
      this.restart = null;
      this.actionError = null;
    } else if (this.restart?.probeUntil != null && Date.now() >= this.restart.probeUntil) {
      this.restart = null;
    }
    const dismissed = this.snapshot.dismissedReadyBuildId;
    this.patch({
      status,
      error: this.actionError,
      reconnecting: this.restart ? this.snapshot.reconnecting : null,
      dismissedReadyBuildId: dismissed === readyBuildId(status) ? dismissed : null,
    });
    this.updateCountdown();
    if (changedBuild) this.reload();
  }

  private updateCountdown(): void {
    clearTimeout(this.countdownTimer);
    const deadlineUtc = this.snapshot.status?.trial?.deadlineUtc;
    const deadline = deadlineUtc ? Date.parse(deadlineUtc) : NaN;
    const remaining = Number.isFinite(deadline)
      ? Math.max(0, Math.ceil((deadline - Date.now()) / 1_000))
      : null;
    this.patch({ countdownSeconds: remaining });
    if (remaining === 0) this.schedulePoll();
    if (remaining !== null && remaining > 0)
      this.countdownTimer = setTimeout(() => this.updateCountdown(), 1_000);
  }

  private schedulePoll(): void {
    clearTimeout(this.pollTimer);
    if (!this.notify || this.read || this.snapshot.busyAction) return;
    const trialPhase = this.snapshot.status?.trial?.phase;
    const trialTransitional =
      trialPhase === "pending" ||
      trialPhase === "starting" ||
      trialPhase === "rolling-back" ||
      (trialPhase === "awaiting-confirmation" && this.snapshot.countdownSeconds === 0);
    const delay =
      this.restart || trialTransitional
        ? reconnectPollDelay
        : this.snapshot.status?.buildJob.state === "running"
          ? buildPollDelay
          : null;
    if (delay !== null) this.pollTimer = setTimeout(this.refreshOnFocus, delay);
  }

  private patch(update: Partial<BuildsSnapshot>): void {
    this.snapshot = { ...this.snapshot, ...update };
    this.notify?.();
  }
}

export function readyBuildId(status: BuildsStatus | null): string | null {
  if (!status?.supervised) return null;
  const latest = status.builds.find(
    (build) => build.isLatest && !build.isCurrent && build.buildId !== status.currentBuildId,
  );
  if (!latest) return null;
  if (
    status.lastOutcome &&
    status.lastOutcome.status !== "promoted" &&
    status.lastOutcome.targetBuildId === latest.buildId
  )
    return null;
  return latest.buildId;
}

function describeFailure(cause: unknown, fallback: string): string {
  return cause instanceof RequestError ? requestErrorDescription(cause) : fallback;
}
