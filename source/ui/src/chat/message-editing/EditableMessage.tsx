import type { ComponentChildren } from "preact";
import { useCallback, useContext, useLayoutEffect, useRef } from "preact/hooks";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import type { MessageEditDraft } from "../../sessions/inputs/MessageEdit.ts";
import type {
  TranscriptEntryRef,
  TranscriptTextFacts,
  UserImage,
} from "../../sessions/transcript/Messages.ts";
import { submissionTextError } from "../../sessions/inputs/UserMessageSubmission.ts";
import { useTextComposition } from "../../controls/input/useTextComposition.ts";
import { DraftImagePreviews } from "../user-images/DraftImagePreviews.tsx";
import { imageLimitError, imageModelError, maxUserImages } from "../user-images/ImagePaste.ts";
import { MessageEditingContext, type MessageEditingContextValue } from "./MessageEditingContext.ts";
import { SubmittedPrompt } from "../transcript/SubmissionPreview.tsx";
import { editOrigin, focusEditText, resizeBubble, revealEditor } from "./MessageEditLayout.ts";
import "./message-editing.css";

export { MessageEditingContext };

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
  const original = useRef<ReturnType<typeof editOrigin> | null>(null);
  const openingResize = useRef<ReturnType<typeof resizeBubble>>(undefined);
  const closing = useRef<DOMRect | undefined>(undefined);
  const reveal = useRef<ReturnType<typeof revealEditor>>(undefined);
  const pointer = useRef<{ x: number; y: number } | null>(null);
  const focusFrom = useRef<Element | null | undefined>(undefined);
  const returnFocus = useRef(false);
  const target = context?.draft?.target ?? context?.preview?.target;
  const editing =
    target?.executionId === entry.executionId &&
    target.entryId === entry.entryId &&
    target.historyRevision === entry.historyRevision;
  useLayoutEffect(() => {
    if (editing) return;
    openingResize.current = undefined;
    if (closing.current) {
      const bubble = shell.current?.querySelector<HTMLElement>(".message-user");
      if (bubble) {
        const fullyVisible = original.current !== null && original.current.visible === undefined;
        resizeBubble(bubble, closing.current, { fullyVisible });
      }
      closing.current = undefined;
    }
    original.current = null;
    if (!returnFocus.current) return;
    const move = reveal.current;
    if (move) move.port.scrollTop = move.before;
    reveal.current = undefined;
    returnFocus.current = false;
    if (document.activeElement === shell.current) button.current?.focus({ preventScroll: true });
  }, [editing]);
  useLayoutEffect(() => {
    openingResize.current?.();
  }, [context?.draft?.images, context?.uploads.images]);
  const openEditor = useCallback((editor: HTMLElement, input: HTMLTextAreaElement) => {
    const from = original.current;
    if (from) reveal.current = revealEditor(editor, from.scrollTop);
    focusEditText(input, from?.point);
    openingResize.current = from?.bubble ? resizeBubble(editor, from.bubble, { input }) : undefined;
  }, []);
  if (!context || entry.kind !== "user") return <>{children}</>;
  // The receipt can arrive while the superseded row is still mounted.
  if (editing && !context.draft && context.preview)
    return <SubmittedPrompt prompt={context.preview} sessionId={context.sessionId} />;
  const begin = (click?: MouseEvent) => {
    const node = shell.current;
    if (!context.canEdit || context.draft || !node) return;
    reveal.current = undefined;
    original.current = editOrigin(node, click);
    node.focus({ preventScroll: true });
    focusFrom.current = document.activeElement;
    void context.controller.open(context.sessionId, entry, text, images ?? []);
  };
  return (
    <div
      ref={shell}
      class="editable-message"
      tabIndex={-1}
      style={
        editing && original.current?.visible !== undefined
          ? { "--edit-visible-height": `${original.current.visible}px` }
          : undefined
      }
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
        if (!start || Math.hypot(event.clientX - start.x, event.clientY - start.y) >= 5) return;
        begin(event);
      }}
    >
      {(!editing || context.draft?.status === "loading") && children}
      {editing && context.draft ? (
        <InlineMessageEditor
          context={context}
          draft={context.draft}
          onReady={openEditor}
          takeFocus={() => {
            const previous = focusFrom.current;
            focusFrom.current = undefined;
            return previous !== undefined && document.activeElement === previous;
          }}
          onCancel={() => {
            closing.current = shell.current
              ?.querySelector(".message-editor")
              ?.getBoundingClientRect();
            const move = reveal.current;
            if (move && move.port.scrollTop !== move.after) reveal.current = undefined;
            returnFocus.current = Boolean(shell.current?.contains(document.activeElement));
            if (returnFocus.current) shell.current?.focus({ preventScroll: true });
            context.controller.cancel(context.sessionId);
          }}
        />
      ) : (
        <button
          ref={button}
          class="message-edit-action"
          type="button"
          aria-label="Edit message"
          disabled={!context.canEdit || Boolean(context.draft)}
          onClick={() => begin()}
        />
      )}
    </div>
  );
}

export function InlineMessageEditor({
  context,
  draft,
  onCancel,
  takeFocus,
  onReady,
}: {
  context: MessageEditingContextValue;
  draft: MessageEditDraft;
  onCancel: () => void;
  onReady?: (editor: HTMLElement, input: HTMLTextAreaElement) => void;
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
    if (!editor.current || document.activeElement !== editor.current) return;
    if (onReady) onReady(editor.current, input.current);
    else focusEditText(input.current);
  }, [editing, onReady]);
  const send = (event?: MouseEvent) => {
    if (!canSend || context.uploads.pending()) return;
    const fromTouch = usesTouchInput(event);
    if (fromTouch) input.current?.blur();
    const element = editor.current;
    const panel = element?.closest<HTMLElement>("[data-chat-session]");
    void context.controller.save(context.sessionId, context.selection).then(() => {
      if (fromTouch) return;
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
  const cancelOnEscape = (event: KeyboardEvent) => {
    if (event.key === "Escape" && !isComposing(event) && !draft.submission) {
      event.preventDefault();
      onCancel();
    }
  };
  if (draft.status === "loading")
    return (
      <div ref={editor} tabIndex={-1} onKeyDown={cancelOnEscape} class="message-edit-loading">
        <div class="message-editor-actions" aria-busy={!draft.error}>
          <button type="button" onClick={onCancel}>
            Cancel
          </button>
          <div role="status">{draft.error ?? "Loading message…"}</div>
        </div>
      </div>
    );
  return (
    <div
      ref={editor}
      tabIndex={-1}
      onKeyDown={cancelOnEscape}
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
        {draft.status === "saving" ? "Stopping work and sending…" : null}
        {draft.status === "uncertain" && context.checkingReceipt ? (
          <span>Checking receipt…</span>
        ) : (
          (draft.error || textError) && <span>{draft.error || textError}</span>
        )}
      </div>
    </div>
  );
}
