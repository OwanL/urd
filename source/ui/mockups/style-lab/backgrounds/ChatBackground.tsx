import { useLayoutEffect, useRef } from "preact/hooks";
import { drawDots } from "./DotField.ts";
import type { InkEvent } from "./InkField.ts";
import "./backgrounds.css";

function inkField(surface: HTMLCanvasElement) {
  if (!surface.transferControlToOffscreen) return;
  let worker: Worker | undefined;
  let timer: number | undefined;
  let scale = 1;
  const send = (data: InkEvent) => worker?.postMessage(data);
  function resize(width: number, height: number) {
    clearTimeout(timer);
    if (width < 64 || height < 64) {
      send({ width: 0, height: 0 });
      return;
    }
    // Don't rebuild the fluid for every line of a streaming reply, or
    // increase the cost of the simulation on high-density displays.
    timer = window.setTimeout(() => {
      if (!worker) {
        worker = new Worker(new URL("./InkField.ts", import.meta.url), { type: "module" });
        const canvas = surface.transferControlToOffscreen();
        worker.postMessage(canvas, [canvas]);
      }
      scale = Math.min(1, Math.sqrt(360000 / (width * height)));
      send({ width: Math.round(width * scale), height: Math.round(height * scale) });
    }, 80);
  }
  return {
    resize,
    move: (x: number, y: number) => send({ x: x * scale, y: y * scale }),
    dispose() {
      clearTimeout(timer);
      worker?.terminate();
    },
  };
}

function dotField(surface: HTMLCanvasElement) {
  const ctx = surface.getContext("2d");
  if (!ctx) return;
  let brush: ReturnType<typeof drawDots> | undefined;
  let frame = 0;
  let lastMove = 0;
  let lastPaint = 0;
  let x = 0;
  let y = 0;
  let targetX = 0;
  let targetY = 0;
  let pressure = 0;

  function settle(now: number) {
    const dt = Math.max(1, Math.min(60, now - lastPaint));
    const follow = 1 - Math.exp(-dt / 48);
    x += (targetX - x) * follow;
    y += (targetY - y) * follow;
    pressure =
      now - lastMove < 65 ? pressure + (1 - pressure) * follow : pressure * Math.exp(-dt / 155);
    if (pressure < 0.008) pressure = 0;
    brush?.(x, y, pressure);
    lastPaint = now;
    frame = pressure ? requestAnimationFrame(settle) : 0;
  }

  return {
    resize(width: number, height: number) {
      cancelAnimationFrame(frame);
      frame = 0;
      pressure = 0;
      const scale = Math.min(2, devicePixelRatio);
      surface.width = Math.round(width * scale);
      surface.height = Math.round(height * scale);
      brush = surface.width && surface.height ? drawDots(ctx, scale) : undefined;
    },
    move(px: number, py: number) {
      if (!brush) return;
      targetX = px;
      targetY = py;
      lastMove = performance.now();
      if (!frame) {
        x = targetX;
        y = targetY;
        lastPaint = lastMove - 16;
        frame = requestAnimationFrame(settle);
      }
    },
    dispose: () => cancelAnimationFrame(frame),
  };
}

export function ChatBackground({ design }: { design: "quiet" | "ink" }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  useLayoutEffect(() => {
    const surface = canvas.current!;
    const field = design === "ink" ? inkField(surface) : dotField(surface);
    if (!field) return;
    const layer = surface.parentElement!;
    const visible = () => !document.hidden && getComputedStyle(layer).visibility === "visible";
    const resize = () => {
      if (visible()) field.resize(surface.clientWidth, surface.clientHeight);
      else field.resize(0, 0);
    };
    const transition = (event: TransitionEvent) => {
      if (event.propertyName === "visibility") resize();
    };
    const move = (event: PointerEvent) => {
      if (!event.isPrimary || event.buttons > 1) return;
      if (event.type === "pointerup" && event.pointerType !== "touch") return;
      if (event.buttons && (design !== "ink" || event.pointerType === "touch")) return;
      if (!(event.target instanceof Element) || !event.target.closest(".transcript")) return;
      if (event.target.closest(".empty-chat-overview, .transcript-messages") || !visible()) return;
      const rect = surface.getBoundingClientRect();
      if (event.clientY < rect.top || event.clientY > rect.bottom) return;
      field.move(event.clientX - rect.left, event.clientY - rect.top);
    };
    const observer = new ResizeObserver(resize);
    observer.observe(surface);
    layer.addEventListener("transitionend", transition);
    document.addEventListener("visibilitychange", resize);
    window.addEventListener("pointermove", move, { passive: true });
    window.addEventListener("pointerdown", move, { passive: true });
    window.addEventListener("pointerup", move, { passive: true });
    return () => {
      observer.disconnect();
      layer.removeEventListener("transitionend", transition);
      document.removeEventListener("visibilitychange", resize);
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerdown", move);
      window.removeEventListener("pointerup", move);
      field.dispose();
    };
  }, [design]);
  return (
    <div class={`chat-background ${design}-field`} aria-hidden="true">
      <canvas key={design} ref={canvas} />
    </div>
  );
}
