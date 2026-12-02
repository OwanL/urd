import type { ComponentChildren } from "preact";
import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { Composer } from "../../../chat/composer/Composer.tsx";
import { IconButton } from "../../../controls/IconButton.tsx";
import { ChatTabs } from "../../../workspace/tabs/ChatTabs.tsx";
import "../../../workspace/workspace.css";
import "../../../chat/chat.css";
import "../../../chat/transcript/transcript.css";
import "./frame.css";

export function ChatFrame({
  children,
  busy,
  waiting,
  holdScroll,
}: {
  children: ComponentChildren;
  busy: boolean;
  waiting: boolean;
  holdScroll?: (transcript: HTMLElement) => boolean;
}) {
  const input = useRef<HTMLTextAreaElement>(null);
  const newChat = useRef<HTMLButtonElement>(null);
  const [draft, setDraft] = useState("");
  const transcript = useRef<HTMLDivElement>(null);
  const following = useRef(true);
  useLayoutEffect(() => {
    const node = transcript.current;
    if (!node || !following.current || node.contains(document.activeElement) || holdScroll?.(node))
      return;
    const selection = document.getSelection();
    if (selection && !selection.isCollapsed && node.contains(selection.anchorNode)) return;
    node.scrollTop = node.scrollHeight;
  }, [children, holdScroll]);

  return (
    <main class="workspace transcript-fold-frame">
      <header class="top-strip">
        <ChatTabs
          tabs={[
            {
              id: "transcript-fold-preview",
              title: "Restoring scroll position",
              pinned: false,
              status: busy ? "running" : "idle",
              closeAvailable: false,
              snoozeAvailable: false,
              closing: false,
            },
          ]}
          activeId="transcript-fold-preview"
          unread={new Set()}
          emptyFocusTarget={newChat}
          onOpen={() => {}}
          canArrange={false}
          onTogglePin={() => false}
          onClose={async () => {}}
          onSnooze={async () => null}
          onReorder={() => false}
        />
        <IconButton buttonRef={newChat} icon="plus" label="New chat" placement="below" disabled />
        <IconButton icon="settings" label="Settings" placement="below" disabled />
      </header>
      <section
        class="chat-view"
        id="chat-view"
        role="tabpanel"
        aria-labelledby="tab-transcript-fold-preview"
      >
        <div class="transcript-area">
          <div
            class="transcript"
            role="region"
            tabIndex={0}
            aria-label="Transcript"
            ref={transcript}
            onScroll={({ currentTarget: node }) => {
              following.current = node.scrollHeight - node.clientHeight - node.scrollTop < 8;
            }}
          >
            <div class="messages">{children}</div>
          </div>
        </div>
        <Composer
          input={input}
          text={draft}
          hasImages={false}
          imagePreviews={null}
          onTextChange={setDraft}
          models={[]}
          modelKey={null}
          modelLabel="GPT-5.5"
          onModelChange={() => {}}
          hasProviders={true}
          loadingModels={false}
          refreshingModels={false}
          modelsError={null}
          onSetUpProvider={() => {}}
          reasoningEffort={null}
          reasoningOptions={[]}
          onReasoningChange={() => {}}
          selectionLocked
          configurationPending={false}
          canSend={false}
          canContinue={false}
          continuationAvailable={false}
          working={busy}
          backgroundWork={waiting}
          stopping={false}
          canStop={false}
          activityEnabled={false}
          onSend={() => {}}
          onContinue={() => {}}
          onStop={() => {}}
        />
      </section>
    </main>
  );
}
