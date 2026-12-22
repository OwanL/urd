import { render } from "preact";
import { useState } from "preact/hooks";
import "../../../src/base.css";
import { newChat } from "../../../src/chat/ChatState.ts";
import { MessageEditingContext } from "../../../src/chat/message-editing/EditableMessage.tsx";
import { MessageEditing } from "../../../src/chat/message-editing/MessageEditing.ts";
import { BlockContent } from "../../../src/chat/transcript/BlockContent.tsx";
import "../../../src/chat/transcript/transcript.css";
import { ViewportActivity } from "../../../src/chat/transcript/viewport/ViewportActivity.ts";
import { useImageUploads } from "../../../src/chat/user-images/useImageUploads.ts";
import { SessionClient } from "../../../src/sessions/SessionClient.ts";
import { ReceiptRequests } from "../../../src/workspace/commands/ReceiptRequests.ts";
import { selection } from "../../sessions/SessionClientFixtures.ts";

const entry = { executionId: "run", entryId: "message", kind: "user", historyRevision: 1 } as const;
const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
const text = "Example prompt";
const source = { start: 0, end: text.length };
const from = {
  message: { executionId: "run", messageId: "message", role: "user", historyRevision: 1 },
  segmentIndex: 0,
  utf8Offset: 0,
} as const;
const facts =
  location.search === "?read"
    ? {
        from,
        availableThrough: { ...from, utf8Offset: text.length },
        isClosed: true,
        finalOutputCommitted: false,
      }
    : null;

function Fixture() {
  const [chat, setChat] = useState(() => newChat(null));
  const [mounted, setMounted] = useState(true);
  const uploads = useImageUploads("chat", entry, [], () => false);
  const [controller] = useState(() => {
    // Save reads its journal immediately, before the next render.
    let current = chat;
    return new MessageEditing(
      client,
      {
        read: () => ({ chats: { chat: current } }),
        updateChat: (_id, update) => {
          current = update(current);
          setChat(current);
          return true;
        },
        canPersist: () => true,
      },
      new ReceiptRequests(() => {}),
      () => {},
    );
  });
  return (
    <div style={{ position: "absolute", insetInline: 0, paddingBottom: 24 }}>
      <input aria-label="Outside editor" />
      <button type="button" onClick={() => setMounted(!mounted)}>
        Toggle row
      </button>
      {mounted && (
        <MessageEditingContext.Provider
          value={{
            controller,
            sessionId: "chat",
            draft: chat.messageEdit,
            checkingReceipt: false,
            uploads,
            active: true,
            selection,
            canEdit: true,
          }}
        >
          <BlockContent
            client={client}
            sessionId="chat"
            viewport={viewport}
            first
            last
            editable
            row={{
              entryOrder: 0,
              entry: { entry, text: facts, tool: null, createdAt: null },
              toolLabel: null,
              child: null,
              fold: null,
              managedImages: [],
            }}
            block={{
              id: entry.entryId,
              entryOrder: 0,
              contentStamp: entry.entryId,
              kind: "markdown",
              markdown: {
                id: entry.entryId,
                representationVersion: 1,
                identity: { entryId: entry.entryId, messageId: entry.entryId, entryOrder: 0 },
                order: 0,
                kind: "markdown",
                source,
                contentStamp: entry.entryId,
                geometry: { textUtf8Bytes: text.length, lineBreaks: 0 },
                contexts: [{ kind: "paragraph", sourceStart: 0 }],
                text: [{ context: 1, kind: "text", text, source }],
                values: [],
              },
            }}
          />
        </MessageEditingContext.Provider>
      )}
    </div>
  );
}

render(<Fixture />, document.body);
