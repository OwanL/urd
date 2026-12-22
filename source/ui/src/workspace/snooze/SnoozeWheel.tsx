import { useLayoutEffect, useRef } from "preact/hooks";
import { maximumSnoozeMinutes } from "./SnoozeDuration.ts";

export const rowHeight = 25;
const dragThreshold = 4;

export function SnoozeWheel({
  label,
  step,
  count,
  minutes,
  adjust,
  disabled,
}: {
  label: string;
  step: number;
  count: number;
  minutes: number;
  adjust: (value: number) => void;
  disabled: boolean;
}) {
  const value = Math.floor(minutes / step) % count;
  const maximum = minutes >= maximumSnoozeMinutes && step !== 1440 ? 0 : count - 1;
  const wheel = useRef<HTMLDivElement>(null);
  const reported = useRef<number | null>(null);
  const drag = useRef<{
    id: number;
    x: number;
    y: number;
    top: number;
    moved: boolean;
    option: number | null;
  } | null>(null);

  useLayoutEffect(() => {
    const element = wheel.current;
    if (!element || (reported.current === value && !disabled)) return;
    reported.current = value;
    const position = () => element.scrollTo({ top: value * rowHeight, behavior: "instant" });
    if (element.clientHeight) return position();
    const frame = requestAnimationFrame(position);
    return () => cancelAnimationFrame(frame);
  }, [value, disabled]);

  function centered(element: HTMLDivElement) {
    return Math.max(0, Math.min(maximum, Math.round(element.scrollTop / rowHeight)));
  }

  function publish(next: number) {
    if (disabled || reported.current === next) return;
    reported.current = next;
    adjust(next);
  }

  function select(element: HTMLDivElement, next: number) {
    const target = Math.max(0, Math.min(maximum, next));
    element.scrollTo({ top: target * rowHeight, behavior: "instant" });
    publish(target);
  }

  function finish(element: HTMLDivElement, id: number, click: boolean) {
    const gesture = drag.current;
    if (gesture?.id !== id) return;
    drag.current = null;
    delete element.dataset.dragging;
    if (!disabled && (gesture.moved || (click && gesture.option !== null)))
      select(element, gesture.moved ? centered(element) : gesture.option!);
  }

  return (
    <div
      ref={wheel}
      class="snooze-wheel"
      style={{ "--snooze-row-height": `${rowHeight}px` }}
      role="spinbutton"
      aria-label={label}
      aria-valuenow={value}
      aria-valuemin={0}
      aria-valuemax={maximum}
      aria-disabled={disabled}
      tabIndex={0}
      onScroll={(event) => {
        if (disabled || reported.current === null) return;
        const element = event.currentTarget;
        const next = centered(element);
        if (element.scrollTop > maximum * rowHeight) element.scrollTop = maximum * rowHeight;
        publish(next);
      }}
      onPointerDown={(event) => {
        if (disabled || event.pointerType !== "mouse" || event.button !== 0) return;
        const element = event.currentTarget;
        const option = (event.target as HTMLElement).closest<HTMLElement>("[data-option]")?.dataset
          .option;
        drag.current = {
          id: event.pointerId,
          x: event.clientX,
          y: event.clientY,
          top: element.scrollTop,
          moved: false,
          option: option === undefined ? null : Number(option),
        };
        element.focus({ preventScroll: true });
        element.setPointerCapture(event.pointerId);
      }}
      onPointerMove={(event) => {
        const gesture = drag.current;
        if (disabled || gesture?.id !== event.pointerId) return;
        const offset = gesture.y - event.clientY;
        if (
          !gesture.moved &&
          Math.max(Math.abs(offset), Math.abs(gesture.x - event.clientX)) < dragThreshold
        )
          return;
        gesture.moved = true;
        event.currentTarget.dataset.dragging = "";
        event.currentTarget.scrollTop = gesture.top + offset;
        publish(centered(event.currentTarget));
      }}
      onPointerUp={(event) => {
        const hit = document.elementFromPoint(event.clientX, event.clientY);
        finish(event.currentTarget, event.pointerId, event.currentTarget.contains(hit));
      }}
      onPointerCancel={(event) => finish(event.currentTarget, event.pointerId, false)}
      onLostPointerCapture={(event) => finish(event.currentTarget, event.pointerId, false)}
      onClick={(event) => {
        if (disabled || (event instanceof PointerEvent && event.pointerType === "mouse")) return;
        const option = (event.target as HTMLElement).closest<HTMLElement>("[data-option]")?.dataset
          .option;
        if (option !== undefined) select(event.currentTarget, Number(option));
      }}
      onKeyDown={(event) => {
        if (disabled) return;
        const current = centered(event.currentTarget);
        const keys: Record<string, number> = {
          ArrowUp: current + 1,
          ArrowDown: current - 1,
          PageUp: current + 10,
          PageDown: current - 10,
          Home: 0,
          End: maximum,
        };
        if (!Object.hasOwn(keys, event.key)) return;
        event.preventDefault();
        select(event.currentTarget, keys[event.key]!);
      }}
    >
      {Array.from({ length: count }, (_, index) => (
        <span key={index} aria-hidden="true" data-option={index} data-selected={index === value}>
          {String(index).padStart(step === 1 ? 2 : 1, "0")}
        </span>
      ))}
    </div>
  );
}
