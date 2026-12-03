import { useEffect, useRef, useState } from "preact/hooks";
import { TranscriptResourceBudget } from "../TranscriptResourceBudget.ts";
import {
  hasTranscriptPin,
  observeTranscriptWarmth,
  refreshTranscriptWarmth,
  Warmth,
  type WarmthPriority,
} from "../TranscriptWarmth.ts";
import { readStoredUserImage } from "../user-images/readStoredUserImage.ts";
import { userImageUrl } from "../user-images/UserImageClient.ts";
import "../user-images/stored-user-image.css";
import { requestBlob } from "../../http/Requests.ts";
import { isMarkdownImageKey } from "../../markdown-rendering/MarkdownRenderModel.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";

type ImageSource =
  | {
      readonly kind: "user";
      readonly imageId: string;
      readonly width: number;
      readonly height: number;
    }
  | {
      readonly kind: "managed";
      readonly key: string;
      readonly entry: TranscriptEntryRef;
      readonly width: number | null;
      readonly height: number | null;
    };

// Both image kinds compete for the same decoded-image budget across projected transcripts.
const images = new TranscriptResourceBudget({
  retained: 8,
  concurrent: 2,
  estimatedBytes: 24 * 1024 * 1024,
  visibleCeiling: 0,
});

export function ProjectedImage({
  sessionId,
  source,
  alt = "Image",
  root,
  paused = false,
  canOpen = false,
}: {
  sessionId: string;
  source: ImageSource;
  alt?: string;
  root: HTMLElement | null;
  paused?: boolean;
  canOpen?: boolean;
}) {
  const host = useRef<HTMLSpanElement>(null);
  const update = useRef(() => {});
  const latestPaused = useRef(paused);
  latestPaused.current = paused;
  const [url, setUrl] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const { width, height } = source;
  const validSize = isDimension(width) && isDimension(height);
  const withinBudget = validSize && width * height * 4 <= 24 * 1024 * 1024;
  const imageId = source.kind === "user" ? source.imageId : null;
  const key = source.kind === "managed" ? source.key : null;
  const entry = source.kind === "managed" ? source.entry : null;
  const executionId = entry?.executionId;
  const entryId = entry?.entryId;
  const historyRevision = entry?.historyRevision;
  const entryKind = entry?.kind;

  useEffect(() => {
    const element = host.current;
    if (!element || !root || !validSize || !withinBudget) return;
    let priority: WarmthPriority = Warmth.outside;
    let distance = Infinity;
    let stopped = false;
    let objectUrl: string | null = null;
    let decoder: HTMLImageElement | null = null;
    let controller: AbortController | null = null;
    let loading: Promise<void> | null = null;
    let decoded = false;
    const pinned = () =>
      Boolean(root && !latestPaused.current && decoded && hasTranscriptPin(element));
    const resource = images.watch({
      start: () => {
        controller = new AbortController();
        loading = load(controller.signal);
        return loading;
      },
      stop: async () => {
        controller?.abort();
        decoder?.removeAttribute("src");
        if (objectUrl) URL.revokeObjectURL(objectUrl);
        objectUrl = null;
        decoded = false;
        if (!stopped) {
          setUrl(null);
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
        let blob: Blob;
        if (imageId !== null) {
          blob = await readStoredUserImage(
            new URL(userImageUrl(sessionId, imageId), window.location.origin),
            signal,
          );
        } else {
          if (
            !key ||
            !isMarkdownImageKey(key) ||
            entryKind !== "text" ||
            !executionId ||
            !entryId ||
            !Number.isSafeInteger(historyRevision) ||
            historyRevision! < 0
          )
            throw new TypeError("Invalid managed image reference.");
          const path = `/api/sessions/${encodeURIComponent(sessionId)}/markdown-images/${encodeURIComponent(executionId)}/${encodeURIComponent(entryId)}/${key}`;
          const address = new URL(path, window.location.origin);
          address.searchParams.set("historyRevision", String(historyRevision));
          blob = await requestBlob(address, ["image/png", "image/jpeg", "image/webp"], signal);
        }
        signal.throwIfAborted();
        objectUrl = URL.createObjectURL(blob);
        decoder = new Image();
        decoder.src = objectUrl;
        await decoder.decode();
        signal.throwIfAborted();
        if (decoder.naturalWidth !== width || decoder.naturalHeight !== height)
          throw new TypeError("Image dimensions do not match its descriptor.");
        decoded = true;
        setUrl(objectUrl);
      } catch {
        if (objectUrl) URL.revokeObjectURL(objectUrl);
        objectUrl = null;
        if (!signal.aborted) setFailed(true);
      } finally {
        decoder = null;
      }
    }
    function refresh() {
      if (latestPaused.current) resource.update(Warmth.outside, distance);
      else if (pinned()) resource.update(Warmth.pinned);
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
      setUrl(null);
      setFailed(false);
    };
  }, [
    root,
    sessionId,
    imageId,
    key,
    executionId,
    entryId,
    historyRevision,
    entryKind,
    width,
    height,
    validSize,
    withinBudget,
  ]);

  useEffect(() => {
    if (!paused) refreshTranscriptWarmth(root, host.current);
    update.current();
  }, [paused, root]);

  return (
    <span
      ref={host}
      class="stored-user-image"
      style={
        validSize
          ? { "--user-image-width": `${width}px`, "--user-image-ratio": width / height }
          : undefined
      }
    >
      {url && !failed ? (
        canOpen && alt ? (
          <a href={url} target="_blank" rel="noopener noreferrer" aria-label={`Open image: ${alt}`}>
            <img src={url} alt={alt} onError={() => setFailed(true)} />
          </a>
        ) : (
          <img src={url} alt={alt} onError={() => setFailed(true)} />
        )
      ) : null}
      {failed || !validSize || !withinBudget ? (
        <span role="status">{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>
      ) : null}
    </span>
  );
}

function isDimension(value: number | null): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value > 0;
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
