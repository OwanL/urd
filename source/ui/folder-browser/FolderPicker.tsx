import type { ComponentChildren, RefObject } from "preact";
import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { RequestError } from "../http/RequestError.ts";
import { DirectoryClient } from "./DirectoryClient.ts";
import type { DirectoryListing } from "./DirectoryClient.ts";
import { DirectoryList } from "./DirectoryList.tsx";
import { folderBreadcrumbs } from "./FolderPath.ts";
import { Popover } from "../controls/Popover.tsx";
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
}: FolderPickerProps) {
  const client = useMemo(() => new DirectoryClient(new URL(window.location.origin)), []);
  const heading = useRef<HTMLElement>(null);
  const pathInput = useRef<HTMLInputElement>(null);
  const breadcrumbs = useRef<HTMLElement>(null);
  const restoreAddressFocus = useRef(false);
  const listRef = useRef<HTMLDivElement>(null);
  const focusAfterRead = useRef<Element | null>(null);
  const saveInProgress = useRef(false);
  const closed = useRef(false);
  const mounted = useRef(true);
  const readVersion = useRef(0);
  const selectionId = useId();
  const [request, setRequest] = useState({ path: initialPath, filter: "", version: 0 });
  const [address, setAddress] = useState(initialPath ?? "");
  const [editingAddress, setEditingAddress] = useState(false);
  const [selectedPath, setSelectedPath] = useState<string | null>(null);
  const [listing, setListing] = useState<DirectoryListing | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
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
    const picker = heading.current?.closest<HTMLElement>(".folder-picker");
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
        picker.querySelectorAll<HTMLElement>("button, input, [tabindex]"),
      ).filter(
        (element) =>
          element.tabIndex >= 0 &&
          !element.matches(":disabled") &&
          element.getClientRects().length > 0,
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
  }, []);

  useLayoutEffect(() => {
    if (editingAddress) {
      pathInput.current?.focus({ preventScroll: true });
      pathInput.current?.select();
    }
  }, [editingAddress]);

  useLayoutEffect(() => {
    if (editingAddress || loading || !restoreAddressFocus.current) return;
    restoreAddressFocus.current = false;
    breadcrumbs.current?.querySelector<HTMLElement>('[aria-current="location"]')?.focus();
  }, [editingAddress, loading]);

  useLayoutEffect(() => {
    const nav = breadcrumbs.current;
    if (!nav || editingAddress) return;
    const revealLocation = () => {
      nav.scrollLeft = nav.scrollWidth;
    };
    revealLocation();
    const observer = new ResizeObserver(revealLocation);
    observer.observe(nav);
    return () => observer.disconnect();
  }, [listing?.path, editingAddress]);

  useLayoutEffect(() => {
    if (loading) return;
    const origin = focusAfterRead.current;
    focusAfterRead.current = null;
    const active = document.activeElement;
    if (
      !error &&
      (active?.classList.contains("folder-picker") ||
        (origin && (active === origin || active === document.body)))
    )
      listRef.current?.focus({ preventScroll: true });
  }, [listing, loading, error]);

  useEffect(() => {
    const controller = new AbortController();
    const version = request.version;
    void client
      .list(request.path, request.filter, controller.signal)
      .then((result) => {
        if (controller.signal.aborted || version !== readVersion.current) return;
        setListing(result);
        setAddress(result.path ?? "");
        setEditingAddress(false);
      })
      .catch((cause: unknown) => {
        if (!controller.signal.aborted && version === readVersion.current)
          setError(readFailure(cause));
      })
      .finally(() => {
        if (!controller.signal.aborted && version === readVersion.current) setLoading(false);
      });
    return () => controller.abort();
  }, [client, request]);

  const clearFeedback = () => {
    setSaveError(null);
    onDraftChange?.();
  };
  const read = (path: string | null, filter: string, restoreFocus: boolean) => {
    if (saving || busy) return;
    focusAfterRead.current = restoreFocus ? document.activeElement : null;
    const version = ++readVersion.current;
    setLoading(true);
    setError(null);
    setSelectedPath(null);
    clearFeedback();
    setRequest({ path, filter, version });
  };
  const navigate = (path: string | null) => read(path, "", true);
  const close = (returnFocus: boolean) => {
    if (closed.current || !onClose) return;
    closed.current = true;
    onClose(returnFocus);
  };
  const candidate = selectedPath ?? listing?.path ?? null;
  const addressDirty = editingAddress && address !== (listing?.path ?? "");
  const saveUnavailable = !!saving || busy || loading || !!error || addressDirty || !candidate;
  const canNavigate = !saving && !busy;

  const save = async (action: "select" | "reset", performSave: () => Promise<boolean>) => {
    if (saveInProgress.current || busy) return;
    saveInProgress.current = true;
    setSaving(action);
    setSaveError(null);
    try {
      const saved = await performSave();
      if (!mounted.current || closed.current) return;
      saveInProgress.current = false;
      setSaving(null);
      if (saved) close(true);
    } catch {
      if (!mounted.current || closed.current) return;
      saveInProgress.current = false;
      setSaving(null);
      setSaveError(
        action === "reset"
          ? "Reset could not be confirmed. Check the current directory before trying again."
          : "Folder selection could not be confirmed. Check the current directory before trying again.",
      );
    }
  };

  const filter = (
    <input
      class="folder-picker-filter"
      type="search"
      aria-label="Filter folders"
      placeholder="Filter folders"
      maxLength={256}
      value={request.filter}
      disabled={
        !canNavigate || !listing || editingAddress || (loading && request.path !== listing.path)
      }
      onInput={(event) => read(listing?.path ?? null, event.currentTarget.value, false)}
    />
  );
  const candidateBreadcrumbs = candidate ? folderBreadcrumbs(candidate) : [];
  const candidateName = candidateBreadcrumbs.at(-1)?.name ?? candidate ?? "Select a location";
  const candidateParent = candidateBreadcrumbs.at(-2)?.path;
  const selection = inline ? (
    <div class="folder-picker-selection" id={selectionId} title={candidate ?? undefined}>
      <strong>{candidateName}</strong>
      {candidateParent && <code>{candidateParent}</code>}
    </div>
  ) : (
    <div class="folder-picker-selection">
      <span>Folder</span>
      <code title={candidate ?? undefined}>{candidateName}</code>
    </div>
  );
  const locationsAddress = inline && !listing?.path;
  const content = (
    <>
      {inline && filter}
      <div class="folder-picker-location">
        <button
          type="button"
          aria-label="Parent folder"
          title="Parent folder"
          disabled={!canNavigate || loading || !listing?.parentPath}
          onClick={() => listing?.parentPath && navigate(listing.parentPath)}
        >
          <svg aria-hidden="true" viewBox="0 0 24 24">
            <path d="M12 19V5m-7 7 7-7 7 7" />
          </svg>
        </button>
        {editingAddress ? (
          <form
            onSubmit={(event) => {
              event.preventDefault();
              if (canNavigate && !loading && address.trim()) navigate(address);
            }}
          >
            <input
              ref={pathInput}
              aria-label="Folder address"
              autoComplete="off"
              spellcheck={false}
              value={address}
              readOnly={!canNavigate || loading}
              onInput={(event) => {
                setAddress(event.currentTarget.value);
                clearFeedback();
              }}
              onKeyDown={(event) => {
                if (!inline || event.key !== "Escape") return;
                event.preventDefault();
                if (loading) return;
                restoreAddressFocus.current = true;
                setAddress(listing?.path ?? "");
                setEditingAddress(false);
                if (error) read(listing?.path ?? null, "", false);
              }}
            />
            {!inline && (
              <button
                type="submit"
                aria-label="Open folder"
                disabled={!canNavigate || loading || !address.trim()}
              >
                <svg aria-hidden="true" viewBox="0 0 24 24">
                  <path d="M5 12h14m-6-6 6 6-6 6" />
                </svg>
              </button>
            )}
          </form>
        ) : (
          <>
            <nav
              ref={breadcrumbs}
              class="folder-picker-breadcrumbs"
              aria-label="Folder location"
              onClick={(event) => {
                if (inline && canNavigate && !loading && event.target === event.currentTarget)
                  setEditingAddress(true);
              }}
            >
              <button
                type="button"
                aria-current={locationsAddress ? "location" : undefined}
                title={locationsAddress ? "Edit folder address" : undefined}
                disabled={!canNavigate || loading}
                onClick={() => (locationsAddress ? setEditingAddress(true) : navigate(null))}
              >
                Locations
              </button>
              {listing?.path &&
                folderBreadcrumbs(listing.path).map((crumb, index, crumbs) => {
                  const current = index === crumbs.length - 1;
                  const editAddress = inline && current;
                  return (
                    <span key={crumb.path}>
                      <span aria-hidden="true">›</span>
                      <button
                        type="button"
                        aria-current={current ? "location" : undefined}
                        title={editAddress ? "Edit folder address" : crumb.path}
                        disabled={!canNavigate || loading}
                        onClick={() =>
                          editAddress ? setEditingAddress(true) : navigate(crumb.path)
                        }
                      >
                        {crumb.name}
                      </button>
                    </span>
                  );
                })}
            </nav>
            {!inline && (
              <button
                class="folder-picker-type-path"
                type="button"
                aria-label="Type a folder path"
                disabled={!canNavigate || loading}
                onClick={() => setEditingAddress(true)}
              >
                Type path
              </button>
            )}
          </>
        )}
      </div>
      {!inline && filter}
      {listing?.truncated && (
        <p class="folder-picker-guidance">More folders available. Filter to narrow the list.</p>
      )}
      <div class="folder-picker-list" aria-busy={loading}>
        {loading && <p role="status">Loading folders…</p>}
        {error && (
          <div class="folder-picker-error">
            <p role="alert">{error}</p>
            <button
              type="button"
              disabled={!canNavigate}
              onClick={() => read(request.path, request.filter, true)}
            >
              Retry
            </button>
          </div>
        )}
        {listing && (
          <DirectoryList
            key={request.version}
            listRef={listRef}
            directories={listing.directories}
            selectedPath={selectedPath}
            emptyMessage={
              loading ? undefined : request.filter ? "No matching folders." : "No subfolders."
            }
            disabled={!canNavigate || loading || !!error}
            onSelect={(path) => {
              if (!canNavigate || loading || error) return;
              setSelectedPath(path);
              clearFeedback();
            }}
            onOpen={navigate}
          />
        )}
      </div>
      {(feedback != null || saveError) && (
        <div class="folder-picker-feedback" aria-live="polite">
          {feedback}
          {saveError && <p role="alert">{saveError}</p>}
        </div>
      )}
      {!inline && selection}
      <footer class="folder-picker-actions">
        {inline && selection}
        {onReset && (resetAvailable || saving === "reset") && (
          <button
            class="folder-picker-reset"
            type="button"
            aria-disabled={!!saving || busy || !resetAvailable}
            onClick={() => {
              if (resetAvailable) void save("reset", onReset);
            }}
          >
            {saving === "reset" ? "Resetting…" : "Reset to root"}
          </button>
        )}
        {!inline && selectedPath && (
          <button
            class="folder-picker-open"
            type="button"
            disabled={!canNavigate || loading}
            onClick={() => navigate(selectedPath)}
          >
            Open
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
          aria-describedby={inline ? selectionId : undefined}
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
      initialFocus={listRef}
      onClose={close}
    >
      <header ref={heading} class="folder-picker-heading">
        <h2>{title}</h2>
      </header>
      {content}
    </Popover>
  );
}

function readFailure(cause: unknown): string {
  if (cause instanceof RequestError) {
    const body = cause.responseBody as { error?: unknown } | null;
    if (typeof body?.error === "string" && body.error.trim()) return body.error;
    if (cause.status === 400 || cause.status === 404) return "Folder was not found.";
    if (cause.status === 403) return "Access to this folder was denied.";
  }
  return "Folders could not be loaded.";
}
