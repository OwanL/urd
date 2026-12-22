import type { ComponentChildren } from "preact";
import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { Composer } from "../../src/chat/composer/Composer.tsx";
import { IconButton } from "../../src/controls/IconButton.tsx";
import { ChatTabs, type ChatTabsProps } from "../../src/workspace/tabs/ChatTabs.tsx";
import "../../src/workspace/workspace.css";
import "../../src/chat/chat.css";
import "../../src/chat/transcript/transcript.css";
import "./frame.css";

const fixedTabId = "transcript-fold-preview";

export function ChatFrame({
  children,
  busy,
  waiting,
  followTail = true,
  strip,
}: {
  children: ComponentChildren;
  busy: boolean;
  waiting: boolean;
  followTail?: boolean;
  /** Replaces the single fixed tab with several chats. */
  strip?: Pick<ChatTabsProps, "tabs" | "activeId" | "onOpen" | "onClose">;
}) {
  const activeId = strip ? strip.activeId : fixedTabId;
  const labelledBy = activeId ? `tab-${activeId}` : undefined;
  const input = useRef<HTMLTextAreaElement>(null);
  const newChat = useRef<HTMLButtonElement>(null);
  const [draft, setDraft] = useState("");
  const transcript = useRef<HTMLDivElement>(null);
  const following = useRef(true);
  useLayoutEffect(() => {
    const node = transcript.current;
    if (!followTail || !node || !following.current || node.contains(document.activeElement)) return;
    const selection = document.getSelection();
    if (selection && !selection.isCollapsed && node.contains(selection.anchorNode)) return;
    node.scrollTop = node.scrollHeight;
  }, [children, followTail]);

  return (
    <main class="workspace transcript-fold-frame">
      <header class="top-strip">
        <ChatTabs
          tabs={[
            {
              id: fixedTabId,
              title: "Restoring scroll position",
              pinned: false,
              status: busy ? "running" : "idle",
              closeAvailable: false,
              snoozeAvailable: false,
              closing: false,
            },
          ]}
          activeId={fixedTabId}
          animateChanges={false}
          unread={new Set()}
          emptyFocusTarget={newChat}
          onOpen={() => {}}
          canArrange={false}
          onTogglePin={() => false}
          onClose={async () => {}}
          onSnooze={async () => null}
          onReorder={() => false}
          {...strip}
        />
        <IconButton buttonRef={newChat} icon="plus" label="New chat" placement="below" disabled />
        <IconButton icon="settings" label="Settings" placement="below" disabled />
      </header>
      <section class="chat-view" id="chat-view" role="tabpanel" aria-labelledby={labelledBy}>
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
          run={{
            status: busy ? "running" : null,
            working: busy,
            backgroundWork: waiting,
            manualCompaction: false,
            backgroundTools: null,
            executionId: null,
            interruptId: null,
            pendingResumeOperationId: null,
            activeResumeOperationId: null,
            resumeCheckpoint: false,
          }}
          canStop={false}
          onSend={() => {}}
          onContinue={() => {}}
          onStop={() => {}}
        />
      </section>
    </main>
  );
}
