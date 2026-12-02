import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { MarkdownMessageView } from "../../markdown-rendering/MarkdownMessageView.tsx";
import type { MarkdownSavedSourcePosition } from "../../markdown-rendering/MarkdownMessageView.tsx";
import { RequestError } from "../../http/RequestError.ts";
import type { RichMessageBodyProps } from "./TranscriptDisplay.ts";
import { MarkdownRequestCadence } from "./MarkdownRequestCadence.ts";
import {
  observeTranscriptWarmth,
  refreshTranscriptWarmth,
  adjustTranscriptWarmthScroll,
  Warmth,
  hasTranscriptPin,
  type ScrollDirection,
  type WarmthPriority,
} from "../TranscriptWarmth.ts";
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
  const [blocked, setBlocked] = useState(false);
  const { display, root, sessionId, entry, registerSource, registerRestore } = props;

  // Register before paint so the next shared geometry pass can prioritize this body.
  useLayoutEffect(() => {
    const element = host.current;
    if (!element || !root) return;
    let stopped = false;
    let priority: WarmthPriority = Warmth.outside;
    let distance = Infinity;
    let direction: ScrollDirection | null = null;
    let lastHeight = 0;
    let published = false;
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
      if (stopped || (cause instanceof DOMException && cause.name === "AbortError")) return;
      if (cause instanceof RequestError && cause.status === 503) setError("Markdown is busy.");
      else setError(cause instanceof Error ? cause.message : "Markdown read failed.");
    };
    const pinned = () => published && hasTranscriptPin(element);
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
    async function release() {
      if (!view || releasing) return;
      const current = view;
      cancelTimer();
      cadence.reset();
      releasing = true;
      // The flow-root host includes Markdown margins in the frozen height.
      const height = published ? element!.getBoundingClientRect().height || lastHeight : 0;
      if (height > 0) element!.style.minHeight = `${height}px`;
      const work = current.dispose();
      display.release(work);
      try {
        await work;
      } catch (cause) {
        report(cause);
        throw cause;
      } finally {
        view = null;
        published = false;
        releasing = false;
        applied = "";
        restore = latest.current.saved;
      }
    }
    async function load() {
      restore = latest.current.saved;
      view = new MarkdownMessageView(element!, root!, display.retainedPieces, {
        changed(restoredScrollTop, estimatedBytes, adjustment) {
          if (adjustment) adjustTranscriptWarmthScroll(root!, adjustment);
          published = true;
          resource.estimate(estimatedBytes);
          element!.style.minHeight = "";
          setError(null);
          latest.current.onPublished?.(restoredScrollTop);
          schedule();
        },
        error: report,
      });
      await refresh();
    }
    const resource = display.formattedBodies.watch({
      start: load,
      stop: release,
      estimate: 128 * 1024,
      pinned,
      blocked: setBlocked,
    });
    function updatePriority() {
      if (view && !releasing && pinned()) {
        resource.update(Warmth.pinned);
      } else if (latest.current.paused || !latest.current.streamId) {
        resource.update(published ? Warmth.paused : Warmth.outside);
      } else {
        resource.update(priority, distance);
      }
    }
    async function refresh() {
      if (stopped) return;
      updatePriority();
      const active = view;
      if (!active || releasing) return;
      const current = latest.current;
      const paused = current.paused || !current.streamId;
      const visible = priority === Warmth.visible;
      await active.setPaused(paused);
      if (paused || stopped || releasing || view !== active) {
        cancelTimer();
        return;
      }
      // A retained panel may reappear at a new width while its view was paused.
      // Restore the parent's explicit source before testing gaps at the old scroll offset.
      if (current.saved) {
        const top = root!.scrollTop;
        if (active.restoreCapturedSource(current.saved)) {
          const restoredTop = root!.scrollTop;
          current.onPublished?.(restoredTop === top ? undefined : restoredTop);
        }
      }
      if (published && !visible) {
        cancelTimer();
        return;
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
          const publication = await active.setRequest(
            display.client.request(current.streamId!, sessionId, current.entry),
            restore,
          );
          if (publication === "published") restore = undefined;
        } else if (visible) {
          await active.refreshWindow(direction);
        }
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
      if (view) schedule();
    }
    update.current = () => {
      if (latest.current.paused) void refresh().catch(report);
      else schedule();
    };
    const unobserve = observeTranscriptWarmth(root, element, (next, gap, movement, height) => {
      // A panel can regain its box before its saved scroll position is restored.
      if (latest.current.paused) return;
      const wasVisible = priority === Warmth.visible;
      priority = next;
      distance = gap;
      direction = movement;
      if (height > 0) lastHeight = height;
      updatePriority();
      if (view && (wasVisible || next === Warmth.visible) && !latest.current.paused) schedule();
    });
    element.ownerDocument.addEventListener("selectionchange", selectionChanged);
    element.addEventListener("focusin", selectionChanged);
    element.addEventListener("focusout", selectionChanged);
    return () => {
      stopped = true;
      update.current = () => {};
      capture.current = async () => null;
      restoreSource.current = () => false;
      unobserve();
      element.ownerDocument.removeEventListener("selectionchange", selectionChanged);
      element.removeEventListener("focusin", selectionChanged);
      element.removeEventListener("focusout", selectionChanged);
      cancelAnimationFrame(frame);
      cancelTimer();
      resource.dispose();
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
  useLayoutEffect(() => {
    if (!props.paused) refreshTranscriptWarmth(root, host.current);
  }, [props.paused, root]);
  useEffect(() => update.current(), [props.paused, props.streamId, props.text]);
  return (
    <div class={`message message-${entry.kind === "user" ? "user" : "assistant"}`}>
      <div ref={host} style={{ display: "flow-root", minHeight: "1lh" }} />
      {blocked && !error && <div class="inline-error">Scroll to load this message.</div>}
      {error && (
        <div class="inline-error">
          {error} <button onClick={() => update.current()}>Retry read</button>
        </div>
      )}
    </div>
  );
}
