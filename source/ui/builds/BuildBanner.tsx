import { useId, useRef, useState } from "preact/hooks";
import { IconButton } from "../controls/IconButton.tsx";
import type { BuildEntry, BuildTrial } from "./BuildsClient.ts";
import type { BuildsState } from "./useBuilds.ts";
import "./builds.css";

const trialProgress: Record<BuildTrial["phase"], string> = {
  pending: "Switch requested",
  starting: "Starting trial",
  "awaiting-confirmation": "Trial build",
  confirmed: "Keeping build",
  "rolling-back": "Rolling back",
};

export function buildSchemaWarning(build: BuildEntry, currentSchemaVersion: number) {
  if (build.schemaCompatible) return undefined;
  return build.schemaVersion !== null
    ? `Older DB schema v${build.schemaVersion} < v${currentSchemaVersion} — may fail to open current database`
    : "DB schema compatibility is unknown — may fail to open current database";
}

export function BuildBanner({ builds, onManage }: { builds: BuildsState; onManage: () => void }) {
  const { status, reconnecting, error } = builds;
  const busy = builds.busyAction !== null;
  if (reconnecting) {
    return (
      <div class="build-banner" role="status">
        <span class="build-banner-text">
          {reconnecting.action === "rolling-back" ? "Rolling back to" : "Switching to"}{" "}
          <strong>{reconnecting.targetBuildId}</strong>… waiting for Urd to reconnect
        </span>
      </div>
    );
  }

  if (status?.trial) {
    const { trial } = status;
    const awaitingConfirmation = trial.phase === "awaiting-confirmation";
    const seconds = builds.countdownSeconds;
    return (
      <div class="build-banner">
        <div class="build-banner-text">
          <div role="status">
            {trialProgress[trial.phase]}: <strong>{trial.candidateBuildId}</strong>
          </div>
          <div class="build-note">
            {seconds !== null && (
              <>
                Rollback in{" "}
                <span class="build-countdown" role="timer">
                  {formatCountdown(seconds)}
                </span>
                .{" "}
              </>
            )}
            Changes made during trial revert on rollback.
          </div>
          {error && (
            <div class="build-error" role="alert">
              {error}
            </div>
          )}
        </div>
        {awaitingConfirmation && (
          <div class="build-actions">
            <button
              type="button"
              aria-disabled={busy}
              onClick={() => {
                if (!busy) void builds.confirmTrial();
              }}
            >
              {builds.busyAction === "confirming" ? "Keeping…" : "Keep build"}
            </button>
            <button
              type="button"
              aria-disabled={busy}
              onClick={() => {
                if (!busy) void builds.rollbackTrial();
              }}
            >
              {builds.busyAction === "rolling-back" ? "Rolling back…" : "Rollback now"}
            </button>
          </div>
        )}
      </div>
    );
  }

  if (!status?.supervised) return null;
  const latest = status.builds.find(
    (build) => build.isLatest && !build.isCurrent && build.buildId !== status.currentBuildId,
  );
  if (!latest || latest.buildId === builds.dismissedReadyBuildId) return null;
  return (
    <div class="build-banner">
      <div class="build-banner-text">
        <div role="status">
          New build ready (<strong>{latest.buildId}</strong>)
        </div>
        {error && (
          <div class="build-error" role="alert">
            {error}
          </div>
        )}
      </div>
      <div class="build-actions">
        <BuildSwitchButton
          key={latest.buildId}
          disabled={busy}
          activeSessions={status.activeSessions}
          schemaCompatible={latest.schemaCompatible}
          schemaWarning={buildSchemaWarning(latest, status.currentSchemaVersion)}
          onSwitch={() => void builds.switchBuild(latest.buildId)}
          label={builds.busyAction === "switching" ? "Switching…" : "Switch"}
        />
        <button type="button" onClick={onManage}>
          Manage
        </button>
        <IconButton
          icon="close"
          label="Dismiss"
          onClick={() => builds.dismissReadyBuild(latest.buildId)}
        />
      </div>
    </div>
  );
}

function formatCountdown(seconds: number) {
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
}

interface BuildSwitchButtonProps {
  label?: string | undefined;
  disabled: boolean;
  activeSessions: number;
  schemaCompatible: boolean;
  schemaWarning?: string | undefined;
  onSwitch: () => void;
}

export function BuildSwitchButton({
  label = "Switch",
  disabled,
  activeSessions,
  schemaCompatible,
  schemaWarning,
  onSwitch,
}: BuildSwitchButtonProps) {
  const [confirming, setConfirming] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const id = useId();
  const needsConfirmation = activeSessions > 0 || !schemaCompatible;
  const closeConfirmation = () => {
    setConfirming(false);
    trigger.current?.focus({ preventScroll: true });
  };
  return (
    <div class="build-actions">
      <button
        ref={trigger}
        type="button"
        aria-disabled={disabled}
        aria-expanded={needsConfirmation || confirming ? confirming : undefined}
        aria-controls={confirming ? id : undefined}
        onClick={() => {
          if (disabled) return;
          if (confirming) closeConfirmation();
          else if (needsConfirmation) setConfirming(true);
          else onSwitch();
        }}
      >
        {label}
      </button>
      {confirming && (
        <div class="build-confirmation" id={id}>
          <p role="status">
            Active sessions will be interrupted and open browser tabs closed. Confirm switch?
          </p>
          {schemaWarning && <p class="build-warning">{schemaWarning}</p>}
          <div class="build-actions">
            <button
              type="button"
              aria-disabled={disabled}
              onClick={() => {
                if (disabled) return;
                closeConfirmation();
                onSwitch();
              }}
            >
              Confirm switch
            </button>
            <button type="button" onClick={closeConfirmation}>
              Cancel
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
