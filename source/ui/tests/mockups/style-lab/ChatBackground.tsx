import { useLayoutEffect, useRef } from "preact/hooks";
import { drawDots } from "./DotField.ts";
import { drawInk } from "./InkField.ts";
import "./backgrounds.css";

type Brush = (x: number, y: number, pressure: number, time: number) => void;

export function ChatBackground({ design }: { design: "quiet" | "ink" }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  useLayoutEffect(() => {
    const surface = canvas.current!;
    const ctx = surface.getContext("2d");
    if (!ctx) return;
    const image = design === "ink" ? new Image() : null;
    const decay = image ? 225 : 155;
    let brush: Brush | undefined;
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
        now - lastMove < 65 ? pressure + (1 - pressure) * follow : pressure * Math.exp(-dt / decay);
      if (pressure < 0.008) pressure = 0;
      brush?.(x, y, pressure, now);
      lastPaint = now;
      frame = pressure ? requestAnimationFrame(settle) : 0;
    }

    function move(event: PointerEvent) {
      if (!brush || event.buttons || document.hidden) return;
      if (event.type === "pointerup" && event.pointerType !== "touch") return;
      if (!(event.target instanceof Element) || !event.target.closest(".transcript")) return;
      if (event.target.closest(".empty-chat-overview, .transcript-messages")) return;
      if (getComputedStyle(surface).visibility !== "visible") return;
      const rect = surface.getBoundingClientRect();
      if (event.clientY < rect.top || event.clientY > rect.bottom) return;
      targetX = event.clientX - rect.left;
      targetY = event.clientY - rect.top;
      lastMove = performance.now();
      if (!frame) {
        x = targetX;
        y = targetY;
        lastPaint = lastMove - 16;
        frame = requestAnimationFrame(settle);
      }
    }

    const resize = () => {
      cancelAnimationFrame(frame);
      frame = 0;
      pressure = 0;
      brush = undefined;
      const width = surface.clientWidth;
      const height = surface.clientHeight;
      const scale = Math.min(image ? 1.25 : 2, devicePixelRatio);
      surface.width = Math.round(width * scale);
      surface.height = Math.round(height * scale);
      if (!surface.width || !surface.height) return;
      if (!image) brush = drawDots(ctx, scale);
      else if (image.naturalWidth) brush = drawInk(ctx, scale, image);
      else if (!image.src) {
        image.onload = resize;
        image.src = new URL("./crossing.webp", import.meta.url).href;
      }
    };
    const observer = new ResizeObserver(resize);
    observer.observe(surface);
    window.addEventListener("pointermove", move, { passive: true });
    window.addEventListener("pointerup", move, { passive: true });
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      if (image) image.onload = null;
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", move);
    };
  }, [design]);
  return (
    <div class={`chat-background ${design}-field`} aria-hidden="true">
      <canvas ref={canvas} />
    </div>
  );
}
