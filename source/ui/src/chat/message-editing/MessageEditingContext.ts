import { createContext, type RefObject } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import type { MessageEditDraft, MessageEditSubmission } from "../../sessions/inputs/MessageEdit.ts";
import type { TranscriptChatView } from "../../sessions/transcript/TranscriptSync.ts";
import type { PromptPreview } from "../prompt-queue/usePromptQueue.ts";
import type { MessageEditing } from "./MessageEditing.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { ImageUploads } from "../user-images/useImageUploads.ts";

export interface MessageEditingContextValue {
  controller: MessageEditing;
  sessionId: string;
  draft: MessageEditDraft | undefined;
  preview?: EditPreview | null;
  checkingReceipt: boolean;
  uploads: ImageUploads;
  active: boolean;
  selection: LlmSelection | null;
  canEdit: boolean;
}

export const MessageEditingContext = createContext<MessageEditingContextValue | null>(null);

export interface EditPreview extends PromptPreview {
  readonly sessionId: string;
  readonly original: MessageEditSubmission;
  readonly target: MessageEditDraft["target"];
  readonly thumbnails: ReadonlyMap<string, HTMLCanvasElement>;
}

// A reset can arrive on either side of the POST acknowledgement. Keep only the
// visible editor's submitted pixels, never the editor or its full-size images.
export function useEditPreview(
  panel: RefObject<HTMLElement | null>,
  sessionId: string,
  active: boolean,
  draft: MessageEditDraft | undefined,
  controller: MessageEditing,
  view: TranscriptChatView,
) {
  const saved = useRef<EditPreview | null>(null);
  const sending = draft?.status === "saving" ? draft.submission : undefined;
  const preview = saved.current;
  const { ready, error } = view;
  // An uncertain response keeps the same journal and can still be reconciled.
  // Hide the candidate without losing it when the editor has already unmounted.
  const current =
    preview?.sessionId === sessionId &&
    (draft ? draft.submission === preview.original : controller.wasAccepted(preview.original)) &&
    awaitingPlacement(preview, view);

  useLayoutEffect(() => {
    if (!current) saved.current = null;
    if (
      !active ||
      !sending?.imageIds?.length ||
      !draft?.images ||
      error ||
      (ready && ready.cursor.historyRevision > sending.message.historyRevision) ||
      saved.current?.original === sending
    )
      return;
    const editor = panel.current?.querySelector(
      ".transcript-surface:not([data-transcript-staging]) [data-message-editor]",
    );
    if (!editor) return;
    saved.current = {
      sessionId,
      original: sending,
      target: draft.target,
      submissionId: sending.operationId,
      expectedHistoryRevision: sending.message.historyRevision + 1,
      text: sending.text,
      llmSelection: sending.llmSelection,
      images: draft.images,
      imageIds: sending.imageIds,
      thumbnails: captureThumbnails(editor, sending.imageIds),
    };
  }, [active, current, draft, error, panel, ready, sending, sessionId]);
  return active && !error && current && draft?.status !== "uncertain" ? preview : null;
}

// Staged rows take their own thumbnail before promotion. Stop presenting the
// standalone prompt once the applied history has placed or superseded it.
function awaitingPlacement(preview: EditPreview, { ready, staging }: TranscriptChatView) {
  const { expectedHistoryRevision, submissionId } = preview;
  if (staging && staging.cursor.historyRevision > expectedHistoryRevision) return false;
  if (!ready || ready.cursor.historyRevision < expectedHistoryRevision) return true;
  return (
    ready.cursor.historyRevision === expectedHistoryRevision &&
    !ready.placedInputIds.includes(submissionId) &&
    !!ready.snapshot?.pendingInputs.some((input) => input.submissionId === submissionId)
  );
}

function captureThumbnails(editor: Element, ids: readonly string[]) {
  const thumbnails = new Map<string, HTMLCanvasElement>();
  for (const card of editor.querySelectorAll<HTMLElement>("[data-image-id]")) {
    const id = card.dataset.imageId;
    const image = card.querySelector("img");
    if (!id || !ids.includes(id) || !image?.complete || !image.naturalWidth) continue;
    // Three times the editor card's size, regardless of the full resolution.
    const scale = Math.min(1, 192 / Math.max(image.naturalWidth, image.naturalHeight));
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
    const paint = canvas.getContext("2d");
    if (!paint) continue;
    paint.drawImage(image, 0, 0, canvas.width, canvas.height);
    thumbnails.set(id, canvas);
  }
  return thumbnails;
}
