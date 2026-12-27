import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import { RequestError } from "../http/RequestError.ts";
import { errorMessage } from "../http/ErrorMessages.ts";
import { mergeWorkspaceSessions } from "./WorkspaceState.ts";
import type { PersistedWorkspace } from "./usePersistedWorkspace.ts";
import { WorkspaceDiscovery } from "./WorkspaceDiscovery.ts";

const idPattern = /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i;

function hashSessionId(): string | null {
  const hash = window.location.hash.slice(1);
  return idPattern.test(hash) ? hash.toLowerCase() : null;
}

function syncHash(activeId: string | null): void {
  window.history.replaceState(
    null,
    "",
    `${window.location.pathname}${window.location.search}${activeId ? `#${activeId}` : ""}`,
  );
}

export function useWorkspaceNavigation(
  client: SessionClient,
  {
    state,
    loaded,
    access,
    forgetSessions,
    isClosed,
  }: Pick<PersistedWorkspace, "state" | "loaded" | "access" | "forgetSessions" | "isClosed">,
  isSnoozed: (id: string) => boolean,
  hidesSession: (id: string) => boolean,
  isClosing: (id: string) => boolean,
) {
  const [ready, setReady] = useState(false);
  const [lastUsedSelection, setLastUsedSelection] = useState<LlmSelection | null>(null);
  const [initialLinkPending, setInitialLinkPending] = useState(
    () => state.activeId === null && hashSessionId() !== null,
  );
  const [error, setError] = useState<string | null>(null);
  const initialized = useRef(false);
  const discovery = useRef<WorkspaceDiscovery | null>(null);
  // Keep the last committed strip. On initial restore there is no observed strip to fall back to.
  const visibleStrip = useRef<readonly string[]>([]);
  const recordVisibleStrip = useCallback((ids: readonly string[]) => {
    visibleStrip.current = ids;
  }, []);
  const canOpen = useCallback(
    (id: string) => !isClosed(id) && !isSnoozed(id) && !hidesSession(id) && !isClosing(id),
    [isClosed, isSnoozed, hidesSession, isClosing],
  );
  const activeAfterTabsDisappear = useCallback(
    (activeId: string | null, disappearing: ReadonlySet<string>) => {
      if (!activeId || !disappearing.has(activeId)) return activeId;
      const tabs = visibleStrip.current;
      const index = tabs.indexOf(activeId);
      if (index < 0) return null;
      const survives = (id: string) => !disappearing.has(id) && canOpen(id);
      return (
        tabs.slice(index + 1).find(survives) ?? tabs.slice(0, index).findLast(survives) ?? null
      );
    },
    [canOpen],
  );
  const selectAfterTabDisappears = useCallback(
    (id: string) => {
      const workspace = access.read();
      if (workspace.activeId !== id) return;
      const activeId = activeAfterTabsDisappear(id, new Set([id]));
      access.save({ ...workspace, activeId });
      syncHash(activeId);
    },
    [access, activeAfterTabsDisappear],
  );
  const membership = useMemo(
    () => ({
      refresh: () => discovery.current?.refresh(),
      pause: () => discovery.current?.pause(),
    }),
    [],
  );
  const forget = useCallback(
    (ids: Iterable<string>) => {
      const removed = new Set([...ids].filter((id) => !isClosed(id)));
      if (removed.size)
        forgetSessions(removed, activeAfterTabsDisappear(access.read().activeId, removed));
    },
    [access, forgetSessions, isClosed, activeAfterTabsDisappear],
  );
  const open = useCallback(
    (id: string) => {
      if (!canOpen(id)) return;
      setInitialLinkPending(false);
      // Supersede any pending hash navigation, even when reselecting this tab.
      syncHash(id);
      const workspace = access.read();
      if (workspace.activeId !== id)
        access.save({ ...mergeWorkspaceSessions(workspace, [id]), activeId: id });
    },
    [access, canOpen],
  );
  const openNewChat = useCallback(() => {
    setInitialLinkPending(false);
    const workspace = access.read();
    if (workspace.activeId !== null) access.save({ ...workspace, activeId: null });
    syncHash(null);
  }, [access]);

  useEffect(() => {
    if (!loaded) return;
    const sync = new WorkspaceDiscovery(client, {
      knownIds: () => Object.keys(access.read().chats),
      reconciled({ knownAtStart, listed, latestSelection }) {
        // A local chat promoted during pagination might not appear in these pages yet.
        forget(knownAtStart.filter((id) => !listed.has(id) && !hidesSession(id)));
        const previous = access.read();
        const workspace = mergeWorkspaceSessions(
          previous,
          [...listed].filter((id) => !isClosed(id) && !hidesSession(id)),
        );
        const hash = initialized.current ? null : hashSessionId();
        const activeId = hash && listed.has(hash) && canOpen(hash) ? hash : workspace.activeId;
        if (workspace !== previous || activeId !== previous.activeId)
          access.save({ ...workspace, activeId });
        if (!initialized.current) {
          initialized.current = true;
          setLastUsedSelection(latestSelection);
          setInitialLinkPending(false);
          setReady(true);
        }
        setError(null);
      },
      failed(cause) {
        setInitialLinkPending(false);
        setError(`Could not load chats: ${errorMessage(cause)}`);
      },
    });
    discovery.current = sync;
    if (!document.hidden) sync.refresh();
    return () => {
      sync.pause();
      discovery.current = null;
    };
  }, [client, loaded, access, forget, isClosed, hidesSession, canOpen]);

  useEffect(() => {
    if (ready) syncHash(state.activeId);
  }, [ready, state.activeId]);
  useEffect(() => {
    if (!ready) return;
    let checking: AbortController | null = null;
    async function hashChanged() {
      checking?.abort();
      const id = hashSessionId();
      if (!window.location.hash) {
        openNewChat();
        return;
      }
      if (!id || !canOpen(id)) {
        syncHash(access.read().activeId);
        return;
      }
      if (access.read().activeId === id) return;
      const controller = new AbortController();
      checking = controller;
      try {
        const workspace = access.read();
        if (!workspace.tabs.includes(id)) {
          const prepared = await client.getSessionPreparation(id, controller.signal);
          if (controller.signal.aborted || hashSessionId() !== id) return;
          if (prepared?.status === "prepared") {
            syncHash(access.read().activeId);
            return;
          }
        }
        const snapshot = await client.getSnapshot(id, controller.signal);
        if (controller.signal.aborted || hashSessionId() !== id) return;
        if (snapshot.sessionId === id) open(id);
      } catch (cause) {
        if (controller.signal.aborted || hashSessionId() !== id) return;
        if (cause instanceof RequestError && cause.status === 404) forget([id]);
      }
      if (!controller.signal.aborted && hashSessionId() === id) syncHash(access.read().activeId);
    }
    function checkHash() {
      void hashChanged();
    }
    window.addEventListener("hashchange", checkHash);
    return () => {
      checking?.abort();
      window.removeEventListener("hashchange", checkHash);
    };
  }, [client, access, forget, canOpen, open, openNewChat, ready]);

  return {
    ready,
    initialLinkPending,
    error,
    membership,
    open,
    openNewChat,
    recordVisibleStrip,
    selectAfterTabDisappears,
    forget,
    lastUsedSelection,
  };
}
