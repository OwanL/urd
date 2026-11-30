import { useEffect, useRef, useState } from "preact/hooks";
import type { UserImage } from "../../sessions/transcript/Messages.ts";
import { TranscriptResourceBudget } from "../TranscriptResourceBudget.ts";
import {
  hasTranscriptPin,
  observeTranscriptWarmth,
  refreshTranscriptWarmth,
  Warmth,
  type WarmthPriority,
} from "../TranscriptWarmth.ts";
import { userImageUrl } from "./UserImageClient.ts";
import { readStoredUserImage } from "./readStoredUserImage.ts";
import "./stored-user-image.css";

// Decoded RGBA cost is an admission estimate, not the browser's actual memory use.
const userImages = new TranscriptResourceBudget({
  retained: 8,
  concurrent: 2,
  estimatedBytes: 48 * 1024 * 1024,
});

export function StoredUserImage({
  sessionId,
  image,
  root = null,
  paused = false,
}: {
  sessionId: string;
  image: UserImage;
  root?: HTMLElement | null;
  paused?: boolean;
}) {
  const host = useRef<HTMLDivElement>(null);
  const update = useRef(() => {});
  const latestPaused = useRef(paused);
  latestPaused.current = paused;
  const [source, setSource] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const { imageId, width, height } = image;

  useEffect(() => {
    const element = host.current;
    if (!element) return;
    let priority: WarmthPriority = Warmth.outside;
    let distance = Infinity;
    let stopped = false;
    let sourceUrl: string | null = null;
    let decoder: HTMLImageElement | null = null;
    let controller: AbortController | null = null;
    let loading: Promise<void> | null = null;
    let decoded = false;
    const pinned = () => Boolean(root && decoded && hasTranscriptPin(element));
    const resource = userImages.watch({
      start: () => {
        controller = new AbortController();
        loading = load(controller.signal);
        return loading;
      },
      stop: async () => {
        controller?.abort();
        decoder?.removeAttribute("src");
        if (sourceUrl) URL.revokeObjectURL(sourceUrl);
        sourceUrl = null;
        decoded = false;
        if (!stopped) {
          setSource(null);
          setFailed(false);
        }
        await loading;
        loading = null;
      },
      estimate: width * height * 4,
      pinned,
    });
    async function load(signal: AbortSignal) {
      try {
        const blob = await readStoredUserImage(
          new URL(userImageUrl(sessionId, imageId), window.location.origin),
          signal,
        );
        signal.throwIfAborted();
        sourceUrl = URL.createObjectURL(blob);
        decoder = new Image();
        decoder.src = sourceUrl;
        await decoder.decode();
        signal.throwIfAborted();
        decoded = true;
        setSource(sourceUrl);
      } catch {
        if (sourceUrl) URL.revokeObjectURL(sourceUrl);
        sourceUrl = null;
        if (!signal.aborted) setFailed(true);
      } finally {
        decoder = null;
      }
    }
    function refresh() {
      if (pinned()) resource.update(Warmth.pinned);
      else if (latestPaused.current)
        resource.update(root && decoded ? Warmth.paused : Warmth.outside, distance);
      else resource.update(priority, distance);
    }
    function setPriority(next: WarmthPriority, gap: number) {
      if (root && latestPaused.current) return;
      priority = next;
      distance = gap;
      refresh();
    }
    update.current = refresh;
    const unobserve = root
      ? observeTranscriptWarmth(root, element, setPriority)
      : observeVisibleImage(element, setPriority);
    if (root) element.ownerDocument.addEventListener("selectionchange", refresh);
    return () => {
      stopped = true;
      update.current = () => {};
      unobserve();
      if (root) element.ownerDocument.removeEventListener("selectionchange", refresh);
      resource.dispose();
      setSource(null);
      setFailed(false);
    };
  }, [root, sessionId, imageId, width, height]);
  useEffect(() => {
    if (!paused) refreshTranscriptWarmth(root, host.current);
    update.current();
  }, [paused, root]);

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
        <img src={source} alt="Attached image" onError={() => setFailed(true)} />
      ) : null}
      {failed ? <span role="status">Image unavailable</span> : null}
    </div>
  );
}

function observeVisibleImage(
  element: HTMLElement,
  changed: (priority: WarmthPriority, distance: number) => void,
) {
  const observer = new IntersectionObserver(([entry]) =>
    changed(entry?.isIntersecting ? Warmth.visible : Warmth.outside, 0),
  );
  observer.observe(element);
  return () => observer.disconnect();
}
