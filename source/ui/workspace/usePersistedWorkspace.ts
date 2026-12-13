import { useCallback, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import {
  editDraft as updateDraft,
  appendDraftImage as appendImage,
  removeDraftImage as removeImage,
} from "../chat/ChatState.ts";
import type { UserImage } from "../sessions/transcript/Messages.ts";

import type { ChatState } from "../chat/ChatState.ts";
import {
  applySessionTitle,
  removeWorkspaceSessions,
  type WorkspaceState,
} from "./WorkspaceState.ts";
import { errorMessage } from "../http/ErrorMessages.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";
import type { WorkspaceLoad, WorkspacePersistence } from "./WorkspacePersistence.ts";

type StorageIssueKind = "read" | "write" | "cleanup";

export interface WorkspaceStorageIssue {
  kind: StorageIssueKind;
  message: string;
}

export interface PersistedWorkspace {
  state: WorkspaceState;
  loaded: { first: boolean; recoveredChats: string | null } | null;
  storageIssue: WorkspaceStorageIssue | null;
  access: WorkspaceCommandAccess;
  updateTitle(id: string, title: string | null): void;
  forgetSessions(ids: ReadonlySet<string>, activeId: string | null): void;
  isClosed(id: string): boolean;
  editDraft(id: string, text: string): boolean;
  appendDraftImage(id: string, image: UserImage): boolean;
  removeDraftImage(id: string, imageId: string): boolean;
  selectModel(id: string, selection: LlmSelection): boolean;
  retryStorage(): void;
}

function loadIssue(load: WorkspaceLoad): WorkspaceStorageIssue | null {
  if (load.error) return { kind: "read", message: load.error };
  if (load.cleanupError)
    return {
      kind: "cleanup",
      message: `Damaged drafts could not be cleared: ${load.cleanupError}`,
    };
  return null;
}

function loadedWorkspace({ first, error, state, recoveredDrafts }: WorkspaceLoad) {
  if (error) return null;
  if (!recoveredDrafts) return { first, recoveredChats: null };

  const titles = new Map<string, number>();
  for (const { title } of Object.values(state.chats))
    titles.set(title, (titles.get(title) ?? 0) + 1);
  const labels = recoveredDrafts.map((id) => {
    const title = state.chats[id]?.title;
    if (!title) return id;
    return titles.get(title) === 1 ? title : `${title} (${id})`;
  });
  return { first, recoveredChats: labels.join(", ") };
}

// Owns the workspace snapshot and its browser-session persistence lifecycle.
export function usePersistedWorkspace(persistence: WorkspacePersistence): PersistedWorkspace {
  const [initial] = useState(() => persistence.load());
  const [state, setState] = useState(initial.state);
  const current = useRef(initial.state);
  const pendingCleanup = useRef(new Set<string>());
  const closed = useRef(new Set<string>());
  const isClosed = useCallback((id: string) => closed.current.has(id), []);
  const [loaded, setLoaded] = useState(() => loadedWorkspace(initial));
  const [storageIssue, setStorageIssue] = useState(() => loadIssue(initial));
  const storageProblem = useRef<StorageIssueKind | null>(storageIssue?.kind ?? null);

  const reportCleanup = useCallback((error: string | null) => {
    if (error) {
      storageProblem.current = "cleanup";
      setStorageIssue({
        kind: "cleanup",
        message: `Workspace was saved, but old chat data could not be cleared: ${error}`,
      });
    } else if (storageProblem.current === "write" || storageProblem.current === "cleanup") {
      storageProblem.current = null;
      setStorageIssue(null);
    }
  }, []);

  const mounted = useRef(false);
  const titleTimer = useRef<number | undefined>(undefined);
  const cancelTitleSave = useCallback(() => {
    if (titleTimer.current === undefined) return;
    window.clearTimeout(titleTimer.current);
    titleTimer.current = undefined;
  }, []);
  const persist = useCallback(
    (draftId?: string): boolean => {
      const next = current.current;
      try {
        if (draftId) {
          const chat = next.chats[draftId];
          if (!chat) throw new Error("Draft chat is unavailable.");
          persistence.saveDraft(draftId, chat);
        } else {
          // Every full save (including a command journal) supersedes pending titles.
          cancelTitleSave();
          const { cleanupError } = persistence.save(next, pendingCleanup.current);
          if (!cleanupError) pendingCleanup.current.clear();
          reportCleanup(cleanupError);
        }
        return true;
      } catch (cause) {
        cancelTitleSave();
        storageProblem.current = "write";
        setStorageIssue({
          kind: "write",
          message: `Workspace could not be saved: ${errorMessage(cause)}`,
        });
        return false;
      }
    },
    [cancelTitleSave, persistence, reportCleanup],
  );

  const save = useCallback(
    (next: WorkspaceState, draftId?: string): boolean => {
      if (storageProblem.current === "read") return false;
      current.current = next;
      setState(next);
      return storageProblem.current !== "write" && persist(draftId);
    },
    [persist],
  );

  const flushTitles = useCallback(() => {
    if (titleTimer.current !== undefined) persist();
  }, [persist]);
  const updateTitle = useCallback(
    (id: string, title: string | null) => {
      if (!mounted.current || storageProblem.current === "read") return;
      const next = applySessionTitle(current.current, id, title);
      if (next === current.current) return;
      current.current = next;
      setState(next);
      if (storageProblem.current !== "write" && titleTimer.current === undefined)
        titleTimer.current = window.setTimeout(flushTitles, 50);
    },
    [flushTitles],
  );
  // A replacement workspace can load before passive unmount cleanup runs.
  useLayoutEffect(() => {
    mounted.current = true;
    function onVisibilityChange() {
      if (document.hidden) flushTitles();
    }
    document.addEventListener("visibilitychange", onVisibilityChange);
    document.addEventListener("freeze", flushTitles);
    window.addEventListener("pagehide", flushTitles);
    return () => {
      // A final stream event can arrive before its passive cleanup.
      mounted.current = false;
      document.removeEventListener("visibilitychange", onVisibilityChange);
      document.removeEventListener("freeze", flushTitles);
      window.removeEventListener("pagehide", flushTitles);
      flushTitles();
    };
  }, [flushTitles]);

  const forgetSessions = useCallback(
    (ids: ReadonlySet<string>, activeId: string | null) => {
      for (const id of ids) {
        closed.current.add(id);
        pendingCleanup.current.add(id);
      }
      save({ ...removeWorkspaceSessions(current.current, ids), activeId });
    },
    [save],
  );

  const updateChat = useCallback(
    (
      id: string,
      update: (previous: ChatState) => ChatState,
      draftOnly = false,
      lastSelection = current.current.lastSelection,
    ): boolean => {
      const previous = current.current.chats[id];
      if (!previous) return false;
      return save(
        {
          ...current.current,
          lastSelection,
          chats: { ...current.current.chats, [id]: update(previous) },
        },
        draftOnly ? id : undefined,
      );
    },
    [save],
  );
  const read = useCallback(() => current.current, []);
  const canPersist = useCallback(
    () => storageProblem.current !== "read" && storageProblem.current !== "write",
    [],
  );
  const access = useMemo<WorkspaceCommandAccess>(
    () => ({
      read,
      save: (next) => save(next),
      updateChat: (id, update, lastSelection) => updateChat(id, update, false, lastSelection),
      canPersist,
    }),
    [canPersist, read, save, updateChat],
  );

  const editDraft = useCallback(
    (id: string, text: string) => updateChat(id, (chat) => updateDraft(chat, text), true),
    [updateChat],
  );
  const appendDraftImage = useCallback(
    (id: string, image: UserImage) => updateChat(id, (chat) => appendImage(chat, image), true),
    [updateChat],
  );
  const removeDraftImage = useCallback(
    (id: string, imageId: string) => updateChat(id, (chat) => removeImage(chat, imageId), true),
    [updateChat],
  );
  const selectModel = useCallback(
    (id: string, selection: LlmSelection) =>
      updateChat(id, (chat) => ({ ...chat, selection }), false, selection),
    [updateChat],
  );

  const retryStorage = useCallback(() => {
    if (storageProblem.current === "read") {
      const restored = persistence.load();
      const issue = loadIssue(restored);
      storageProblem.current = issue?.kind ?? null;
      setStorageIssue(issue);
      if (restored.error) return;
      current.current = restored.state;
      setState(restored.state);
      setLoaded(loadedWorkspace(restored));
      return;
    }
    if (storageProblem.current !== "write" && storageProblem.current !== "cleanup") return;
    persist();
  }, [persistence, persist]);

  return {
    state,
    loaded,
    storageIssue,
    access,
    updateTitle,
    forgetSessions,
    isClosed,
    editDraft,
    appendDraftImage,
    removeDraftImage,
    selectModel,
    retryStorage,
  };
}
