import { useLayoutEffect, useRef } from "preact/hooks";
import "./quiet.css";

const spacing = 14;
const reach = 156;

export function QuietBackground() {
  const canvas = useRef<HTMLCanvasElement>(null);
  useLayoutEffect(() => {
    const surface = canvas.current!;
    const ctx = surface.getContext("2d");
    if (!ctx) return;
    let frame = 0;
    let lastMove = 0;
    let lastPaint = 0;
    let x = 0;
    let y = 0;
    let targetX = 0;
    let targetY = 0;
    let pressure = 0;

    // A slight bend in the rows catches the light. Only the small patch under
    // the pointer needs repainting as it lifts and settles back into place.
    const paint = (left: number, top: number, right: number, bottom: number) => {
      ctx.save();
      ctx.beginPath();
      ctx.rect(left, top, right - left, bottom - top);
      ctx.clip();
      ctx.clearRect(left, top, right - left, bottom - top);
      ctx.fillStyle = "#adbed2";
      const firstRow = Math.floor((top - 48) / spacing);
      const firstColumn = Math.floor((left - 24) / spacing);
      for (let row = firstRow; row * spacing < bottom + 48; row++) {
        for (let col = firstColumn; col * spacing < right + 24; col++) {
          const u = col * spacing + ((row & 1) * spacing) / 2;
          const bend = Math.sin(u / 165 + row / 9) + Math.cos(u / 248 - row / 8);
          const v = row * spacing + 13 * bend;
          const dx = u - x;
          const dy = v - y;
          const falloff = Math.max(0, 1 - (dx * dx + dy * dy) / (reach * reach));
          const lift = pressure * falloff ** 3;
          ctx.globalAlpha = 0.105 + 0.032 * bend + lift * 0.31;
          ctx.beginPath();
          ctx.arc(u + dx * lift * 0.22, v + dy * lift * 0.22, 0.91 + lift * 0.34, 0, Math.PI * 2);
          ctx.fill();
        }
      }
      ctx.restore();
    };

    function settle(now: number) {
      const dt = Math.max(1, Math.min(60, now - lastPaint));
      const previousX = x;
      const previousY = y;
      const follow = 1 - Math.exp(-dt / 48);
      x += (targetX - x) * follow;
      y += (targetY - y) * follow;
      pressure =
        now - lastMove < 65 ? pressure + (1 - pressure) * follow : pressure * Math.exp(-dt / 155);
      if (pressure < 0.008) pressure = 0;
      const pad = reach + 3;
      paint(
        Math.floor(Math.min(x, previousX) - pad),
        Math.floor(Math.min(y, previousY) - pad),
        Math.ceil(Math.max(x, previousX) + pad),
        Math.ceil(Math.max(y, previousY) + pad),
      );
      lastPaint = now;
      frame = pressure ? requestAnimationFrame(settle) : 0;
    }

    function move(event: PointerEvent) {
      if (!surface.height || event.buttons || document.hidden) return;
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

    const observer = new ResizeObserver(() => {
      cancelAnimationFrame(frame);
      frame = 0;
      pressure = 0;
      const width = surface.clientWidth;
      const height = surface.clientHeight;
      const scale = Math.min(2, devicePixelRatio);
      surface.width = Math.round(width * scale);
      surface.height = Math.round(height * scale);
      if (!width || !height) return;
      ctx.scale(scale, scale);
      paint(0, 0, width, height);
    });
    observer.observe(surface);
    window.addEventListener("pointermove", move, { passive: true });
    window.addEventListener("pointerup", move, { passive: true });
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", move);
    };
  }, []);
  return (
    <div class="quiet-field" aria-hidden="true">
      <canvas ref={canvas} />
    </div>
  );
}
