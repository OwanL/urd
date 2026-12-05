import { useCallback, useRef, useState } from "preact/hooks";
import { newChat } from "../chat/ChatState.ts";
import { uploadUserImage } from "../chat/user-images/UserImageClient.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import { NewChatDraft } from "./NewChatDraft.ts";
import { NewChatImages } from "./NewChatImages.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";
import { useNewChatImages } from "./useNewChatImages.ts";

export function useNewChatDraft(
  client: SessionClient,
  workspace: WorkspaceCommandAccess,
  onForegroundPromotion: (id: string) => void,
) {
  const input = useRef<HTMLTextAreaElement>(null);
  const handoffFocus = useRef<string | null>(null);
  const [, changed] = useState(0);
  const [blobs] = useState(() => new NewChatImages());
  const [draft] = useState(
    () =>
      new NewChatDraft(client, {
        storage: () => sessionStorage,
        images: {
          read: (id) => blobs.read(id),
          upload: uploadUserImage,
          remove: (ids) => blobs.remove(ids),
        },
        changed: () => changed((version) => version + 1),
        promote: (receipt, selection) => {
          if (!workspace.canPersist()) return false;
          const id = receipt.sessionId;
          const current = workspace.read();
          // A previous save may already have materialized the chat before draft cleanup failed.
          if (current.tabs.includes(id)) return true;
          const foreground = current.activeId === null;
          if (foreground && input.current?.closest(".chat-view")?.contains(document.activeElement))
            handoffFocus.current = id;
          const saved = workspace.save({
            ...current,
            activeId: foreground ? id : current.activeId,
            tabs: [...current.tabs, id],
            chats: {
              ...current.chats,
              [id]: { ...newChat(selection), knownExecutionId: receipt.executionId },
            },
          });
          if (saved && foreground) onForegroundPromotion(id);
          return saved;
        },
      }),
  );
  const view = draft.view;
  const images = useNewChatImages(draft, blobs, view.state.imageIds);
  const focusPromotedComposer = useCallback((id: string, node: HTMLTextAreaElement | null) => {
    if (handoffFocus.current !== id) return;
    handoffFocus.current = null;
    if (document.activeElement === document.body && node?.getClientRects().length)
      node.focus({ preventScroll: true });
  }, []);
  return { draft, view, input, images, focusPromotedComposer };
}
