import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { UserImage } from "../../sessions/transcript/Messages.ts";
import { decodeImage } from "./decodeImage.ts";
import { userImageUrl } from "./UserImageClient.ts";
import { readStoredUserImage } from "./readStoredUserImage.ts";
import "./stored-user-image.css";

// All drafts share two slots, independent of live transcript images. Aborting
// a job does not free its slot until the fetch or decode actually settles.
const waiting = new Set<() => Promise<void>>();
let pending = 0;

function drain() {
  for (const load of waiting) {
    if (pending >= 2) break;
    waiting.delete(load);
    pending++;
    void load().finally(() => {
      pending--;
      drain();
    });
  }
}

export function StoredUserImage({
  sessionId,
  image,
  paused,
}: {
  sessionId: string;
  image: UserImage;
  paused: boolean;
}) {
  const host = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState(false);
  const [source, setSource] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const { imageId, width, height } = image;

  useLayoutEffect(() => {
    const element = host.current;
    if (!element) return;
    const observer = new IntersectionObserver((entries) => {
      setVisible(Boolean(entries.at(-1)?.isIntersecting));
    });
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  useLayoutEffect(() => {
    if (!visible || paused) return;
    const controller = new AbortController();
    const { signal } = controller;
    let sourceUrl: string | null = null;
    async function load() {
      try {
        const blob = await readStoredUserImage(
          new URL(userImageUrl(sessionId, imageId), window.location.origin),
          signal,
        );
        signal.throwIfAborted();
        sourceUrl = URL.createObjectURL(blob);
        await decodeImage(sourceUrl);
        signal.throwIfAborted();
        setSource(sourceUrl);
      } catch {
        if (sourceUrl) URL.revokeObjectURL(sourceUrl);
        sourceUrl = null;
        if (!signal.aborted) setFailed(true);
      }
    }
    waiting.add(load);
    drain();
    return () => {
      waiting.delete(load);
      controller.abort();
      if (sourceUrl) URL.revokeObjectURL(sourceUrl);
      sourceUrl = null;
      setSource(null);
      setFailed(false);
    };
  }, [visible, paused, sessionId, imageId]);

  return (
    <div
      ref={host}
      class="stored-user-image"
      style={{
        "--user-image-width": `${width}px`,
        "--user-image-ratio": width / height,
      }}
    >
      {source && !failed ? (
        <img key={source} src={source} alt="Attached image" onError={() => setFailed(true)} />
      ) : null}
      {failed ? <span role="status">Image unavailable</span> : null}
    </div>
  );
}
