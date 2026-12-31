import { useRef, useState } from "preact/hooks";
import { newChat } from "../../chat/ChatState.ts";
import { uploadUserImage } from "../../chat/user-images/UserImageClient.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
import { NewChatDraft } from "./NewChatDraft.ts";
import { NewChatImages } from "./NewChatImages.ts";
import type { WorkspaceCommandAccess } from "../commands/WorkspaceCommands.ts";
import { useNewChatImages } from "./useNewChatImages.ts";

// Kept only until the staged chat replaces the foreground draft.
export interface PromotedChat {
  id: string;
  submission: UserMessageSubmission;
  failed?: boolean;
}

export function useNewChatDraft(client: SessionClient, workspace: WorkspaceCommandAccess) {
  const [promotedChat, setPromotedChat] = useState<PromotedChat | null>(null);
  const input = useRef<HTMLTextAreaElement>(null);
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
          const saved = workspace.save({
            ...current,
            activeId: foreground ? id : current.activeId,
            tabs: [...current.tabs, id],
            chats: {
              ...current.chats,
              [id]: { ...newChat(selection), knownExecutionId: receipt.executionId },
            },
          });
          if (saved && foreground) setPromotedChat({ id, submission: receipt.submission });
          return saved;
        },
      }),
  );
  const view = draft.view;
  // Keep the same local image URLs until the accepted chat takes over.
  const images = useNewChatImages(
    draft,
    blobs,
    promotedChat?.submission.imageIds ?? view.state.imageIds,
  );
  return { draft, view, input, images, promotedChat, setPromotedChat };
}
