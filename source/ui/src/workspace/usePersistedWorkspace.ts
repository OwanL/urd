import { useLayoutEffect, useReducer, useState } from "preact/hooks";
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
import type { WorkspaceCommandAccess } from "./commands/WorkspaceCommands.ts";
import type { WorkspaceLoad, WorkspacePersistence } from "./WorkspacePersistence.ts";

type StorageIssueKind = "read" | "write" | "cleanup";

export interface WorkspaceStorageIssue {
  kind: StorageIssueKind;
  message: string;
}

export type PersistedWorkspace = ReturnType<typeof createPersistedWorkspace>;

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

export function usePersistedWorkspace(persistence: WorkspacePersistence) {
  const [, render] = useReducer((version: number, _: void) => version + 1, 0);
  const [workspace] = useState(() => createPersistedWorkspace(persistence, render));
  useLayoutEffect(() => workspace.mount(), [workspace]);
  return workspace;
}

// Commands read the same state we persist, even before the next render. Draft-only
// writes wake the owning pane, not the tab strip, Settings or other workspace views.
export function createPersistedWorkspace(persistence: WorkspacePersistence, render: () => void) {
  const initial = persistence.load();
  const closed = new Set<string>();
  const pendingCleanup = new Set<string>();
  const draftListeners = new Set<() => void>();
  let mounted = false;
  let titleTimer: number | undefined;

  function cancelTitleSave() {
    window.clearTimeout(titleTimer);
    titleTimer = undefined;
  }

  function report(issue: WorkspaceStorageIssue | null) {
    if (issue === workspace.storageIssue) return;
    workspace.storageIssue = issue;
    render();
  }

  function persist(draftId?: string): boolean {
    const { state } = workspace;
    try {
      if (draftId) {
        const chat = state.chats[draftId];
        if (!chat) throw new Error("Draft chat is unavailable.");
        persistence.saveDraft(draftId, chat);
      } else {
        // Full saves (including command journals) supersede pending titles.
        cancelTitleSave();
        const { cleanupError } = persistence.save(state, pendingCleanup);
        if (!cleanupError) pendingCleanup.clear();
        report(
          cleanupError
            ? {
                kind: "cleanup",
                message: `Workspace was saved, but old chat data could not be cleared: ${cleanupError}`,
              }
            : null,
        );
      }
      return true;
    } catch (cause) {
      cancelTitleSave();
      report({ kind: "write", message: `Workspace could not be saved: ${errorMessage(cause)}` });
      return false;
    }
  }

  function save(next: WorkspaceState, draftId?: string): boolean {
    // Late draft callbacks must not overwrite a replacement workspace's overlay.
    if ((draftId && !mounted) || workspace.storageIssue?.kind === "read") return false;
    workspace.state = next;
    if (draftId) {
      for (const listener of draftListeners) listener();
    } else render();
    return workspace.storageIssue?.kind !== "write" && persist(draftId);
  }

  function updateChat(
    id: string,
    update: (previous: ChatState) => ChatState,
    selection?: LlmSelection | "draft",
  ): boolean {
    const { state } = workspace;
    const previous = state.chats[id];
    if (!previous) return false;
    const chats = { ...state.chats, [id]: update(previous) };
    if (selection === "draft") return save({ ...state, chats }, id);
    return save({ ...state, chats, lastSelection: selection ?? state.lastSelection });
  }

  function flushTitles() {
    if (titleTimer !== undefined) persist();
  }

  function mount() {
    mounted = true;
    function onVisibilityChange() {
      if (document.hidden) flushTitles();
    }
    document.addEventListener("visibilitychange", onVisibilityChange);
    document.addEventListener("freeze", flushTitles);
    window.addEventListener("pagehide", flushTitles);
    return () => {
      // A replacement can load and a final stream event arrive before passive cleanup.
      mounted = false;
      document.removeEventListener("visibilitychange", onVisibilityChange);
      document.removeEventListener("freeze", flushTitles);
      window.removeEventListener("pagehide", flushTitles);
      flushTitles();
    };
  }

  const access: WorkspaceCommandAccess = {
    read: () => workspace.state,
    save,
    updateChat,
    canPersist: () =>
      workspace.storageIssue?.kind !== "read" && workspace.storageIssue?.kind !== "write",
  };
  const workspace = {
    state: initial.state,
    loaded: loadedWorkspace(initial),
    storageIssue: loadIssue(initial),
    access,
    mount,
    subscribeDrafts(listener: () => void) {
      draftListeners.add(listener);
      return () => draftListeners.delete(listener);
    },
    updateTitle(id: string, title: string | null) {
      if (!mounted || workspace.storageIssue?.kind === "read") return;
      const next = applySessionTitle(workspace.state, id, title);
      if (next === workspace.state) return;
      workspace.state = next;
      render();
      if (access.canPersist() && titleTimer === undefined)
        titleTimer = window.setTimeout(flushTitles, 50);
    },
    forgetSessions(ids: ReadonlySet<string>, activeId: string | null) {
      for (const id of ids) {
        closed.add(id);
        pendingCleanup.add(id);
      }
      save({ ...removeWorkspaceSessions(workspace.state, ids), activeId });
    },
    isClosed: (id: string) => closed.has(id),
    editDraft: (id: string, text: string) =>
      updateChat(id, (chat) => updateDraft(chat, text), "draft"),
    appendDraftImage: (id: string, image: UserImage) =>
      updateChat(id, (chat) => appendImage(chat, image), "draft"),
    removeDraftImage: (id: string, imageId: string) =>
      updateChat(id, (chat) => removeImage(chat, imageId), "draft"),
    selectModel: (id: string, selection: LlmSelection) =>
      updateChat(id, (chat) => ({ ...chat, selection }), selection),
    retryStorage() {
      if (!workspace.storageIssue) return;
      if (workspace.storageIssue.kind !== "read") {
        persist();
        return;
      }
      const restored = persistence.load();
      if (!restored.error) {
        workspace.state = restored.state;
        workspace.loaded = loadedWorkspace(restored);
      }
      report(loadIssue(restored));
    },
  };
  return workspace;
}
