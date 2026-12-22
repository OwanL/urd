import type { RefObject, TargetedPointerEvent } from "preact";
import { useCallback, useRef } from "preact/hooks";
import type { BrowserPageStream } from "./BrowserPageStream.ts";

type Point = { x: number; y: number };
type PointerGesture = { id: number; canvas: HTMLCanvasElement } & (
  | { kind: "mouse"; next: Point | null; animation: number | null }
  | { kind: "tap"; touch: boolean; start: Point; last: Point; dragging: boolean }
);

// Frames arrive at their natural size and CSS contains them into the surface,
// so pointer coordinates map back through the same fit.
export function mapPoint(
  canvas: HTMLCanvasElement,
  clientX: number,
  clientY: number,
  clampOutside = true,
): Point | null {
  if (!canvas.width || !canvas.height) return null;
  const bounds = canvas.getBoundingClientRect();
  if (!bounds.width || !bounds.height) return null;
  if (
    !clampOutside &&
    (clientX < bounds.left ||
      clientX >= bounds.right ||
      clientY < bounds.top ||
      clientY >= bounds.bottom)
  )
    return null;
  return {
    x: clampPixel(((clientX - bounds.left) / bounds.width) * canvas.width, canvas.width),
    y: clampPixel(((clientY - bounds.top) / bounds.height) * canvas.height, canvas.height),
  };
}

export function frameScale(canvas: HTMLCanvasElement): number {
  if (!canvas.width || !canvas.height) return 0;
  const bounds = canvas.getBoundingClientRect();
  return Math.min(bounds.width / canvas.width, bounds.height / canvas.height);
}

function clampPixel(value: number, extent: number): number {
  return Math.min(Math.max(Math.round(value), 0), extent - 1);
}

export function useBrowserPagePointer(
  stream: RefObject<BrowserPageStream | null>,
  streamConnected: RefObject<boolean>,
  focusInput: () => void,
) {
  const pointer = useRef<PointerGesture | null>(null);

  const takePointer = useCallback((id?: number): PointerGesture | null => {
    const gesture = pointer.current;
    if (!gesture || (id !== undefined && id !== gesture.id)) return null;
    pointer.current = null;
    if (gesture.kind === "mouse" && gesture.animation !== null)
      cancelAnimationFrame(gesture.animation);
    if (gesture.canvas.hasPointerCapture(gesture.id))
      gesture.canvas.releasePointerCapture(gesture.id);
    return gesture;
  }, []);

  const cancelPointer = useCallback(
    (id?: number) => {
      if (takePointer(id)?.kind === "mouse")
        stream.current?.send({ type: "pointer", phase: "cancel" });
    },
    [stream, takePointer],
  );

  const onPointerDown = (event: TargetedPointerEvent<HTMLCanvasElement>) => {
    if (event.button !== 0 || pointer.current) return;
    const canvas = event.currentTarget;
    const point = mapPoint(canvas, event.clientX, event.clientY);
    if (!point) return;
    event.preventDefault();
    focusInput();
    if (!streamConnected.current) return;
    const id = event.pointerId;
    const mouse = event.pointerType === "mouse";
    canvas.setPointerCapture(id);
    if (mouse && !stream.current?.send({ type: "pointer", phase: "down", ...point })) {
      if (canvas.hasPointerCapture(id)) canvas.releasePointerCapture(id);
      return;
    }
    const start = { x: event.clientX, y: event.clientY };
    pointer.current = mouse
      ? { id, canvas, kind: "mouse", next: null, animation: null }
      : {
          id,
          canvas,
          kind: "tap",
          touch: event.pointerType === "touch",
          start,
          last: start,
          dragging: false,
        };
  };

  const onPointerMove = (event: PointerEvent) => {
    const gesture = pointer.current;
    if (!gesture || gesture.id !== event.pointerId) return;
    const { canvas } = gesture;
    const point = mapPoint(canvas, event.clientX, event.clientY);
    if (gesture.kind === "mouse") {
      if (!(event.buttons & 1)) {
        cancelPointer(event.pointerId);
        return;
      }
      if (!point) return;
      gesture.next = point;
      if (gesture.animation === null) {
        gesture.animation = requestAnimationFrame(() => {
          gesture.animation = null;
          const latest = gesture.next;
          gesture.next = null;
          if (pointer.current === gesture && latest)
            stream.current?.send({ type: "pointer", phase: "move", ...latest });
        });
      }
      return;
    }
    if (Math.hypot(event.clientX - gesture.start.x, event.clientY - gesture.start.y) > 8)
      gesture.dragging = true;
    if (gesture.dragging && gesture.touch) {
      const scale = frameScale(canvas);
      if (point && scale)
        stream.current?.send({
          type: "wheel",
          dx: (gesture.last.x - event.clientX) / scale,
          dy: (gesture.last.y - event.clientY) / scale,
          ...point,
        });
    }
    gesture.last = { x: event.clientX, y: event.clientY };
  };

  const onPointerUp = (event: PointerEvent) => {
    const gesture = takePointer(event.pointerId);
    if (!gesture) return;
    const point = mapPoint(gesture.canvas, event.clientX, event.clientY, gesture.kind !== "mouse");
    if (gesture.kind === "mouse") {
      if (gesture.next) stream.current?.send({ type: "pointer", phase: "move", ...gesture.next });
      // Releasing outside the view preserves the selection without clicking an edge target.
      stream.current?.send(
        point ? { type: "pointer", phase: "up", ...point } : { type: "pointer", phase: "cancel" },
      );
      return;
    }
    if (
      gesture.dragging ||
      Math.hypot(event.clientX - gesture.start.x, event.clientY - gesture.start.y) > 8
    )
      return;
    if (point) stream.current?.send({ type: "click", ...point });
  };

  return { onPointerDown, onPointerMove, onPointerUp, cancelPointer };
}
