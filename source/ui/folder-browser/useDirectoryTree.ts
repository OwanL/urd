import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import type { FileTreeNode } from "../controls/FileTree.tsx";
import { RequestError } from "../http/RequestError.ts";
import { DirectoryClient, type DirectoryEntry, type DirectoryListing } from "./DirectoryClient.ts";
import { folderBreadcrumbs } from "./FolderPath.ts";

export interface DirectoryBranch {
  listing?: DirectoryListing;
  filter: string;
  filterable: boolean;
  loading: boolean;
  error?: string;
}

type BranchPath = string | null;

// Only expanded, reachable folders retain children. Changing the location drops the old tree.
export function useDirectoryTree(initialPath: BranchPath) {
  const client = useMemo(() => new DirectoryClient(new URL(window.location.origin)), []);
  const requests = useRef(new Map<BranchPath, AbortController>());
  const locationRequest = useRef<AbortController | null>(null);
  const initial = useRef(initialPath);
  const [location, setLocation] = useState<DirectoryListing | null>(null);
  const [locating, setLocating] = useState(true);
  const [locationError, setLocationError] = useState<string | null>(null);
  const [locationTarget, setLocationTarget] = useState(initialPath);
  const [branches, setBranches] = useState(new Map<BranchPath, DirectoryBranch>());
  const [expanded, setExpanded] = useState<string[]>([]);

  const browse = useCallback(
    (path: BranchPath) => {
      locationRequest.current?.abort();
      const controller = new AbortController();
      locationRequest.current = controller;
      setLocationTarget(path);
      setLocating(true);
      setLocationError(null);
      void client
        .list(path, undefined, controller.signal)
        .then((listing) => {
          if (controller.signal.aborted) return;
          for (const request of requests.current.values()) request.abort();
          requests.current.clear();
          setLocation(listing);
          setBranches(
            new Map([
              [
                listing.path,
                { listing, filter: "", filterable: listing.truncated, loading: false },
              ],
            ]),
          );
          setExpanded(listing.path === null ? [] : [listing.path]);
          setLocating(false);
        })
        .catch((cause: unknown) => {
          if (controller.signal.aborted) return;
          setLocationError(readFailure(cause));
          setLocating(false);
        });
    },
    [client],
  );
  useEffect(() => {
    browse(initial.current);
    const activeRequests = requests.current;
    return () => {
      locationRequest.current?.abort();
      for (const request of activeRequests.values()) request.abort();
      activeRequests.clear();
    };
  }, [browse]);

  const readBranch = useCallback(
    (path: BranchPath, filter: string) => {
      const controller = new AbortController();
      requests.current.get(path)?.abort();
      requests.current.set(path, controller);
      setBranches((previous) => {
        const current = previous.get(path);
        return new Map(previous).set(path, {
          ...(current?.listing && { listing: current.listing }),
          filter,
          filterable: current?.filterable ?? false,
          loading: true,
        });
      });
      const finish = (change: { listing: DirectoryListing } | { error: string }) => {
        if (controller.signal.aborted) return;
        requests.current.delete(path);
        setBranches((previous) => {
          const current = previous.get(path);
          if (!current) return previous;
          return new Map(previous).set(path, {
            ...current,
            ...change,
            filterable: current.filterable || ("listing" in change && change.listing.truncated),
            loading: false,
          });
        });
      };
      void client
        .list(path, filter, controller.signal)
        .then((listing) => finish({ listing }))
        .catch((cause: unknown) => finish({ error: readFailure(cause) }));
    },
    [client],
  );

  const { nodes, reachable } = useMemo(() => {
    const reachable = new Set<BranchPath>();
    const open = new Set(expanded);
    const entry = ({ path, name }: DirectoryEntry): FileTreeNode => {
      if (open.has(path)) reachable.add(path);
      const listing = branches.get(path)?.listing;
      return {
        id: path,
        name,
        detail: path,
        kind: "folder",
        expandable: true,
        children: open.has(path) ? (listing?.directories.map(entry) ?? []) : [],
      };
    };
    if (!location) return { nodes: [], reachable };
    reachable.add(location.path);
    const nodes =
      location.path === null
        ? (branches.get(null)?.listing?.directories.map(entry) ?? [])
        : [
            entry({
              path: location.path,
              name: folderBreadcrumbs(location.path).at(-1)?.name ?? location.path,
            }),
          ];
    return { nodes, reachable };
  }, [branches, expanded, location]);

  useEffect(() => {
    for (const [path, request] of requests.current) {
      if (reachable.has(path)) continue;
      request.abort();
      requests.current.delete(path);
    }
    if ([...branches.keys()].some((path) => !reachable.has(path))) {
      setBranches((previous) => new Map([...previous].filter(([path]) => reachable.has(path))));
    }
    // Forget expansions hidden by collapse or filtering so reopening does not fan out reads.
    if (expanded.some((path) => !reachable.has(path))) {
      setExpanded((previous) => previous.filter((path) => reachable.has(path)));
    }
    for (const path of reachable) {
      if (!branches.has(path) && !requests.current.has(path)) readBranch(path, "");
    }
  }, [branches, expanded, reachable, readBranch]);

  return {
    location,
    locating,
    locationError,
    locationTarget,
    clearLocationError: () => setLocationError(null),
    browse,
    nodes,
    expanded,
    setExpanded,
    branches,
    readBranch,
  };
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
