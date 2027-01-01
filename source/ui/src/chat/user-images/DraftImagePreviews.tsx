import type { RefObject } from "preact";
import { Icon } from "../../controls/Icon.tsx";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import type { UserImage } from "../../sessions/transcript/Messages.ts";
import { StoredUserImage } from "./StoredUserImage.tsx";
import type { ImageUploads } from "./useImageUploads.ts";
import "./draft-image-previews.css";

export function DraftImagePreviews({
  sessionId,
  images,
  uploads,
  input,
  onRemove,
  modelError,
  paused = false,
  readOnly = false,
  local = false,
}: {
  sessionId?: string;
  images: readonly UserImage[];
  uploads: Pick<ImageUploads, "pasteError" | "remove"> &
    Partial<Pick<ImageUploads, "clearPasteError" | "retry">> & {
      images: readonly { id: string; url?: string; blob?: Blob; error?: string }[];
    };
  input: RefObject<HTMLTextAreaElement | null>;
  onRemove: (id: string) => void;
  modelError: string | null;
  paused?: boolean;
  readOnly?: boolean;
  local?: boolean;
}) {
  function restoreFocus(event: MouseEvent) {
    if (!usesTouchInput(event)) input.current?.focus({ preventScroll: true });
  }
  const error = uploads.pasteError || uploads.images.find((image) => image.error)?.error;
  const cards = [
    ...images.map((image) => ({ id: image.imageId, image, pending: undefined })),
    ...uploads.images
      .filter(({ id }) => !images.some((image) => image.imageId === id))
      .map((pending) => ({ id: pending.id, pending, image: undefined })),
  ];
  if (!cards.length && !error) return null;
  return (
    <div class="draft-image-previews">
      {cards.length > 0 && (
        <ul class="draft-image-list" aria-label="Pasted images">
          {cards.map(({ id, pending, image }, index) => (
            <li class="draft-image-card" key={`${sessionId}:${id}`} data-image-id={id}>
              {sessionId && (
                <StoredUserImage
                  sessionId={sessionId}
                  image={image}
                  upload={pending?.blob}
                  paused={paused}
                />
              )}
              {pending && pending === uploads.images[0] && !local && !pending.error && (
                <span
                  class="stored-user-image-spinner"
                  role="progressbar"
                  aria-label="Uploading image"
                />
              )}
              {pending?.url && <img src={pending.url} alt="Pasted image" />}
              {!readOnly && (
                <button
                  type="button"
                  class="draft-image-remove"
                  aria-label={`Remove image ${index + 1}`}
                  onClick={(event) => {
                    restoreFocus(event);
                    if (pending) uploads.remove(id);
                    else {
                      onRemove(id);
                      uploads.clearPasteError?.();
                    }
                  }}
                >
                  <Icon name="close" />
                </button>
              )}
              {pending?.error && uploads.retry && !readOnly && (
                <button
                  type="button"
                  class="draft-image-retry"
                  aria-label={`Retry image ${index + 1}`}
                  onClick={(event) => {
                    restoreFocus(event);
                    uploads.retry?.(id);
                  }}
                >
                  <Icon name="refresh" />
                </button>
              )}
            </li>
          ))}
        </ul>
      )}
      <div class="draft-image-feedback" role="status">
        {error}
        {modelError && <span>{modelError}</span>}
      </div>
    </div>
  );
}
