import { useEffect, useRef, useState } from "preact/hooks";
import { imageLimitError, maxUserImages } from "../../chat/user-images/ImagePaste.ts";
import { maxUserImageBytes } from "../../chat/user-images/UserImageClient.ts";
import { errorMessage } from "../../http/ErrorMessages.ts";
import { newUuid } from "../../Uuid.ts";
import type { NewChatDraft } from "./NewChatDraft.ts";
import type { NewChatImages } from "./NewChatImages.ts";

interface ImagePreview {
  id: string;
  url: string;
  error?: string;
}

// Keeps local previews and pending storage writes above the navigable draft view.
export function useNewChatImages(
  draft: NewChatDraft,
  images: NewChatImages,
  imageIds: readonly string[],
) {
  const previews = useRef(new Map<string, ImagePreview>());
  const pendingWrites = useRef(0);
  const [, changed] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  useEffect(() => {
    const allocated = previews.current;
    return () => {
      for (const { url } of allocated.values()) revokePreview(url);
      allocated.clear();
    };
  }, []);
  useEffect(() => {
    let current = true;
    const visible = new Set(imageIds);
    for (const [id, preview] of previews.current) {
      if (visible.has(id)) continue;
      revokePreview(preview.url);
      previews.current.delete(id);
    }
    async function loadPreview(id: string) {
      let image: ImagePreview;
      try {
        const blob = await images.read(id);
        if (!current) return;
        image = blob
          ? { id, url: URL.createObjectURL(blob) }
          : { id, url: "", error: "Image is missing. Remove it and paste again." };
      } catch (cause) {
        if (!current) return;
        image = { id, url: "", error: `Image could not be read: ${errorMessage(cause)}` };
      }
      previews.current.set(id, image);
      changed((revision) => revision + 1);
    }
    for (const id of imageIds) if (!previews.current.has(id)) void loadPreview(id);
    return () => {
      current = false;
    };
  }, [images, imageIds]);

  async function storeImage(id: string, blob: Blob) {
    try {
      await images.put(id, blob);
      if (draft.addImage(id)) {
        previews.current.set(id, { id, url: URL.createObjectURL(blob) });
        changed((revision) => revision + 1);
      } else await images.remove([id]);
    } catch (cause) {
      setError(`Image could not be saved: ${errorMessage(cause)}`);
    } finally {
      pendingWrites.current--;
      setPending(pendingWrites.current > 0);
    }
  }

  function paste(files: readonly File[]) {
    if (!draft.editable) return;
    setError(null);
    for (const file of files) {
      if (!file.size || file.size > maxUserImageBytes) {
        setError("Images must be nonempty and at most 10 MiB.");
        continue;
      }
      if (draft.view.state.imageIds.length + pendingWrites.current >= maxUserImages) {
        setError(imageLimitError);
        break;
      }
      pendingWrites.current++;
      setPending(true);
      void storeImage(newUuid(), file);
    }
  }

  return {
    previews: imageIds.flatMap((id) => previews.current.get(id) ?? []),
    pending,
    isPasting: () => pendingWrites.current > 0,
    error,
    paste,
    remove: (id: string) => {
      setError(null);
      draft.removeImage(id);
    },
  };
}

function revokePreview(url: string): void {
  if (url) URL.revokeObjectURL(url);
}
