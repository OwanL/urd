import type { ComponentChildren, RefObject } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { FileTree } from "../controls/FileTree.tsx";
import { Popover } from "../controls/Popover.tsx";
import { useDirectoryTree, type DirectoryBranch } from "./useDirectoryTree.ts";
import "./folder-picker.css";

type FolderPickerProps = {
  initialPath: string | null;
  onChoose(path: string): Promise<boolean>;
  onReset?(): Promise<boolean>;
  resetAvailable?: boolean;
  onDraftChange?(): void;
  title?: string;
  busy?: boolean;
  feedback?: ComponentChildren;
  footerStart?: ComponentChildren;
} & (
  | { inline: true; anchor?: never; onClose?: never }
  | { inline?: false; anchor: RefObject<HTMLElement | null>; onClose(returnFocus: boolean): void }
);

export function FolderPicker({
  inline,
  anchor,
  initialPath,
  onChoose,
  onReset,
  resetAvailable = false,
  onClose,
  onDraftChange,
  title = "Working directory",
  busy = false,
  feedback,
  footerStart,
}: FolderPickerProps) {
  const directory = useDirectoryTree(initialPath);
  const { location, locating, locationError, locationTarget, browse } = directory;
  const initialFocus = useRef<HTMLDivElement>(null);
  const treeRef = useRef<HTMLDivElement>(null);
  const scroll = useRef<HTMLDivElement>(null);
  const focusAfterBrowse = useRef<Element | null>(null);
  const saveInProgress = useRef(false);
  const closed = useRef(false);
  const mounted = useRef(true);
  const [draft, setDraft] = useState<{
    location: typeof location;
    selectedPath: string | null;
    address: string;
  } | null>(null);
  const [saving, setSaving] = useState<"select" | "reset" | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      closed.current = true;
    };
  }, []);

  // This centered picker obscures its surroundings, unlike the nonmodal menus using Popover.
  useLayoutEffect(() => {
    if (inline) return;
    const picker = initialFocus.current?.closest<HTMLElement>(".folder-picker");
    if (!picker) return;
    const containFocus = (event: KeyboardEvent) => {
      const active = picker.ownerDocument.activeElement;
      if (
        event.key !== "Tab" ||
        event.defaultPrevented ||
        !picker.matches(":popover-open") ||
        (event.target !== picker.ownerDocument.body && !picker.contains(event.target as Node)) ||
        (active !== picker.ownerDocument.body && !picker.contains(active))
      )
        return;
      const controls = Array.from(
        picker.querySelectorAll<HTMLElement>("button, input, summary, [tabindex]"),
      ).filter(
        (element) =>
          element.tabIndex >= 0 &&
          !element.matches(":disabled") &&
          element.getClientRects().length > 0 &&
          element.checkVisibility(),
      );
      const first = controls[0];
      const last = controls.at(-1);
      if (!first || !last) {
        event.preventDefault();
        picker.focus({ preventScroll: true });
      } else if (!controls.includes(active as HTMLElement)) {
        event.preventDefault();
        (event.shiftKey ? last : first).focus({ preventScroll: true });
      } else if ((event.shiftKey && active === first) || (!event.shiftKey && active === last)) {
        event.preventDefault();
        (event.shiftKey ? last : first).focus({ preventScroll: true });
      }
    };
    const ownerDocument = picker.ownerDocument;
    ownerDocument.addEventListener("keydown", containFocus);
    return () => ownerDocument.removeEventListener("keydown", containFocus);
  }, [inline]);

  useLayoutEffect(() => {
    if (!location) return;
    if (scroll.current) scroll.current.scrollTop = 0;
    const origin = focusAfterBrowse.current;
    focusAfterBrowse.current = null;
    const active = document.activeElement;
    if (
      active !== initialFocus.current &&
      !(origin && (active === origin || active === document.body))
    )
      return;
    const row = treeRef.current?.querySelector<HTMLElement>(
      '[role="treeitem"][aria-selected="true"], [role="treeitem"][tabindex="0"]',
    );
    (row ?? initialFocus.current)?.focus({ preventScroll: true });
  }, [location]);

  const clearFeedback = () => {
    setSaveError(null);
    directory.clearLocationError();
    onDraftChange?.();
  };
  const close = (returnFocus: boolean) => {
    if (closed.current || !onClose) return;
    closed.current = true;
    onClose(returnFocus);
  };
  const currentDraft = draft?.location === location ? draft : null;
  const candidate = currentDraft?.selectedPath ?? location?.path ?? null;
  const address = currentDraft?.address ?? candidate ?? (!location ? (initialPath ?? "") : "");
  const addressDirty = address !== (candidate ?? (!location ? (initialPath ?? "") : ""));
  const locked = !!saving || busy;
  const saveUnavailable = locked || locating || addressDirty || !candidate;
  const select = (path: string) => {
    setDraft({ location, selectedPath: path, address: path });
    clearFeedback();
  };
  const openLocation = (path: string | null) => {
    focusAfterBrowse.current = document.activeElement;
    clearFeedback();
    browse(path);
  };
  const parent = location?.parentPath;
  const canGoUp = location?.path && (parent != null || /^[A-Za-z]:|^\\\\/.test(location.path));

  const save = async (action: "select" | "reset", performSave: () => Promise<boolean>) => {
    if (saveInProgress.current || busy) return;
    saveInProgress.current = true;
    setSaving(action);
    setSaveError(null);
    try {
      const saved = await performSave();
      if (!mounted.current || closed.current) return;
      if (saved) close(true);
    } catch {
      if (!mounted.current || closed.current) return;
      setSaveError(
        action === "reset"
          ? "Reset could not be confirmed. Check the current directory before trying again."
          : "Folder selection could not be confirmed. Check the current directory before trying again.",
      );
    } finally {
      saveInProgress.current = false;
      if (mounted.current && !closed.current) setSaving(null);
    }
  };
  const renderBranch = (path: string | null) => {
    const branch = directory.branches.get(path);
    return (
      <BranchFeedback
        key={path ?? "locations"}
        name={path ?? "Locations"}
        branch={branch}
        disabled={locked || locating}
        onFilter={(filter) => directory.readBranch(path, filter)}
        onRetry={(trigger, filter) => {
          (trigger.closest<HTMLElement>('[role="treeitem"]') ?? initialFocus.current)?.focus({
            preventScroll: true,
          });
          directory.readBranch(path, filter);
        }}
      />
    );
  };

  const content = (
    <>
      <div ref={initialFocus} class="folder-picker-initial" tabIndex={-1} autoFocus={inline}>
        <form
          class="folder-picker-path"
          onSubmit={(event) => {
            event.preventDefault();
            if (!locked && addressDirty && address.trim()) openLocation(address);
          }}
        >
          <input
            aria-label="Folder path"
            autoComplete="off"
            spellcheck={false}
            placeholder="Type an absolute path"
            value={address}
            readOnly={locked || locating}
            onInput={(event) => {
              setDraft({ location, selectedPath: candidate, address: event.currentTarget.value });
              clearFeedback();
            }}
            onKeyDown={(event) => {
              if (event.key !== "Escape" || !addressDirty) return;
              event.preventDefault();
              clearFeedback();
              setDraft({
                location,
                selectedPath: candidate,
                address: candidate ?? (!location ? (initialPath ?? "") : ""),
              });
            }}
          />
          {canGoUp && (
            <button
              type="button"
              class="folder-picker-up"
              aria-label={parent ? "Parent folder" : "Drive locations"}
              title={parent ?? "Drive locations"}
              aria-disabled={locked || locating}
              onClick={() => {
                if (!locked && !locating) openLocation(parent ?? null);
              }}
            >
              <svg aria-hidden="true" viewBox="0 0 24 24">
                <path d="M12 19V5m-7 7 7-7 7 7" />
              </svg>
            </button>
          )}
        </form>
      </div>
      <div class="folder-picker-scroll" ref={scroll}>
        {locating && (
          <p class="folder-branch-note" role="status">
            Loading folders…
          </p>
        )}
        {locationError && (
          <div class="folder-branch-note folder-branch-error">
            <span role="alert">{locationError}</span>
            <button
              type="button"
              disabled={locked}
              onClick={() => {
                initialFocus.current?.focus({ preventScroll: true });
                openLocation(locationTarget);
              }}
            >
              Retry
            </button>
          </div>
        )}
        {location?.path === null && renderBranch(null)}
        {directory.nodes.length > 0 && (
          <FileTree
            label="Folders"
            nodes={directory.nodes}
            treeRef={treeRef}
            expandedIds={directory.expanded}
            onExpandedChange={directory.setExpanded}
            selectedId={candidate}
            onSelect={select}
            disabled={locked || locating}
            renderBranch={renderBranch}
          />
        )}
      </div>
      {(feedback != null || saveError) && (
        <div class="folder-picker-feedback" aria-live="polite">
          {feedback}
          {saveError && <p role="alert">{saveError}</p>}
        </div>
      )}
      <footer class="folder-picker-actions">
        {footerStart}
        {onReset && (resetAvailable || saving === "reset") && (
          <button
            class="folder-picker-reset"
            type="button"
            aria-disabled={locked || !resetAvailable}
            onClick={() => {
              if (resetAvailable) void save("reset", onReset);
            }}
          >
            {saving === "reset" ? "Resetting…" : "Reset to root"}
          </button>
        )}
        {!inline && (
          <button type="button" onClick={() => close(true)}>
            Cancel
          </button>
        )}
        <button
          class="folder-picker-save"
          type="button"
          aria-disabled={saveUnavailable}
          onClick={() => {
            if (!saveUnavailable && candidate) void save("select", () => onChoose(candidate));
          }}
        >
          {saving === "select" ? "Selecting…" : "Select folder"}
        </button>
      </footer>
    </>
  );

  if (inline) return <div class="folder-picker folder-picker-inline">{content}</div>;
  return (
    <Popover
      anchor={anchor}
      class="folder-picker"
      label={title}
      placement="center"
      initialFocus={initialFocus}
      onClose={close}
    >
      <header class="folder-picker-heading">
        <h2>{title}</h2>
      </header>
      {content}
    </Popover>
  );
}

function BranchFeedback({
  branch,
  name,
  disabled,
  onFilter,
  onRetry,
}: {
  branch: DirectoryBranch | undefined;
  name: string;
  disabled: boolean;
  onFilter(filter: string): void;
  onRetry(trigger: HTMLButtonElement, filter: string): void;
}) {
  const [filter, setFilter] = useState(branch?.filter ?? "");
  return (
    <>
      {branch?.filterable && (
        <details class="folder-branch-note folder-branch-filter">
          <summary>{branch.filter ? `Filter: ${branch.filter}` : "More folders · Filter"}</summary>
          <form
            onSubmit={(event) => {
              event.preventDefault();
              if (!disabled) onFilter(filter);
            }}
          >
            <input
              type="search"
              aria-label={`Filter folders in ${name}`}
              placeholder="Filter folders"
              maxLength={256}
              value={filter}
              readOnly={disabled}
              onInput={(event) => setFilter(event.currentTarget.value)}
            />
            <button type="submit" disabled={disabled}>
              Filter
            </button>
          </form>
          {branch.filter && branch.listing?.truncated && (
            <p>More matches available. Narrow the filter.</p>
          )}
        </details>
      )}
      {(!branch || branch.loading) && (
        <p class="folder-branch-note" role="status">
          Loading folders…
        </p>
      )}
      {branch?.error && (
        <div class="folder-branch-note folder-branch-error">
          <span role="alert">{branch.error}</span>
          <button
            type="button"
            disabled={disabled}
            onClick={(event) => onRetry(event.currentTarget, branch.filter)}
          >
            Retry
          </button>
        </div>
      )}
      {branch && !branch.loading && !branch.error && branch.listing?.directories.length === 0 && (
        <p class="folder-branch-note">
          {branch.filter ? "No matching folders." : "No subfolders."}
        </p>
      )}
    </>
  );
}
