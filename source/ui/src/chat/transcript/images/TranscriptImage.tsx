import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { useViewport, type ViewportActivity } from "../viewport/ViewportActivity.ts";
import {
  imageQueue,
  jpegSwapsAxes,
  readTranscriptImage,
  type ImageActionState,
  type ImageFailure,
} from "./TranscriptImageLoading.ts";
import { observeImage } from "../viewport/TranscriptRegionObserver.ts";
import { decodeImage } from "../../user-images/decodeImage.ts";
import { userImageUrl } from "../../user-images/UserImageClient.ts";
import "../../user-images/stored-user-image.css";
import { isMarkdownImageKey } from "../../../markdown-rendering/MarkdownRenderModel.ts";
import type { TranscriptEntryRef } from "../../../sessions/transcript/Messages.ts";

type ImageSource =
  | {
      readonly kind: "user";
      readonly imageId: string;
      readonly width: number;
      readonly height: number;
    }
  | {
      readonly kind: "question";
      readonly questionId: string;
      readonly key: string;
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

type Props = {
  sessionId: string;
  source: ImageSource;
  alt?: string;
  thumbnail?: HTMLCanvasElement | undefined;
  viewport: ViewportActivity;
  canOpen?: boolean;
};

export function TranscriptImage({ sessionId, source, ...props }: Props) {
  const { width, height } = source;
  const path = imagePath(sessionId, source);
  // A revised row may keep its DOM position; it must not paint the old source while effects settle.
  return (
    <ImageResource
      key={JSON.stringify([path, width, height])}
      path={path}
      userImage={source.kind === "user"}
      cacheImage={source.kind !== "question"}
      width={width}
      height={height}
      {...props}
    />
  );
}

function ImageResource({
  path,
  userImage,
  cacheImage,
  width,
  height,
  alt = "Attached image",
  thumbnail,
  viewport,
  canOpen = false,
}: Omit<Props, "sessionId" | "source"> & {
  path: string | null;
  userImage: boolean;
  cacheImage: boolean;
  width: number | null;
  height: number | null;
}) {
  const host = useRef<HTMLSpanElement>(null);
  // A staged row takes the preview before its first live image request.
  const placeholder = useRef<HTMLCanvasElement | undefined>(undefined);
  const image = useRef<HTMLImageElement>(null);
  const link = useRef<HTMLAnchorElement>(null);
  const action = useRef<HTMLButtonElement>(null);
  const moveFocus = useRef(false);
  const request = useRef<(() => void) | null>(null);
  const renderFailed = useRef<((src: string) => void) | null>(null);
  const root = useViewport(viewport);
  const [url, setUrl] = useState<string | null>(null);
  const [failure, setFailure] = useState<ImageFailure | null>(null);
  const [blocked, setBlocked] = useState(false);
  const [visible, setVisible] = useState(false);
  const [actionState, setActionState] = useState<ImageActionState>(null);
  const validSize = isDimension(width) && isDimension(height);

  useLayoutEffect(() => {
    if (!url || !moveFocus.current) return;
    moveFocus.current = false;
    (link.current ?? image.current)?.focus({ preventScroll: true });
  }, [url]);

  useEffect(() => {
    const element = host.current;
    if (!element || !root || root !== viewport.root || !validSize || !path) return;
    const address = new URL(path, window.location.origin);
    const ownerDocument = element.ownerDocument;
    const blobs = cacheImage ? viewport.imageBlobs : undefined;
    let priority: "outside" | "retained" | "near" | "visible" = "outside";
    let distance = Infinity;
    let stopped = false;
    let objectUrl: string | null = null;
    let controller: AbortController | null = null;
    let loading: Promise<boolean> | null = null;
    let decoded = false;
    const pinned = () => {
      if (!decoded) return false;
      if (element.contains(ownerDocument.activeElement)) return true;
      const selection = ownerDocument.getSelection();
      return Boolean(
        selection &&
        !selection.isCollapsed &&
        selection.rangeCount &&
        selection.getRangeAt(0).intersectsNode(element),
      );
    };
    const resource = imageQueue.watch({
      start: (requested) => {
        if (!requested) setActionState(null);
        setFailure(null);
        controller = new AbortController();
        loading = load(controller.signal);
        return loading;
      },
      stop: async () => {
        controller?.abort();
        image.current?.removeAttribute("src");
        if (objectUrl) URL.revokeObjectURL(objectUrl);
        objectUrl = null;
        decoded = false;
        if (!stopped) {
          setUrl(null);
          setActionState(null);
        }
        await loading;
        loading = null;
      },
      bytes: width * height * 4,
      decoded: () => decoded,
      pinned,
      blocked: setBlocked,
      action: setActionState,
    });
    request.current = resource.request;
    renderFailed.current = (src) => {
      if (src !== objectUrl) return;
      setFailure("unavailable");
      resource.fail();
    };

    async function load(signal: AbortSignal) {
      try {
        const cacheKey = address.pathname + address.search;
        const cached = blobs?.read(cacheKey);
        const result = cached ?? (await readTranscriptImage(address, userImage, signal));
        signal.throwIfAborted();
        if (typeof result === "string") {
          setFailure(result);
          return false;
        }
        objectUrl = URL.createObjectURL(result);
        const { naturalWidth, naturalHeight } = await decodeImage(objectUrl);
        signal.throwIfAborted();
        if (
          (naturalWidth !== width || naturalHeight !== height) &&
          !(naturalWidth === height && naturalHeight === width && (await jpegSwapsAxes(result)))
        )
          throw new TypeError("Image dimensions do not match its descriptor.");
        signal.throwIfAborted();
        if (!cached) blobs?.remember(cacheKey, result);
        decoded = true;
        moveFocus.current =
          action.current !== null && ownerDocument.activeElement === action.current;
        setUrl(objectUrl);
        return true;
      } catch {
        if (!signal.aborted) setFailure("unavailable");
        return false;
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
    ownerDocument.addEventListener("selectionchange", refresh);
    element.addEventListener("focusin", refresh);
    element.addEventListener("focusout", refresh);
    return () => {
      stopped = true;
      controller?.abort();
      request.current = null;
      renderFailed.current = null;
      moveFocus.current = false;
      unobserve();
      ownerDocument.removeEventListener("selectionchange", refresh);
      element.removeEventListener("focusin", refresh);
      element.removeEventListener("focusout", refresh);
      resource.dispose();
      setUrl(null);
      setFailure(null);
      setBlocked(false);
      setVisible(false);
      setActionState(null);
    };
  }, [viewport, root, path, userImage, cacheImage, width, height, validSize]);

  // A managed image with its own Markdown link cannot contain another interactive control.
  const canRequest = userImage || canOpen;
  const content = url ? (
    <img
      ref={image}
      src={url}
      alt={alt}
      tabIndex={canRequest && !(canOpen && alt) ? -1 : undefined}
      onError={(event) => renderFailed.current?.(event.currentTarget.src)}
    />
  ) : null;
  if (url || failure === "unavailable") placeholder.current = undefined;
  else if (thumbnail) placeholder.current = thumbnail;
  const preview = placeholder.current;
  const pending = actionState === "pending";
  const actionLabel = pending ? "Loading" : failure === "retryable" ? "Retry" : "Load";
  const feedback =
    actionState === "busy"
      ? "Another image is loading. Try again."
      : actionState === "pinned"
        ? "A visible image is in use. Clear the selection or move focus."
        : null;
  return (
    <span
      ref={host}
      class={validSize ? "stored-user-image transcript-image" : "stored-user-image"}
      style={
        validSize
          ? { "--user-image-width": `${width}px`, "--user-image-ratio": width / height }
          : undefined
      }
    >
      {content && url ? (
        canOpen && alt ? (
          <a
            ref={link}
            href={url}
            target="_blank"
            rel="noopener noreferrer"
            aria-label={`Open image: ${alt}`}
          >
            {content}
          </a>
        ) : (
          content
        )
      ) : failure === "unavailable" || (!canRequest && failure) || !validSize || !path ? (
        <span role="status">{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>
      ) : canRequest && (blocked || pending || (visible && failure === "retryable")) ? (
        <span class="transcript-image-action">
          <button
            ref={action}
            type="button"
            aria-label={alt ? `${actionLabel} image: ${alt}` : `${actionLabel} image`}
            aria-disabled={pending || undefined}
            onClick={() => {
              if (!pending) request.current?.();
            }}
          >
            {actionLabel}
          </button>
          {feedback && <span role="status">{feedback}</span>}
        </span>
      ) : blocked ? (
        <span role="status">{alt ? `${alt} (image not loaded)` : "Image not loaded"}</span>
      ) : preview ? (
        <canvas
          role="img"
          aria-label={alt}
          width={preview.width}
          height={preview.height}
          style={{ width: "100%", height: "100%" }}
          ref={(canvas) => {
            const paint = canvas?.getContext("2d");
            if (!paint) return;
            paint.globalCompositeOperation = "copy";
            paint.drawImage(preview, 0, 0);
          }}
        />
      ) : visible ? (
        <span class="stored-user-image-spinner" role="progressbar" aria-label="Loading image" />
      ) : null}
    </span>
  );
}

function imagePath(sessionId: string, source: ImageSource): string | null {
  if (source.kind === "user") return userImageUrl(sessionId, source.imageId);
  if (source.kind === "question") {
    if (!source.questionId || !isMarkdownImageKey(source.key)) return null;
    return `/api/sessions/${encodeURIComponent(sessionId)}/user-questions/${encodeURIComponent(source.questionId)}/markdown-images/${source.key}`;
  }
  const { executionId, entryId, historyRevision, kind } = source.entry;
  if (
    !isMarkdownImageKey(source.key) ||
    kind !== "text" ||
    !executionId ||
    !entryId ||
    !Number.isSafeInteger(historyRevision) ||
    historyRevision < 0
  )
    return null;
  return `/api/sessions/${encodeURIComponent(sessionId)}/markdown-images/${encodeURIComponent(executionId)}/${encodeURIComponent(entryId)}/${source.key}?historyRevision=${historyRevision}`;
}

function isDimension(value: number | null): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value > 0;
}
