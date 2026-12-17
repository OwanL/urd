import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { IconButton } from "../controls/IconButton.tsx";
import { WarningRow } from "../controls/WarningRow.tsx";
import { BuildSwitchButton, buildSchemaWarning } from "./BuildBanner.tsx";
import type { BuildEntry, BuildJob, BuildsStatus } from "./BuildsClient.ts";
import type { BuildsState } from "./useBuilds.ts";

export function BuildsSettings({ builds }: { builds: BuildsState }) {
  const { status } = builds;
  const id = useId();
  const current = status?.builds.find((build) => build.buildId === status.currentBuildId);
  return (
    <div class="build-settings">
      <section aria-labelledby={`${id}-current`}>
        <header class="build-heading">
          <h3 id={`${id}-current`}>Current build</h3>
          {!status && <BuildRefresh builds={builds} />}
        </header>
        {status ? (
          <>
            <p>
              <strong>{status.currentBuildId ?? "Build ID unknown"}</strong>
            </p>
            <BuildMetadata build={current} schemaVersion={status.currentSchemaVersion} />
            <dl class="build-paths build-meta">
              <dt>Builds folder</dt>
              <dd>{status.buildsRoot ?? "Not configured"}</dd>
              <dt>Source folder</dt>
              <dd>{status.sourceRoot ?? "Not configured"}</dd>
            </dl>
          </>
        ) : (
          <p class="build-meta" role="status">
            {builds.loading ? "Loading builds…" : "Build status unavailable."}
          </p>
        )}
      </section>
      {builds.error && (
        <p class="build-error" role="alert">
          {builds.error}
        </p>
      )}
      {status && (
        <>
          {!status.supervised && (
            <WarningRow>
              Urd was started without the build supervisor. Use <code>Host.ps1</code> on Windows or{" "}
              <code>Host.sh</code> on Linux and macOS to enable build switching.
            </WarningRow>
          )}
          <LastSwitchFailure status={status} headingId={`${id}-last-switch`} />
          {status.sourceRoot && (
            <SourceBuild builds={builds} status={status} headingId={`${id}-source`} />
          )}
          <AvailableBuilds builds={builds} status={status} headingId={`${id}-available`} />
        </>
      )}
    </div>
  );
}

function LastSwitchFailure({ status, headingId }: { status: BuildsStatus; headingId: string }) {
  const { lastOutcome } = status;
  if (!lastOutcome || lastOutcome.status === "promoted") return null;
  return (
    <section class="build-settings-group" aria-labelledby={headingId}>
      <h3 id={headingId}>
        {lastOutcome.status === "rolled-back" ? "Last switch rolled back" : "Last switch failed"}
      </h3>
      <p>
        {lastOutcome.targetBuildId}: {lastOutcome.reason}
      </p>
      <time class="build-meta" dateTime={lastOutcome.completedAtUtc}>
        {new Date(lastOutcome.completedAtUtc).toLocaleString()}
      </time>
      <BuildLog label="Details" logLabel="Startup log" log={lastOutcome.startupLogTail} />
    </section>
  );
}

interface BuildSectionProps {
  builds: BuildsState;
  status: BuildsStatus;
  headingId: string;
}

function SourceBuild({ builds, status, headingId }: BuildSectionProps) {
  const { buildJob, activeSessions } = status;
  const starting = builds.busyAction === "building" && buildJob.state !== "running";
  const disabled =
    builds.busyAction !== null ||
    builds.reconnecting !== null ||
    status.trial !== null ||
    buildJob.state === "running";
  const produced =
    buildJob.state === "succeeded"
      ? status.builds.find((build) => build.buildId === buildJob.producedBuildId)
      : undefined;
  return (
    <section class="build-settings-group" aria-labelledby={headingId}>
      <header class="build-heading">
        <h3 id={headingId}>Build from source</h3>
        <div class="build-actions">
          <button
            type="button"
            aria-disabled={disabled}
            onClick={() => {
              if (!disabled) void builds.startBuild();
            }}
          >
            {starting
              ? "Starting…"
              : buildJob.state === "running"
                ? "Building…"
                : "Build from working tree"}
          </button>
        </div>
      </header>
      {activeSessions > 0 && <WarningRow>Active sessions may be editing source files.</WarningRow>}
      {buildJob.state !== "idle" && (
        <>
          <p class={buildJob.state === "failed" ? "build-error" : ""} role="status">
            {buildJobMessage(buildJob)}
          </p>
          <BuildLog label="Build log" log={buildJob.log} />
        </>
      )}
      {produced && status.supervised && !isCurrent(produced, status) && (
        <BuildSwitch
          key={produced.buildId}
          build={produced}
          builds={builds}
          status={status}
          label="Switch to built candidate"
        />
      )}
    </section>
  );
}

function AvailableBuilds({ builds, status, headingId }: BuildSectionProps) {
  const heading = useRef<HTMLHeadingElement>(null);
  const sorted = status.builds.toSorted((a, b) => buildTime(b) - buildTime(a));
  const latest = sorted.find((build) => build.isLatest && !isCurrent(build, status));
  return (
    <section class="build-settings-group" aria-labelledby={headingId}>
      <header class="build-heading">
        <h3 id={headingId} ref={heading} tabIndex={-1}>
          Available builds
        </h3>
        <div class="build-actions">
          <BuildRefresh builds={builds} />
          {latest && status.supervised && (
            <BuildSwitch
              key={latest.buildId}
              build={latest}
              builds={builds}
              status={status}
              label="Switch to latest build"
            />
          )}
        </div>
      </header>
      {sorted.length === 0 ? (
        <p class="build-meta">No builds found.</p>
      ) : (
        <ul class="build-list">
          {sorted.map((build) => (
            <BuildListItem
              key={build.buildId}
              build={build}
              builds={builds}
              status={status}
              focusHeading={() => heading.current?.focus({ preventScroll: true })}
            />
          ))}
        </ul>
      )}
    </section>
  );
}

function BuildListItem({
  build,
  builds,
  status,
  focusHeading,
}: {
  build: BuildEntry;
  builds: BuildsState;
  status: BuildsStatus;
  focusHeading: () => void;
}) {
  const [confirming, setConfirming] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const row = useRef<HTMLLIElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const cancelButton = useRef<HTMLButtonElement>(null);
  const id = useId();
  const current = isCurrent(build, status);
  const canDelete = build.canDelete && !current && !build.isHost;
  const disabled =
    builds.busyAction !== null ||
    builds.reconnecting !== null ||
    status.trial !== null ||
    status.buildJob.state === "running";
  const schemaWarning = buildSchemaWarning(build, status.currentSchemaVersion);
  useLayoutEffect(() => {
    if (confirming) cancelButton.current?.focus();
  }, [confirming]);

  const cancel = () => {
    setConfirming(false);
    trigger.current?.focus({ preventScroll: true });
  };
  const remove = async () => {
    if (disabled || deleting) return;
    setDeleting(true);
    // On success the list will remove this row. Keep keyboard focus near it.
    const focused = document.activeElement;
    if (focused && row.current?.contains(focused)) {
      const adjacent =
        row.current.nextElementSibling?.querySelector<HTMLButtonElement>(".build-delete") ??
        row.current.previousElementSibling?.querySelector<HTMLButtonElement>(".build-delete");
      if (adjacent) adjacent.focus({ preventScroll: true });
      else focusHeading();
    }
    await builds.deleteBuild(build.buildId);
    setConfirming(false);
    setDeleting(false);
  };
  return (
    <li ref={row}>
      <div class="build-heading">
        <strong>{build.buildId}</strong>
        <div class="build-badges">
          {current && <span class="build-badge">Current</span>}
          {build.isPrevious && <span class="build-badge">Previous</span>}
          {build.isLatest && <span class="build-badge">Latest</span>}
          {build.isHost && <span class="build-badge">Host</span>}
          {canDelete && (
            <IconButton
              class="build-delete"
              icon="close"
              label={`Delete build ${build.buildId}`}
              buttonRef={trigger}
              aria-disabled={disabled}
              aria-expanded={confirming}
              aria-controls={confirming ? id : undefined}
              onClick={() => {
                if (disabled) return;
                if (confirming) cancel();
                else setConfirming(true);
              }}
            />
          )}
        </div>
      </div>
      <BuildMetadata build={build} schemaVersion={build.schemaVersion} />
      {schemaWarning && <p class="build-warning">{schemaWarning}</p>}
      {status.supervised && !current && (
        <BuildSwitch build={build} builds={builds} status={status} />
      )}
      {canDelete && confirming && (
        <div class="build-confirmation" id={id} role="group" aria-label="Confirm build deletion">
          <p>
            Permanently delete build {build.buildId}? It will be removed for all profiles using this
            builds folder.
          </p>
          <div class="build-actions">
            <button type="button" aria-disabled={disabled} onClick={() => void remove()}>
              {deleting ? <span role="status">Deleting…</span> : "Delete build"}
            </button>
            <button
              ref={cancelButton}
              type="button"
              aria-disabled={deleting}
              onClick={() => {
                if (!deleting) cancel();
              }}
            >
              Cancel
            </button>
          </div>
        </div>
      )}
    </li>
  );
}

function BuildRefresh({ builds }: { builds: BuildsState }) {
  const refreshing = builds.loading || builds.reconnecting !== null || builds.busyAction !== null;
  return (
    <div class="build-actions">
      <button
        type="button"
        aria-disabled={refreshing}
        onClick={() => {
          if (!refreshing) void builds.refresh();
        }}
      >
        {builds.loading ? "Refreshing…" : "Refresh"}
      </button>
    </div>
  );
}

function BuildSwitch({
  build,
  builds,
  status,
  label,
}: {
  build: BuildEntry;
  builds: BuildsState;
  status: BuildsStatus;
  label?: string;
}) {
  return (
    <BuildSwitchButton
      disabled={builds.busyAction !== null || builds.reconnecting !== null || status.trial !== null}
      activeSessions={status.activeSessions}
      schemaCompatible={build.schemaCompatible}
      schemaWarning={buildSchemaWarning(build, status.currentSchemaVersion)}
      label={label}
      onSwitch={() => void builds.switchBuild(build.buildId)}
    />
  );
}

function BuildMetadata({
  build,
  schemaVersion,
}: {
  build?: BuildEntry | undefined;
  schemaVersion: number | null;
}) {
  const fields = [];
  if (build?.builtAtUtc && Number.isFinite(Date.parse(build.builtAtUtc))) {
    fields.push(new Date(build.builtAtUtc).toLocaleString());
  }
  if (build?.rid) fields.push(build.rid);
  if (schemaVersion !== null) fields.push(`DB schema v${schemaVersion}`);
  const git = [
    build?.gitBranch,
    build?.gitCommit?.slice(0, 8),
    build?.gitDirty ? "dirty" : null,
  ].filter(Boolean);
  if (git.length) fields.push(git.join(" "));
  return fields.length ? <p class="build-meta">{fields.join(" · ")}</p> : null;
}

function BuildLog({
  label,
  logLabel,
  log,
}: {
  label: string;
  logLabel?: string;
  log: string | null;
}) {
  if (!log) return null;
  return (
    <details class="build-log">
      <summary>{label}</summary>
      <pre tabIndex={0} aria-label={logLabel ?? label}>
        {log}
      </pre>
    </details>
  );
}

function isCurrent(build: BuildEntry, status: BuildsStatus) {
  return build.isCurrent || build.buildId === status.currentBuildId;
}

function buildTime(build: BuildEntry) {
  const timestamp = build.builtAtUtc ? Date.parse(build.builtAtUtc) : NaN;
  return Number.isFinite(timestamp) ? timestamp : -Infinity;
}

function buildJobMessage(job: BuildJob) {
  switch (job.state) {
    case "idle":
      return "";
    case "running":
      return "Build running…";
    case "succeeded":
      return job.producedBuildId ? `Build ready: ${job.producedBuildId}` : "Build complete.";
    case "failed":
      return `Build failed${job.exitCode !== null ? ` (exit ${job.exitCode})` : ""}${job.error ? `: ${job.error}` : "."}`;
  }
}
