import { createContext } from "preact";
import type { ComponentChildren } from "preact";
import { useContext, useLayoutEffect, useRef } from "preact/hooks";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { MessageEditDraft } from "../../sessions/inputs/MessageEdit.ts";
import type {
  TranscriptEntryRef,
  TranscriptTextFacts,
  UserImage,
} from "../../sessions/transcript/Messages.ts";
import type { MessageEditing } from "./MessageEditing.ts";
import { submissionTextError } from "../../sessions/inputs/UserMessageSubmission.ts";

import { useTextComposition } from "../useTextComposition.ts";
import { DraftImagePreviews } from "../user-images/DraftImagePreviews.tsx";
import { imageLimitError, imageModelError, maxUserImages } from "../user-images/ImagePaste.ts";
import type { ImageUploads } from "../user-images/useImageUploads.ts";
import "./message-editing.css";

interface MessageEditingContextValue {
  controller: MessageEditing;
  sessionId: string;
  draft: MessageEditDraft | undefined;
  checkingReceipt: boolean;
  uploads: ImageUploads;
  active: boolean;
  selection: LlmSelection | null;
  canEdit: boolean;
}

export const MessageEditingContext = createContext<MessageEditingContextValue | null>(null);

export function EditableMessage({
  entry,
  text,
  images,
  children,
}: {
  entry: TranscriptEntryRef;
  text?: TranscriptTextFacts | undefined;
  images?: readonly UserImage[] | null | undefined;
  children: ComponentChildren;
}) {
  const context = useContext(MessageEditingContext);
  const shell = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const height = useRef<number | undefined>(undefined);
  const pointer = useRef<{ x: number; y: number } | null>(null);
  const focusFrom = useRef<Element | null | undefined>(undefined);
  const returnFocus = useRef(false);
  const target = context?.draft?.target;
  const editing =
    target?.executionId === entry.executionId &&
    target.entryId === entry.entryId &&
    target.historyRevision === entry.historyRevision;
  useLayoutEffect(() => {
    if (editing || !returnFocus.current) return;
    returnFocus.current = false;
    if (document.activeElement === shell.current) button.current?.focus({ preventScroll: true });
  }, [editing]);
  if (!context || entry.kind !== "user") return <>{children}</>;
  const begin = () => {
    if (!context.canEdit || context.draft) return;
    height.current = shell.current?.getBoundingClientRect().height;
    shell.current?.focus({ preventScroll: true });
    focusFrom.current = document.activeElement;
    void context.controller.open(context.sessionId, entry, text, images ?? []);
  };
  return (
    <div
      ref={shell}
      class="editable-message"
      tabIndex={-1}
      style={editing && height.current ? { minHeight: `${height.current}px` } : undefined}
      onPointerDown={(event) => {
        pointer.current = { x: event.clientX, y: event.clientY };
      }}
      onClick={(event) => {
        if (
          editing ||
          event.detail !== 1 ||
          !(event.target instanceof Element) ||
          !event.target.closest(".message-user") ||
          event.target.closest(
            'a, button, input, textarea, select, summary, [role="button"], [contenteditable="true"]',
          ) ||
          !window.getSelection()?.isCollapsed
        )
          return;
        const start = pointer.current;
        if (start && Math.hypot(event.clientX - start.x, event.clientY - start.y) < 5) begin();
      }}
    >
      {editing && context.draft ? (
        <InlineMessageEditor
          context={context}
          draft={context.draft}
          takeFocus={() => {
            const previous = focusFrom.current;
            focusFrom.current = undefined;
            return previous !== undefined && document.activeElement === previous;
          }}
          onCancel={() => {
            returnFocus.current = Boolean(shell.current?.contains(document.activeElement));
            if (returnFocus.current) shell.current?.focus({ preventScroll: true });
            context.controller.cancel(context.sessionId);
          }}
        />
      ) : (
        <>
          {children}
          <button
            ref={button}
            class="message-edit-action"
            type="button"
            aria-label="Edit message"
            disabled={!context.canEdit || Boolean(context.draft)}
            onClick={begin}
          />
        </>
      )}
    </div>
  );
}

export function InlineMessageEditor({
  context,
  draft,
  onCancel,
  takeFocus,
}: {
  context: MessageEditingContextValue;
  draft: MessageEditDraft;
  onCancel: () => void;
  takeFocus?: () => boolean;
}) {
  const input = useRef<HTMLTextAreaElement>(null);
  const editor = useRef<HTMLDivElement>(null);
  const { isComposing, ...compositionEvents } = useTextComposition();
  const editing = draft.status === "editing";
  const textError = submissionTextError(draft.text);
  const images = draft.images ?? [];
  const modelError =
    images.length > maxUserImages
      ? imageLimitError
      : (images.length || context.uploads.images.length) &&
          context.selection?.supportsImages === false
        ? imageModelError
        : null;
  const canSend = Boolean(
    context.canEdit &&
    editing &&
    (draft.text.trim() || images.length) &&
    !textError &&
    !modelError &&
    context.selection &&
    !context.uploads.images.length,
  );
  useLayoutEffect(() => {
    const element = editor.current;
    if (takeFocus?.() && !element?.closest<HTMLElement>("[data-chat-session]")?.hidden)
      element?.focus({ preventScroll: true });
  }, [takeFocus]);
  useLayoutEffect(() => {
    if (
      !editing ||
      !input.current ||
      input.current.closest<HTMLElement>("[data-chat-session]")?.hidden
    )
      return;
    if (document.activeElement !== editor.current) return;
    input.current.focus({ preventScroll: true });
    input.current.setSelectionRange(input.current.value.length, input.current.value.length);
  }, [editing]);
  const send = () => {
    if (!canSend || context.uploads.pending()) return;
    const element = editor.current;
    const panel = element?.closest<HTMLElement>("[data-chat-session]");
    void context.controller.save(context.sessionId, context.selection).then(() => {
      requestAnimationFrame(() => {
        if (
          element &&
          !element.isConnected &&
          panel?.isConnected &&
          !panel.hidden &&
          document.activeElement === document.body
        )
          panel
            .querySelector<HTMLTextAreaElement>('textarea[aria-label="Message"]')
            ?.focus({ preventScroll: true });
      });
    });
  };
  return (
    <div
      ref={editor}
      tabIndex={-1}
      onKeyDown={(event) => {
        if (event.key === "Escape" && !isComposing(event) && !draft.submission) {
          event.preventDefault();
          onCancel();
        }
      }}
      class="message message-user message-editor"
      data-message-editor=""
      aria-busy={draft.status === "saving"}
    >
      <DraftImagePreviews
        sessionId={context.sessionId}
        images={images}
        uploads={context.uploads}
        input={input}
        onRemove={(imageId) =>
          context.controller.removeImage(context.sessionId, draft.target, imageId)
        }
        modelError={modelError}
        paused={!context.active}
        readOnly={!editing}
      />
      <textarea
        ref={input}
        aria-label="Edit message"
        value={draft.text}
        readOnly={!editing}
        onInput={(event) => context.controller.change(context.sessionId, event.currentTarget.value)}
        {...compositionEvents}
        onKeyDown={(event) => {
          if (isComposing(event)) return;
          if (event.key === "Enter" && !event.shiftKey) {
            event.preventDefault();
            // Holding Enter to open the editor must not also send the message.
            if (!event.repeat) send();
          }
        }}
      />
      <div class="message-editor-actions">
        <button type="button" disabled={Boolean(draft.submission)} onClick={onCancel}>
          Cancel
        </button>
        <button
          class="message-editor-send"
          type="button"
          aria-label="Send edited message"
          disabled={!canSend}
          onClick={send}
        >
          Send
        </button>
      </div>
      <div role="status">
        {draft.status === "loading" && draft.error === null
          ? "Loading message…"
          : draft.status === "saving"
            ? "Stopping work and sending…"
            : null}
        {draft.status === "uncertain" && context.checkingReceipt ? (
          <span>Checking receipt…</span>
        ) : (
          (draft.error || textError) && <span>{draft.error || textError}</span>
        )}
      </div>
    </div>
  );
}
