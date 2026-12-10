import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import { DirectoryClient, type DirectoryEntry } from "../folder-browser/DirectoryClient.ts";
import type { sourceChecks } from "./sourceRules.ts";
import { buildSourceCatalog, projectSourceTree } from "./sourceTree.ts";

interface SourceBranch {
  directories?: readonly DirectoryEntry[];
  cursor?: string | null;
  loading: boolean;
  failed?: boolean;
}

export function useSourceDirectories(
  catalog: ReturnType<typeof buildSourceCatalog>,
  checks: ReturnType<typeof sourceChecks>,
) {
  const client = useMemo(() => new DirectoryClient(new URL(window.location.origin)), []);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set([catalog.rootId]));
  const [branches, setBranches] = useState(new Map<string, SourceBranch>());
  const requests = useRef(new Map<string, AbortController>());
  const tree = useMemo(
    () => projectSourceTree(catalog, branches, expanded, checks),
    [catalog, branches, expanded, checks],
  );

  const read = useCallback(
    (id: string, path: string, cursor?: string | null) => {
      if (requests.current.has(id)) return;
      const controller = new AbortController();
      requests.current.set(id, controller);
      setBranches((previous) => new Map(previous).set(id, { ...previous.get(id), loading: true }));
      const finish = (update: (previous: SourceBranch) => SourceBranch) => {
        if (controller.signal.aborted || requests.current.get(id) !== controller) return;
        requests.current.delete(id);
        setBranches((previous) => {
          const branch = previous.get(id);
          return branch ? new Map(previous).set(id, update(branch)) : previous;
        });
      };
      void client.list(path, undefined, controller.signal, cursor ?? undefined).then(
        (page) =>
          finish((branch) => ({
            directories: [...(cursor ? (branch.directories ?? []) : []), ...page.directories],
            cursor: page.nextCursor ?? null,
            loading: false,
          })),
        () => finish((branch) => ({ ...branch, loading: false, failed: true })),
      );
    },
    [client],
  );

  const { reachable, visibleExpansions } = tree;
  useEffect(() => {
    for (const [id, controller] of requests.current) {
      if (reachable.has(id)) continue;
      controller.abort();
      requests.current.delete(id);
    }
    // Drop collapsed page caches and hidden expansion IDs, including those below a collapse.
    if ([...branches.keys()].some((id) => !reachable.has(id)))
      setBranches((previous) => new Map([...previous].filter(([id]) => reachable.has(id))));
    if (expanded.size !== visibleExpansions.size) setExpanded(visibleExpansions);
    for (const [id, path] of reachable) {
      if (!branches.has(id)) read(id, path);
    }
  }, [branches, expanded, reachable, visibleExpansions, read]);

  useEffect(() => {
    const pending = requests.current;
    return () => {
      for (const controller of pending.values()) controller.abort();
      pending.clear();
    };
  }, []);

  return {
    ...tree,
    branches,
    expanded,
    setExpanded: (ids: readonly string[]) => setExpanded(new Set(ids)),
    readMore(id: string) {
      const path = reachable.get(id);
      if (path !== undefined) read(id, path, branches.get(id)?.cursor);
    },
  };
}
