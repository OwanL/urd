import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { BrowserAudio } from "./BrowserAudio.ts";
import type { BrowserPage } from "./BrowserPage.ts";
import { BrowserPageStream } from "./BrowserPageStream.ts";
import type { BrowserPageStreamState } from "./BrowserPageStream.ts";
import { copyWithGesture, useBrowserPageCopy } from "./useBrowserPageCopy.ts";
import { frameScale, mapPoint, useBrowserPagePointer } from "./useBrowserPagePointer.ts";
import { viewerViewport, viewerZoom } from "./viewerViewport.ts";

interface BrowserPageViewProps {
  sessionId: string;
  page: BrowserPage;
  enabled: boolean;
  audioController: BrowserAudio;
}

// Keys forwarded as discrete key presses; everything printable goes through text
// so the page receives each character once.
const routedKeys = new Set([
  "Enter",
  "Backspace",
  "Delete",
  "Escape",
  "ArrowUp",
  "ArrowDown",
  "ArrowLeft",
  "ArrowRight",
  "Home",
  "End",
  "PageUp",
  "PageDown",
]);

function viewerKey(event: KeyboardEvent): string {
  const modifiers = [
    event.ctrlKey && "Control",
    event.metaKey && "Meta",
    event.altKey && "Alt",
    event.shiftKey && "Shift",
  ].filter(Boolean);
  // Translate only the viewer's native select-all. On macOS Ctrl+A moves the caret.
  if (event.key.toLowerCase() === "a" && modifiers.length === 1) {
    const primary = /^(Mac|iPhone|iPad|iPod)/.test(navigator.platform) ? "Meta" : "Control";
    if (modifiers[0] === primary) return "ControlOrMeta+a";
  }
  return [...modifiers, event.key].join("+");
}

function paintFrame(canvas: HTMLCanvasElement, bitmap: ImageBitmap): boolean {
  if (canvas.width !== bitmap.width) canvas.width = bitmap.width;
  if (canvas.height !== bitmap.height) canvas.height = bitmap.height;
  const context = canvas.getContext("2d");
  if (!context) return false;
  context.drawImage(bitmap, 0, 0);
  return true;
}

export function BrowserPageView({
  sessionId,
  page,
  enabled,
  audioController,
}: BrowserPageViewProps) {
  const surface = useRef<HTMLDivElement>(null);
  const frame = useRef<HTMLCanvasElement>(null);
  const textInput = useRef<HTMLTextAreaElement>(null);
  const composing = useRef(false);
  const streamConnected = useRef(false);
  const stream = useRef<BrowserPageStream | null>(null);
  const drawnRef = useRef(false);
  const [state, setState] = useState<BrowserPageStreamState>("connecting");
  const [drawn, setDrawn] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const { manualText, requestCopy, clearCopy, cancelCopy, receiveCopy } = useBrowserPageCopy();
  const manualCopyInput = useRef<HTMLTextAreaElement>(null);
  const focusInput = () => textInput.current?.focus({ preventScroll: true });
  const dismissCopy = () => {
    clearCopy();
    focusInput();
  };
  const { onPointerDown, onPointerMove, onPointerUp, cancelPointer } = useBrowserPagePointer(
    stream,
    streamConnected,
    () => {
      clearCopy();
      focusInput();
    },
  );

  useLayoutEffect(() => {
    const canvas = frame.current;
    if (canvas?.width) {
      canvas.getContext("2d")?.clearRect(0, 0, canvas.width, canvas.height);
      canvas.width = 1;
      canvas.height = 1;
    }
  }, [page.id, enabled]);

  useLayoutEffect(() => {
    const box = surface.current;
    if (!enabled || !box) return;
    let live = true;
    let connected = false;
    let connectionVersion = 0;
    let painting = false;
    let latestFrame: { blob: Blob; connectionVersion: number } | null = null;
    drawnRef.current = false;
    setDrawn(false);
    clearCopy();

    // One decode in flight; frames landing mid-decode queue only the latest
    // so a busy stream cannot starve decoding or draw itself further behind.
    const paintQueuedFrames = async (): Promise<void> => {
      painting = true;
      try {
        while (live) {
          const queuedFrame = latestFrame;
          latestFrame = null;
          if (!queuedFrame) return;
          if (queuedFrame.connectionVersion !== connectionVersion) continue;
          let bitmap: ImageBitmap;
          try {
            bitmap = await createImageBitmap(queuedFrame.blob);
          } catch {
            continue; // Undecodable frames are dropped; the next frame repaints.
          }
          const canvas = frame.current;
          // Late images from an earlier page or a dropped connection are
          // discarded instead of painted over the current stream.
          if (
            live &&
            connected &&
            queuedFrame.connectionVersion === connectionVersion &&
            canvas?.isConnected &&
            paintFrame(canvas, bitmap)
          ) {
            if (!drawnRef.current) {
              drawnRef.current = true;
              setDrawn(true);
            }
          }
          bitmap.close();
        }
      } finally {
        painting = false;
      }
    };

    let lastSize: ReturnType<typeof viewerViewport> = null;
    const fitViewport = () => {
      if (!connected) return;
      const size = viewerViewport(box.clientWidth, box.clientHeight);
      if (!size || (size.width === lastSize?.width && size.height === lastSize.height)) return;
      if (pageStream.send({ type: "resize", ...size })) lastSize = size;
    };
    const pageStream = new BrowserPageStream(sessionId, page.id, {
      frame: (data) => {
        if (!live || !connected) return;
        latestFrame = { blob: data, connectionVersion };
        if (painting) return;
        void paintQueuedFrames();
      },
      audio: (packet) => {
        if (live && connected) audioController.receivePacket(packet);
      },
      control: (reply) => {
        if (!live || !connected) return;
        if (reply.type === "audio") audioController.receive(reply);
        else receiveCopy(reply);
      },
      stateChange: (next, streamFailure) => {
        if (!live) return;
        connected = next === "open";
        streamConnected.current = connected;
        if (connected) audioController.connectionOpened();
        else audioController.connectionClosed();
        composing.current = false;
        if (textInput.current) textInput.current.value = "";
        setState(next);
        setFailure(streamFailure);
        if (connected) {
          fitViewport();
        } else {
          cancelPointer();
          clearCopy();
          lastSize = null;
          connectionVersion += 1;
          latestFrame = null;
          drawnRef.current = false;
          setDrawn(false);
        }
      },
    });
    audioController.attach(pageStream);
    stream.current = pageStream;
    pageStream.open();
    // Scale the current frame locally throughout a drag. Reconfigure the remote
    // viewport only after the content area settles, not for each pointer move.
    let resizeTimer: ReturnType<typeof setTimeout>;
    const observer = new ResizeObserver(() => {
      clearTimeout(resizeTimer);
      resizeTimer = setTimeout(fitViewport, 100);
    });
    observer.observe(box);
    const onBlur = () => {
      cancelCopy();
      cancelPointer();
    };
    window.addEventListener("blur", onBlur);
    return () => {
      live = false;
      observer.disconnect();
      clearTimeout(resizeTimer);
      window.removeEventListener("blur", onBlur);
      cancelPointer();
      cancelCopy();
      streamConnected.current = false;
      stream.current = null;
      audioController.detach();
      pageStream.close();
    };
  }, [
    sessionId,
    page.id,
    enabled,
    clearCopy,
    cancelCopy,
    receiveCopy,
    cancelPointer,
    audioController,
  ]);

  useLayoutEffect(() => {
    if (!enabled) return;
    const canvas = frame.current;
    if (!canvas) return;
    const onWheel = (event: WheelEvent) => {
      const point = mapPoint(canvas, event.clientX, event.clientY);
      const scale = frameScale(canvas);
      if (!point || !scale) return;
      event.preventDefault();
      stream.current?.send({
        type: "wheel",
        dx: event.deltaX / scale,
        dy: event.deltaY / scale,
        x: point.x,
        y: point.y,
      });
    };
    canvas.addEventListener("wheel", onWheel, { passive: false });
    return () => canvas.removeEventListener("wheel", onWheel);
  }, [enabled]);

  const label = `${page.title || page.url} browser page`;

  const onHistoryButton = (event: MouseEvent) => {
    if (event.button !== 3 && event.button !== 4) return;
    event.preventDefault();
    // Chromium may navigate on an unhandled mouse-up. Suppress auxclick too,
    // but only one event sends a history command.
    if (event.type !== "mouseup") return;
    cancelPointer();
    clearCopy();
    stream.current?.send({ type: "history", direction: event.button === 3 ? "back" : "forward" });
  };

  const onKeyDown = (event: KeyboardEvent) => {
    if (
      !streamConnected.current ||
      event.isComposing ||
      composing.current ||
      event.key === "Process"
    )
      return;
    if (event.getModifierState("AltGraph")) return;
    const command = event.ctrlKey || event.metaKey;
    const key = event.key.toLowerCase();
    if (command && key === "c" && !event.altKey && !event.shiftKey) {
      event.preventDefault();
      if (event.isTrusted && !event.repeat && stream.current && textInput.current)
        void requestCopy(stream.current, textInput.current);
      return;
    }
    // Paste is handled by the textarea's input event. Keep other host shortcuts
    // local, except selection and modified navigation within the remote page.
    if (!routedKeys.has(event.key) && !(command && key === "a")) return;
    clearCopy();
    event.preventDefault();
    stream.current?.send({ type: "key", key: viewerKey(event) });
  };

  const sendInput = (input: HTMLTextAreaElement) => {
    const text = input.value;
    input.value = "";
    if (streamConnected.current && text) {
      clearCopy();
      stream.current?.send({ type: "text", text });
    }
  };

  return (
    <div class="browser-page-view">
      <div
        ref={surface}
        class="browser-page-surface"
        tabindex={-1}
        role="application"
        aria-label={label}
        onMouseDown={onHistoryButton}
        onMouseUp={onHistoryButton}
        onAuxClick={onHistoryButton}
        onFocus={(event) => {
          if (event.target === event.currentTarget) focusInput();
        }}
      >
        {/* Keep the focused input mounted while the workspace suspends the stream. */}
        <textarea
          ref={textInput}
          class="browser-page-input-bridge"
          aria-label={`Input for ${page.title || page.url}`}
          tabindex={0}
          readOnly={!enabled || state !== "open"}
          spellcheck={false}
          autocapitalize="off"
          autocomplete="off"
          onKeyDown={onKeyDown}
          onBlur={cancelCopy}
          onCompositionStart={() => {
            cancelCopy();
            composing.current = streamConnected.current;
          }}
          onCompositionEnd={(event) => {
            const wasComposing = composing.current;
            composing.current = false;
            if (!wasComposing || !streamConnected.current) {
              event.currentTarget.value = "";
              return;
            }
            if (!event.currentTarget.value) event.currentTarget.value = event.data;
            sendInput(event.currentTarget);
          }}
          onInput={(event) => {
            if (!composing.current && !(event as InputEvent).isComposing)
              sendInput(event.currentTarget);
          }}
          onBeforeInput={(event) => {
            const input = event as InputEvent;
            if (!streamConnected.current || input.isComposing || composing.current) return;
            const key =
              input.inputType === "deleteContentBackward"
                ? "Backspace"
                : input.inputType === "deleteContentForward"
                  ? "Delete"
                  : null;
            if (!key) return;
            clearCopy();
            event.preventDefault();
            stream.current?.send({ type: "key", key });
          }}
        />
        <canvas
          ref={frame}
          class="browser-page-frame"
          style={{ zoom: viewerZoom }}
          width={1}
          height={1}
          aria-hidden="true"
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={onPointerUp}
          onPointerCancel={(event) => cancelPointer(event.pointerId)}
          onLostPointerCapture={(event) => cancelPointer(event.pointerId)}
        />
        {manualText !== null && (
          <div
            class="browser-page-copy"
            onKeyDown={(event) => {
              if (event.key !== "Escape") return;
              event.preventDefault();
              event.stopPropagation();
              dismissCopy();
            }}
          >
            <p role="status">Automatic copy unavailable. Select and copy the text.</p>
            <textarea ref={manualCopyInput} aria-label="Text to copy" readOnly value={manualText} />
            <div>
              <button
                type="button"
                onClick={() => {
                  if (copyWithGesture(manualText)) {
                    dismissCopy();
                  } else {
                    manualCopyInput.current?.focus({ preventScroll: true });
                    manualCopyInput.current?.select();
                  }
                }}
              >
                Copy
              </button>
              <button type="button" onClick={dismissCopy}>
                Dismiss
              </button>
            </div>
          </div>
        )}
        {(state !== "open" || !drawn) && (
          <p class="browser-page-status" role="status">
            {state !== "open" ? (failure ?? "Connecting.") : "Waiting for first frame."}
          </p>
        )}
      </div>
    </div>
  );
}
