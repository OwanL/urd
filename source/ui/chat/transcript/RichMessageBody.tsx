import { useEffect, useRef, useState } from "preact/hooks";
import { MarkdownMessageView } from "../../markdown-rendering/MarkdownMessageView.tsx";
import type { MarkdownSavedSourcePosition } from "../../markdown-rendering/MarkdownMessageView.tsx";
import type { RichMessageBodyProps } from "./TranscriptDisplay.ts";
import { MarkdownRequestCadence } from "./MarkdownRequestCadence.ts";
import "../../markdown-rendering/markdown-renderer.css";

export function RichMessageBody(props: RichMessageBodyProps) {
  const host = useRef<HTMLDivElement>(null);
  const latest = useRef(props);
  latest.current = props;
  const update = useRef(() => {});
  const capture = useRef<(signal: AbortSignal) => Promise<MarkdownSavedSourcePosition | null>>(
    async () => null,
  );
  const restoreSource = useRef<(saved: MarkdownSavedSourcePosition) => boolean>(() => false);
  const [error, setError] = useState<string | null>(null);
  const { display, root, sessionId, entry, registerSource, registerRestore } = props;

  useEffect(() => {
    const element = host.current;
    if (!element || !root) return;
    let stopped = false;
    let nearViewport = false;
    let view: MarkdownMessageView | null = null;
    let restore = latest.current.saved;
    let releasing = false;
    let reading = false;
    let queued = false;
    let applied = "";
    let frame = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const cadence = new MarkdownRequestCadence();
    function cancelTimer() {
      if (timer !== undefined) clearTimeout(timer);
      timer = undefined;
    }
    const report = (cause: unknown) => {
      if (!stopped && !(cause instanceof DOMException && cause.name === "AbortError"))
        setError(cause instanceof Error ? cause.message : "Markdown read failed.");
    };
    const pinned = () => {
      const selection = element.ownerDocument.getSelection();
      return (
        element.contains(element.ownerDocument.activeElement) ||
        Boolean(
          selection &&
          !selection.isCollapsed &&
          selection.rangeCount &&
          selection.getRangeAt(0).intersectsNode(element),
        )
      );
    };
    async function capturePosition(signal: AbortSignal) {
      signal.throwIfAborted();
      const current = view;
      if (!current || releasing || stopped) return null;
      const position = await current.captureSource(signal);
      signal.throwIfAborted();
      return view === current ? position : null;
    }
    capture.current = capturePosition;
    restoreSource.current = (position) => view?.restoreCapturedSource(position) ?? false;
    function release() {
      if (!view || releasing) return;
      const current = view;
      cancelTimer();
      cadence.reset();
      releasing = true;
      // The flow-root host includes Markdown margins in the frozen height.
      element!.style.minHeight = `${element!.getBoundingClientRect().height}px`;
      const work = current.dispose();
      display.release(work);
      void work
        .then(() => {}, report)
        .finally(() => {
          if (view === current) view = null;
          releasing = false;
          applied = "";
          if (!latest.current.paused) schedule();
        });
    }
    async function refresh() {
      if (stopped || releasing) return;
      if (!nearViewport && !latest.current.paused && !pinned()) {
        release();
        return;
      }
      const current = latest.current;
      const paused = current.paused || !current.streamId;
      if (!view && paused) return;
      view ??= new MarkdownMessageView(element!, root!, display.retainedPieces, {
        changed(restoredScrollTop) {
          element!.style.minHeight = "";
          setError(null);
          latest.current.onPublished?.(restoredScrollTop);
          schedule();
        },
        error: report,
      });
      await view.setPaused(paused);
      if (paused || stopped || releasing) {
        cancelTimer();
        return;
      }
      // A retained panel may reappear at a new width while its view was paused.
      // Restore the parent's explicit source before testing gaps at the old scroll offset.
      if (current.saved) {
        const top = root!.scrollTop;
        if (view.restoreCapturedSource(current.saved)) {
          const restoredTop = root!.scrollTop;
          current.onPublished?.(restoredTop === top ? undefined : restoredTop);
        }
      }
      if (reading) {
        queued = true;
        return;
      }
      const tail = current.text.availableThrough;
      const key = `${current.streamId}/${tail.segmentIndex}/${tail.utf8Offset}/${current.text.isClosed}/${current.text.finalOutputCommitted}`;
      const delay = cadence.delay(
        performance.now(),
        current.text.isClosed || current.text.finalOutputCommitted,
      );
      const request = key !== applied && delay === 0;
      if (key !== applied && !request && timer === undefined)
        timer = setTimeout(() => {
          timer = undefined;
          schedule();
        }, delay);
      if (request) cancelTimer();
      reading = true;
      try {
        if (request) {
          applied = key;
          cadence.started(performance.now());
          const publication = await view.setRequest(
            display.client.request(current.streamId!, sessionId, current.entry),
            restore,
          );
          if (publication === "published") restore = undefined;
        } else if (nearViewport) {
          const port = root!.getBoundingClientRect();
          const gapVisible = [
            ...element!.querySelectorAll<HTMLElement>("[data-markdown-gap]"),
          ].some((gap) => {
            const rect = gap.getBoundingClientRect();
            return rect.bottom > port.top && rect.top < port.bottom;
          });
          if (gapVisible) await view.refreshWindow();
        }
        if (!stopped && nearViewport && !latest.current.paused)
          await capturePosition(new AbortController().signal);
      } catch (cause) {
        if (cause instanceof DOMException && cause.name === "AbortError") {
          // Other rows can reflow during a seek. Retry its new target without
          // reopening the generation at the old, now offscreen source position.
          queued = true;
        } else {
          applied = "";
          cadence.reset();
          report(cause);
        }
      } finally {
        reading = false;
        if (queued) {
          queued = false;
          schedule();
        }
      }
    }
    function schedule() {
      if (!stopped && !frame)
        frame = requestAnimationFrame(() => {
          frame = 0;
          void refresh().catch(report);
        });
    }
    function selectionChanged() {
      if (!latest.current.paused && view) schedule();
    }
    function scrolled() {
      if (!latest.current.paused && nearViewport) schedule();
    }
    update.current = schedule;
    // Warm the body before it enters the scrollport and keep it on short reversals.
    const observer = new IntersectionObserver(
      ([intersection]) => {
        nearViewport = intersection?.isIntersecting ?? false;
        schedule();
      },
      { root, rootMargin: "160px 0px" },
    );
    observer.observe(element);
    root.addEventListener("scroll", scrolled, { passive: true });
    element.ownerDocument.addEventListener("selectionchange", selectionChanged);
    element.addEventListener("focusout", selectionChanged);
    return () => {
      stopped = true;
      update.current = () => {};
      capture.current = async () => null;
      restoreSource.current = () => false;
      observer.disconnect();
      root.removeEventListener("scroll", scrolled);
      element.ownerDocument.removeEventListener("selectionchange", selectionChanged);
      element.removeEventListener("focusout", selectionChanged);
      cancelAnimationFrame(frame);
      cancelTimer();
      release();
    };
  }, [
    display,
    root,
    sessionId,
    entry.executionId,
    entry.entryId,
    entry.kind,
    entry.historyRevision,
  ]);

  useEffect(() => {
    registerSource?.((signal) => capture.current(signal));
    return () => registerSource?.(null);
  }, [registerSource]);
  useEffect(() => {
    registerRestore?.((position) => restoreSource.current(position));
    return () => registerRestore?.(null);
  }, [registerRestore]);
  useEffect(() => update.current(), [props.paused, props.streamId, props.text]);
  return (
    <div class={`message message-${entry.kind === "user" ? "user" : "assistant"}`}>
      <div ref={host} style={{ display: "flow-root", minHeight: "1lh" }} />
      {error && (
        <div class="inline-error">
          {error} <button onClick={() => update.current()}>Retry read</button>
        </div>
      )}
    </div>
  );
}
