import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { FileTree, type FileTreeNode } from "../controls/FileTree.tsx";
import { requestJson } from "../http/Requests.ts";
import {
  buildSourceTree,
  filenameKey,
  pathKey,
  setSourceIgnored,
  sourceSelection,
  type SourceNode,
} from "./sourceTree.ts";
import "./sourceIgnorePicker.css";

type Kind = "instructions" | "skills";
interface Rules {
  paths: string[];
  includes: string[];
  filenames: string[];
}
interface Preferences {
  sourceIgnores: Record<Kind | "filenames", string[]> & {
    instructionIncludes?: string[];
    skillIncludes?: string[];
  };
}
interface Preview {
  paths: string[];
  filenames: string[];
  workingDirectory: string;
  eligibleCount: number;
  estimatedTokens: number;
  partial: boolean;
}

const url = (path: string) => new URL(path, window.location.href);
const preview = (kind: Kind, rules: Rules, signal?: AbortSignal) =>
  requestJson<Preview>(
    url("/api/preferences/source-preview"),
    "POST",
    { category: kind, rules },
    signal,
  );

export function SourceIgnorePicker({
  kind,
  active = true,
  onBusyChange,
}: {
  kind: Kind;
  active?: boolean;
  onBusyChange?: (busy: boolean) => void;
}) {
  return <Picker key={kind} kind={kind} active={active} onBusyChange={onBusyChange} />;
}

function Picker({
  kind,
  active,
  onBusyChange,
}: {
  kind: Kind;
  active: boolean;
  onBusyChange: ((busy: boolean) => void) | undefined;
}) {
  const [rules, setRules] = useState<Rules | null>(null);
  const [listing, setListing] = useState<Preview | null>(null);
  const [updating, setUpdating] = useState(false);
  const [readFailed, setReadFailed] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [revision, setRevision] = useState(0);
  const [expanded, setExpanded] = useState<Set<string>>(() => new Set());
  const openedDirectory = useRef<string | null>(null);
  const removedFocusedPath = useRef<string | null>(null);
  const sourcesRegion = useRef<HTMLElement | null>(null);
  const generation = useRef(0);
  const saving = useRef(false);
  const callback = useRef(onBusyChange);
  callback.current = onBusyChange;

  useEffect(() => {
    if (!active) return;
    const current = ++generation.current;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let request: AbortController | null = null;
    let delay = 1000;
    const read = async () => {
      if (document.hidden || request || saving.current) return;
      const controller = new AbortController();
      request = controller;
      const isCurrent = () => !controller.signal.aborted && generation.current === current;
      try {
        const preferences = await requestJson<Preferences>(
          url("/api/preferences"),
          "GET",
          undefined,
          controller.signal,
        );
        const next = {
          paths: preferences.sourceIgnores[kind],
          includes:
            (kind === "instructions"
              ? preferences.sourceIgnores.instructionIncludes
              : preferences.sourceIgnores.skillIncludes) ?? [],
          filenames: kind === "instructions" ? preferences.sourceIgnores.filenames : [],
        };
        const selected = await preview(kind, next, controller.signal);
        if (!isCurrent()) return;
        setRules(next);
        setListing(selected);
        setUpdating(false);
        setReadFailed(false);
        if (selected.paths.length && openedDirectory.current !== selected.workingDirectory) {
          openedDirectory.current = selected.workingDirectory;
          setExpanded(
            new Set(
              buildSourceTree(selected.paths, selected.workingDirectory).map((node) =>
                pathKey(node.path),
              ),
            ),
          );
        }
        delay = selected.partial ? Math.min(delay * 2, 5000) : 30000;
      } catch {
        if (isCurrent()) setReadFailed(true);
        delay = Math.min(delay * 2, 30000);
      } finally {
        if (request === controller) request = null;
        if (isCurrent() && !document.hidden) timer = setTimeout(() => void read(), delay);
      }
    };
    const stop = () => {
      clearTimeout(timer);
      request?.abort();
      request = null;
    };
    const visibilityChanged = () => {
      stop();
      if (!document.hidden) void read();
    };
    void read();
    document.addEventListener("visibilitychange", visibilityChanged);
    return () => {
      stop();
      document.removeEventListener("visibilitychange", visibilityChanged);
    };
  }, [active, kind, revision]);

  useEffect(
    () => () => {
      callback.current?.(false);
    },
    [],
  );
  const tree = useMemo(
    () => (listing ? buildSourceTree(listing.paths, listing.workingDirectory) : []),
    [listing],
  );
  const save = useCallback(
    async (next: Rules) => {
      if (!rules || saving.current) return;
      saving.current = true;
      setBusy(true);
      callback.current?.(true);
      setError(null);
      setRules(next);
      setUpdating(true);
      generation.current++;
      try {
        await requestJson<unknown>(url("/api/preferences/source-ignores"), "POST", {
          category: kind,
          paths: next.paths,
          includes: next.includes,
          filenames: next.filenames,
        });
      } catch {
        setRules(rules);
        setError("Could not confirm the save.");
      } finally {
        saving.current = false;
        setRevision((value) => value + 1);
        setBusy(false);
        callback.current?.(false);
      }
    },
    [kind, rules],
  );

  const { fileTree, nodesById } = useMemo(() => buildFileTree(tree, rules), [tree, rules]);
  useLayoutEffect(() => {
    if (!removedFocusedPath.current) return;
    removedFocusedPath.current = null;
    if (!fileTree.length && document.activeElement === document.body)
      sourcesRegion.current?.focus();
  }, [fileTree]);
  if (!active) return null;
  const names = [...(listing?.filenames ?? [])];
  for (const name of rules?.filenames ?? []) {
    if (!names.some((item) => filenameKey(item) === filenameKey(name))) names.push(name);
  }
  const nameCounts = new Map<string, number>();
  for (const path of listing?.paths ?? []) {
    const name = path.split(/[\\/]/).pop() ?? path;
    const key = filenameKey(name);
    nameCounts.set(key, (nameCounts.get(key) ?? 0) + 1);
  }
  return (
    <div class="source-preview">
      {error && (
        <div class="source-preview-error" role="alert">
          {error}
        </div>
      )}
      {readFailed && (
        <div class="source-preview-error" role="status">
          Could not update {kind}. Retrying…
        </div>
      )}
      {!rules || !listing ? (
        !readFailed && <div>Loading {kind}…</div>
      ) : (
        <>
          <section
            ref={sourcesRegion}
            class="source-preview-section"
            aria-label="Sources"
            tabIndex={-1}
          >
            {fileTree.length ? (
              <FileTree
                label={`${kind} sources`}
                nodes={fileTree}
                expandedIds={[...expanded]}
                onExpandedChange={(ids) => setExpanded(new Set(ids))}
                disabled={busy}
                onToggle={(id) => {
                  const focused = document.activeElement;
                  removedFocusedPath.current =
                    focused instanceof HTMLElement &&
                    focused.matches('[role="treeitem"]') &&
                    focused.dataset.value === id
                      ? id
                      : null;
                  const node = nodesById.get(id);
                  if (!node) return;
                  // A filename rule affects the display, not the location action. A mixed
                  // location becomes fully included; a wholly included location can be excluded.
                  const locationSelection = sourceSelection(node, rules, []);
                  void save({
                    ...rules,
                    ...setSourceIgnored(rules, node, locationSelection === "none"),
                  });
                }}
              />
            ) : (
              <div>No sources found.</div>
            )}
          </section>
          {kind === "instructions" && (
            <details class="source-preview-section source-preview-filenames">
              <summary class="source-preview-heading">Ignore by filename</summary>
              <div class="source-preview-names">
                {names.map((name) => {
                  const count = nameCounts.get(filenameKey(name)) ?? 0;
                  return (
                    <label class="source-preview-name-option" key={name}>
                      <input
                        type="checkbox"
                        disabled={busy}
                        checked={rules.filenames.some(
                          (item) => filenameKey(item) === filenameKey(name),
                        )}
                        onChange={() =>
                          void save({
                            ...rules,
                            filenames: rules.filenames.some(
                              (item) => filenameKey(item) === filenameKey(name),
                            )
                              ? rules.filenames.filter(
                                  (item) => filenameKey(item) !== filenameKey(name),
                                )
                              : [...rules.filenames, name],
                          })
                        }
                      />
                      <span>{name}</span>
                      {count > 0 && (
                        <span class="source-preview-muted">{formatSourceCount(count, kind)}</span>
                      )}
                    </label>
                  );
                })}
              </div>
            </details>
          )}
          <div class="source-preview-estimate" role="status">
            {formatEstimate(listing, kind)}
            {readFailed ? " · Out of date" : listing.partial || updating ? " · Updating…" : ""}
          </div>
        </>
      )}
    </div>
  );
}

function buildFileTree(tree: SourceNode[], rules: Rules | null) {
  const nodesById = new Map<string, SourceNode>();
  if (!rules) return { fileTree: [], nodesById };
  const filenameRules = new Set(rules.filenames.map(filenameKey));
  const toFileTreeNode = (node: SourceNode): FileTreeNode => {
    const id = pathKey(node.path);
    nodesById.set(id, node);
    let check: FileTreeNode["check"];
    return {
      id,
      name: node.name,
      kind: node.file ? "file" : "folder",
      detail: node.path,
      children: node.children.map(toFileTreeNode),
      // Resolve on first display, once per rule and listing snapshot.
      get check(): NonNullable<FileTreeNode["check"]> {
        if (check) return check;
        const byName = node.file && filenameRules.has(filenameKey(node.name));
        const selection = sourceSelection(node, rules, rules.filenames);
        check = {
          state: selection === "partial" ? "mixed" : selection === "none",
          disabled: byName,
          ...(byName ? { reason: "Excluded by filename" } : {}),
        };
        return check;
      },
    };
  };
  const fileTree = tree.map(toFileTreeNode);
  for (const path of [...rules.paths, ...rules.includes]) {
    if (!nodesById.has(pathKey(path))) {
      fileTree.push(toFileTreeNode({ name: path, path, children: [], count: 0, file: false }));
    }
  }
  return { fileTree, nodesById };
}

function formatSourceCount(count: number, kind: Kind): string {
  return `${count.toLocaleString()} ${count === 1 ? kind.slice(0, -1) : kind}`;
}

function formatEstimate(value: Preview, kind: Kind): string {
  return `${formatSourceCount(value.eligibleCount, kind)} eligible · ~${value.estimatedTokens.toLocaleString()} catalog tokens`;
}
