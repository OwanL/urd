import { render } from "preact";
import { useState } from "preact/hooks";
import "../../base.css";
import { newChat } from "../../chat/ChatState.ts";
import {
  EditableMessage,
  MessageEditingContext,
} from "../../chat/message-editing/EditableMessage.tsx";
import { MessageEditing } from "../../chat/message-editing/MessageEditing.ts";
import "../../chat/transcript/transcript.css";
import { useImageUploads } from "../../chat/user-images/useImageUploads.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";

const entry = { executionId: "run", entryId: "message", kind: "user", historyRevision: 1 } as const;
const client = new SessionClient(new URL(location.href));

function Fixture() {
  const [chat, setChat] = useState(() => newChat(null));
  const uploads = useImageUploads("chat", entry, [], () => false);
  const controller = new MessageEditing(
    client,
    {
      read: () => ({ chats: { chat } }),
      updateChat: (_id, update) => {
        setChat(update);
        return true;
      },
      canPersist: () => true,
    },
    () => {},
  );
  return (
    <div style={{ position: "absolute", insetInline: 0, paddingBottom: 24 }}>
      <MessageEditingContext.Provider
        value={{
          controller,
          sessionId: "chat",
          draft: chat.messageEdit,
          uploads,
          active: true,
          selection: null,
          canEdit: true,
        }}
      >
        <EditableMessage entry={entry}>
          <div class="message message-user" style={{ marginBottom: 0 }}>
            Example prompt
          </div>
        </EditableMessage>
      </MessageEditingContext.Provider>
    </div>
  );
}

render(<Fixture />, document.body);
