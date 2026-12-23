import { isRecord, isUserImage } from "../chat/ChatState.ts";
import { isBrowserLayout, type BrowserLayoutStore } from "../chat/browser/BrowserLayout.ts";
import type { UserImage } from "../sessions/transcript/Messages.ts";
import { decodeWorkspace, emptyWorkspace, encodeWorkspace } from "./WorkspaceState.ts";
import { errorMessage } from "../http/ErrorMessages.ts";
import type { ChatState } from "../chat/ChatState.ts";
import type { WorkspaceState } from "./WorkspaceState.ts";

export interface WorkspaceLoad {
  state: WorkspaceState;
  first: boolean;
  recoveredDrafts?: string[];
  cleanupError?: string;
  error: string | null;
}

interface SavedDraft {
  draft: string;
  draftVersion: number;
  draftImages: readonly UserImage[];
  draftImagesVersion: number;
}

// Browser-session persistence keeps ordinary draft writes separate from command journals.
export class WorkspacePersistence {
  private readonly storage: () => Storage;
  private readonly key: string;
  private readonly clearTranscriptNavigation: (id: string) => void;

  constructor(
    storage: () => Storage,
    key: string,
    clearTranscriptNavigation: (id: string) => void = () => {},
  ) {
    this.storage = storage;
    this.key = key;
    this.clearTranscriptNavigation = clearTranscriptNavigation;
  }

  load(): WorkspaceLoad {
    try {
      const storage = this.storage();
      const raw = storage.getItem(this.key);
      if (raw === null) return { state: emptyWorkspace(), first: true, error: null };

      let state: WorkspaceState;
      try {
        state = decodeWorkspace(raw);
      } catch {
        this.discard(storage);
        return { state: emptyWorkspace(), first: true, error: null };
      }

      const recoveredDrafts: string[] = [];
      const chats = state.chats;
      for (const [id, chat] of Object.entries(chats)) {
        const saved = storage.getItem(this.draftKey(id));
        if (saved === null) continue;
        const draft = decodeDraft(saved);
        if (!draft) {
          recoveredDrafts.push(id);
          continue;
        }
        chats[id] = {
          ...chat,
          ...(draft.draftVersion > chat.draftVersion
            ? { draft: draft.draft, draftVersion: draft.draftVersion }
            : {}),
          ...(draft.draftImagesVersion > chat.draftImagesVersion
            ? { draftImages: draft.draftImages, draftImagesVersion: draft.draftImagesVersion }
            : {}),
        };
      }
      // Finish reading before deleting anything: a failed read must be retryable.
      const loaded: WorkspaceLoad = { state, first: false, error: null };
      if (recoveredDrafts.length) loaded.recoveredDrafts = recoveredDrafts;
      for (const id of recoveredDrafts) {
        try {
          storage.removeItem(this.draftKey(id));
        } catch (cause) {
          loaded.cleanupError = errorMessage(cause);
        }
      }
      return loaded;
    } catch (cause) {
      return {
        state: emptyWorkspace(),
        first: false,
        error: `Saved workspace could not be read: ${errorMessage(cause)}`,
      };
    }
  }

  save(
    state: WorkspaceState,
    removedSessions: ReadonlySet<string> = new Set(),
  ): { cleanupError: string | null } {
    const storage = this.storage();
    storage.setItem(this.key, encodeWorkspace(state));
    let cleanupError: string | null = null;
    for (const [id, chat] of Object.entries(state.chats)) {
      try {
        const saved = storage.getItem(this.draftKey(id));
        if (saved === null) continue;
        const draft = decodeDraft(saved);
        if (
          !draft ||
          (draft.draftVersion <= chat.draftVersion &&
            draft.draftImagesVersion <= chat.draftImagesVersion)
        )
          storage.removeItem(this.draftKey(id));
      } catch (cause) {
        cleanupError = errorMessage(cause);
      }
    }
    for (const id of removedSessions) {
      if (Object.hasOwn(state.chats, id)) continue;
      try {
        storage.removeItem(this.draftKey(id));
        storage.removeItem(this.browserLayoutKey(id));
      } catch (cause) {
        cleanupError = errorMessage(cause);
      }
      try {
        this.clearTranscriptNavigation(id);
      } catch (cause) {
        cleanupError = errorMessage(cause);
      }
    }
    return { cleanupError };
  }

  saveDraft(id: string, chat: ChatState): void {
    const draft: SavedDraft = {
      draft: chat.draft,
      draftVersion: chat.draftVersion,
      draftImages: chat.draftImages,
      draftImagesVersion: chat.draftImagesVersion,
    };
    this.storage().setItem(this.draftKey(id), JSON.stringify(draft));
  }

  // Window placement is optional. Neither resizing nor a failed layout write should
  // rewrite the workspace journal or block sending messages.
  browserLayout(id: string): BrowserLayoutStore {
    const key = this.browserLayoutKey(id);
    return {
      load: () => {
        try {
          const raw = this.storage().getItem(key);
          if (!raw) return null;
          const layout: unknown = JSON.parse(raw);
          if (isBrowserLayout(layout)) return layout;
        } catch {
          // Unavailable or malformed placement falls back to the default window.
        }
        return null;
      },
      save: (layout) => {
        try {
          this.storage().setItem(key, JSON.stringify(layout));
        } catch {
          // The mounted viewer still owns its current layout.
        }
      },
    };
  }

  private browserLayoutKey(id: string): string {
    return `${this.key}.browser.v1.${encodeURIComponent(id)}`;
  }

  private discard(storage: Storage): void {
    const draftPrefix = `${this.key}.draft.`;
    const browserPrefix = `${this.key}.browser.`;
    const overlays: string[] = [];
    for (let index = 0; index < storage.length; index++) {
      const candidate = storage.key(index);
      if (candidate?.startsWith(draftPrefix) || candidate?.startsWith(browserPrefix))
        overlays.push(candidate);
    }
    for (const key of overlays) storage.removeItem(key);
    storage.removeItem(this.key);
  }

  private draftKey(id: string): string {
    return `${this.key}.draft.${encodeURIComponent(id)}`;
  }
}

function decodeDraft(raw: string): SavedDraft | null {
  let value: unknown;
  try {
    value = JSON.parse(raw);
  } catch {
    return null;
  }
  if (
    !isRecord(value) ||
    !Object.hasOwn(value, "draft") ||
    typeof value.draft !== "string" ||
    !Object.hasOwn(value, "draftVersion") ||
    typeof value.draftVersion !== "number" ||
    !Number.isSafeInteger(value.draftVersion) ||
    value.draftVersion < 0 ||
    !Array.isArray(value.draftImages) ||
    !value.draftImages.every(isUserImage) ||
    new Set(value.draftImages.map((image) => image.imageId)).size !== value.draftImages.length ||
    typeof value.draftImagesVersion !== "number" ||
    !Number.isSafeInteger(value.draftImagesVersion) ||
    value.draftImagesVersion < 0
  )
    return null;
  return {
    draft: value.draft,
    draftVersion: value.draftVersion,
    draftImages: value.draftImages,
    draftImagesVersion: value.draftImagesVersion,
  };
}
