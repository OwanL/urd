import { useEffect, useRef, useState } from "preact/hooks";
import { useViewport, type ViewportActivity } from "./ViewportActivity.ts";
import { imageQueue, observeImage } from "./TranscriptImageLoading.ts";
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

export function TranscriptImage({
  sessionId,
  source,
  alt = "Attached image",
  viewport,
  canOpen = false,
}: {
  sessionId: string;
  source: ImageSource;
  alt?: string;
  viewport: ViewportActivity;
  canOpen?: boolean;
}) {
  const host = useRef<HTMLSpanElement>(null);
  const root = useViewport(viewport);
  const [url, setUrl] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const [blocked, setBlocked] = useState(false);
  const [visible, setVisible] = useState(false);
  const { width, height } = source;
  const validSize = isDimension(width) && isDimension(height);
  const imageId = source.kind === "user" ? source.imageId : null;
  const key = source.kind === "managed" ? source.key : null;
  const entry = source.kind === "managed" ? source.entry : null;
  const executionId = entry?.executionId;
  const entryId = entry?.entryId;
  const historyRevision = entry?.historyRevision;
  const entryKind = entry?.kind;

  useEffect(() => {
    const element = host.current;
    if (!element || !root || root !== viewport.root || !validSize) return;
    const blobs = viewport.imageBlobs;
    let priority: "outside" | "retained" | "near" | "visible" = "outside";
    let distance = Infinity;
    let stopped = false;
    let objectUrl: string | null = null;
    let decoder: HTMLImageElement | null = null;
    let controller: AbortController | null = null;
    let loading: Promise<void> | null = null;
    let decoded = false;
    const pinned = () => {
      if (!decoded) return false;
      if (element.contains(element.ownerDocument.activeElement)) return true;
      const selection = element.ownerDocument.getSelection();
      return Boolean(
        selection &&
        !selection.isCollapsed &&
        selection.rangeCount &&
        selection.getRangeAt(0).intersectsNode(element),
      );
    };
    const resource = imageQueue.watch({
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
      bytes: width * height * 4,
      decoded: () => decoded,
      pinned,
      blocked: setBlocked,
    });
    async function load(signal: AbortSignal) {
      try {
        let address: URL;
        if (imageId !== null) {
          address = new URL(userImageUrl(sessionId, imageId), window.location.origin);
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
          address = new URL(path, window.location.origin);
          address.searchParams.set("historyRevision", String(historyRevision));
        }
        const cacheKey = address.pathname + address.search;
        const cached = blobs?.read(cacheKey);
        const blob =
          cached ??
          (imageId !== null
            ? await readStoredUserImage(address, signal)
            : await requestBlob(
                address,
                ["image/png", "image/jpeg", "image/webp", "image/gif"],
                signal,
              ));
        signal.throwIfAborted();
        objectUrl = URL.createObjectURL(blob);
        decoder = new Image();
        decoder.src = objectUrl;
        await decoder.decode();
        signal.throwIfAborted();
        if (decoder.naturalWidth !== width || decoder.naturalHeight !== height)
          throw new TypeError("Image dimensions do not match its descriptor.");
        if (!cached) blobs?.remember(cacheKey, blob);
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
      resource.update(priority, distance);
    }
    function setPriority(next: typeof priority, gap: number) {
      if ((next === "visible") !== (priority === "visible")) setVisible(next === "visible");
      priority = next;
      distance = gap;
      refresh();
    }
    const unobserve = observeImage(root, element, setPriority);
    element.ownerDocument.addEventListener("selectionchange", refresh);
    element.addEventListener("focusin", refresh);
    element.addEventListener("focusout", refresh);
    return () => {
      stopped = true;
      unobserve();
      element.ownerDocument.removeEventListener("selectionchange", refresh);
      element.removeEventListener("focusin", refresh);
      element.removeEventListener("focusout", refresh);
      resource.dispose();
      setUrl(null);
      setFailed(false);
      setBlocked(false);
      setVisible(false);
    };
  }, [
    viewport,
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
  ]);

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
      {failed || !validSize ? (
        <span role="status">{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>
      ) : blocked ? (
        <span role="status">Scroll to load this image.</span>
      ) : visible && !url ? (
        <span class="stored-user-image-progress" role="progressbar" aria-label="Loading image" />
      ) : null}
    </span>
  );
}

function isDimension(value: number | null): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value > 0;
}
