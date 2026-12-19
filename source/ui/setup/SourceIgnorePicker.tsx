import { useLayoutEffect, useMemo, useRef } from "preact/hooks";
import { FileTree } from "../controls/FileTree.tsx";
import type { SourcesPreview } from "../preferences/PreferencesClient.ts";
import { SourceFilenames, SourceSavedPathRules } from "./SourceRuleControls.tsx";
import { pathKey, sourceChecks, unknownSourceRules, type SourceChange } from "./sourceRules.ts";
import { buildSourceCatalog } from "./sourceTree.ts";
import { useSourceDirectories } from "./useSourceDirectories.ts";
import { useSourcePreferences } from "./useSourcePreferences.ts";
import "./sourceIgnorePicker.css";

export function SourceIgnorePicker({
  active = true,
  onBusyChange,
  profileConfigurationRevision = 0,
}: {
  active?: boolean;
  onBusyChange?: (busy: boolean) => void;
  profileConfigurationRevision?: number;
}) {
  const { preview, busy, readFailed, error, refreshing, save } = useSourcePreferences(
    active,
    onBusyChange,
    profileConfigurationRevision,
  );
  // Unmount the tree and its branch cache, but retain pending writes and errors.
  if (!active) return null;
  return (
    <div class="source-picker">
      {error && (
        <p class="source-picker-error" role="alert">
          {error}
        </p>
      )}
      {readFailed && (
        <p class="source-picker-error" role="status">
          Could not update sources. Retrying…
        </p>
      )}
      {preview ? (
        <SourcePickerContent
          key={pathKey(preview.workingDirectory)}
          preview={preview}
          busy={busy}
          freshness={
            readFailed
              ? "Out of date"
              : refreshing || preview.instructions.partial || preview.skills.partial
                ? "Updating…"
                : ""
          }
          save={(change) => void save(change)}
        />
      ) : (
        !readFailed && <p role="status">Loading sources…</p>
      )}
    </div>
  );
}

function SourcePickerContent({
  preview,
  busy,
  freshness,
  save,
}: {
  preview: SourcesPreview;
  busy: boolean;
  freshness: string;
  save(change: SourceChange): void;
}) {
  const { workingDirectory, instructions, skills, rules } = preview;
  const catalog = useMemo(
    () => buildSourceCatalog({ workingDirectory, instructions, skills }),
    [workingDirectory, instructions, skills],
  );
  const checks = useMemo(
    () => sourceChecks(rules, instructions.paths),
    [rules, instructions.paths],
  );
  const tree = useSourceDirectories(catalog, checks);
  const unknown = useMemo(() => unknownSourceRules(rules, tree.knownIds), [rules, tree.knownIds]);
  return (
    <>
      <section class="source-picker-region" aria-label="Sources">
        <FileTree
          label="Sources"
          nodes={tree.nodes}
          expandedIds={[...tree.expanded]}
          onExpandedChange={tree.setExpanded}
          disabled={busy}
          onToggle={(id) => {
            const target = tree.targets.get(id);
            const change = target && checks.toggle(target);
            if (change) save(change);
          }}
          renderBranchEnd={(id, childCount) => {
            if (!tree.reachable.has(id)) return null;
            const branch = tree.branches.get(id);
            return (
              <SourceBranchStatus
                loading={!branch || branch.loading}
                busy={busy}
                failed={!!branch?.failed}
                more={!!branch?.cursor}
                empty={childCount === 0}
                read={() => tree.readMore(id)}
              />
            );
          }}
        />
      </section>
      <SourceSavedPathRules rules={unknown} busy={busy} remove={save} />
      <SourceFilenames
        available={preview.filenames}
        ignored={rules.filenames}
        busy={busy}
        onChange={(filename, ignored) => save({ filename, ignored })}
      />
      <div class="source-picker-estimate" role="status">
        Eligible: {formatCount(instructions.eligibleCount, "instruction")},{" "}
        {formatCount(skills.eligibleCount, "skill")}
        {` · ~${(instructions.estimatedTokens + skills.estimatedTokens).toLocaleString()} catalog tokens`}
        {freshness && ` · ${freshness}`}
      </div>
    </>
  );
}

function SourceBranchStatus({
  loading,
  busy,
  failed,
  more,
  empty,
  read,
}: {
  loading: boolean;
  busy: boolean;
  failed: boolean;
  more: boolean;
  empty: boolean;
  read(): void;
}) {
  const action = failed ? "Retry loading folders" : more ? "Show more folders" : null;
  const focused = useRef<{ button: HTMLButtonElement; branch: HTMLElement } | null>(null);
  useLayoutEffect(() => {
    const previous = focused.current;
    if (!previous || previous.button.isConnected || document.activeElement !== document.body)
      return;
    focused.current = null;
    previous.branch.focus({ preventScroll: true });
  }, [action]);
  if (!action && !loading && !empty) return null;
  return (
    <div class="source-picker-branch">
      {failed && !loading && <span role="status">Could not load folders.</span>}
      {action ? (
        <button
          type="button"
          aria-disabled={busy || loading || undefined}
          onFocus={(event) => {
            const button = event.currentTarget;
            const branch = button.closest<HTMLElement>('[role="treeitem"]');
            if (branch) focused.current = { button, branch };
          }}
          onClick={() => {
            if (!busy && !loading) read();
          }}
        >
          {loading ? "Loading folders…" : action}
        </button>
      ) : (
        <span role={loading ? "status" : undefined}>
          {loading ? "Loading folders…" : "No sources or subfolders."}
        </span>
      )}
    </div>
  );
}

function formatCount(count: number, item: string): string {
  return `${count.toLocaleString()} ${item}${count === 1 ? "" : "s"}`;
}
