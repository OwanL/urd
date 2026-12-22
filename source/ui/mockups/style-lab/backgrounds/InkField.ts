import { cell, inkFlow } from "./InkFlow.ts";
import { inkWash, noise } from "./InkWash.ts";

type Point = { x: number; y: number };
export type InkEvent = OffscreenCanvas | { width: number; height: number } | Point;

function drawInk(ctx: OffscreenCanvasRenderingContext2D) {
  const { width, height } = ctx.canvas;
  const wash = inkWash(width, height);
  let ink = wash.pigment;
  let next = new Float32Array(ink.length);
  const flow = inkFlow(width, height);
  const { columns, rows, u, v } = flow;
  let previous: Point | undefined;
  let phase = Math.random() * 100;

  // Give the outer edges an initial current. This dies away even if the
  // pointer never enters the chat.
  flow.sweep((i, x, y) => {
    const t = width > height ? x / columns : y / rows;
    const strength = Math.max(0, Math.abs(t - 0.5) * 3 - 0.2);
    u[i] =
      (noise(x * 0.045, y * 0.045) * 1.9 + noise(x * 0.175, y * 0.175) * 0.46 + 0.47) * strength;
    v[i] =
      (noise(x * 0.045 + 213, y * 0.045) * 1.24 + noise(x * 0.175 + 36, y * 0.175) * 0.39 - 0.13) *
      strength;
  });

  function stroke(point: Point, start: boolean) {
    const { x, y } = point;
    const from =
      !previous || start || Math.hypot(x - previous.x, y - previous.y) > 150 ? point : previous;
    const tap = from === point;
    previous = point;
    const dx = x - from.x;
    const dy = y - from.y;
    const length = Math.hypot(dx, dy);
    const radius = 32 + 19 / (1 + length * 0.125);
    const pull = Math.min(0.31, 1.82 / (length + 0.01));
    const left = Math.max(0, Math.floor(Math.min(x, from.x) - radius * 2.5));
    const right = Math.min(width, Math.ceil(Math.max(x, from.x) + radius * 2.5));
    const top = Math.max(0, Math.floor(Math.min(y, from.y) - radius * 2.5));
    const bottom = Math.min(height, Math.ceil(Math.max(y, from.y) + radius * 2.5));
    // Distance to a segment, not just the latest pointer position: quick
    // flicks pull a narrow continuous line, slow strokes pool more pigment.
    const along = (px: number, py: number) =>
      Math.max(
        0,
        Math.min(1, ((px - from.x) * dx + (py - from.y) * dy) / Math.max(0.01, length * length)),
      );
    for (let py = top; py < bottom; py++) {
      for (let px = left; px < right; px++) {
        const t = along(px, py);
        // A slanted nib lays down a torn black core and a diffuse grey wake.
        const sx = px - from.x - t * dx;
        const sy = py - from.y - t * dy;
        const distance = (0.56 * Math.abs(sx) + 1.72 * Math.abs(sy + sx * 0.34)) / radius;
        if (distance > 1.4) continue;
        const blot = noise(px * 0.023, py * 0.029 + phase * 0.013);
        const fibres = noise(px * 0.031, (py + px * 0.34) * 0.22 + phase * 0.009);
        const grit = blot * 0.71 + fibres * 0.91 + 0.42 * noise(px * 0.096, py * 0.117);
        const wet = Math.min(0.82, Math.max(0, 1.13 - distance + grit * 0.89) * 1.18);
        const core = Math.min(1, Math.max(0, (0.49 - distance + 0.62 * grit) * 9));
        const dye = 0.52 + 0.68 * grit + 0.42 * blot - 1.21 * core;
        const i = py * width + px;
        ink[i] = ink[i]! * (1 - wet) + wet * dye;
      }
    }

    const vx = tap ? 4.8 : dx * pull + 1.13;
    const vy = tap ? -1.53 : dy * pull - 0.36;
    for (let row = Math.floor(top / cell); row * cell < bottom; row++) {
      for (let col = Math.floor(left / cell); col * cell < right; col++) {
        const t = along(col * cell, row * cell);
        const rx = (col * cell - from.x - dx * t) / radius;
        const ry = (row * cell - from.y - dy * t) / radius;
        const force = Math.exp(-0.88 * (rx * rx + ry * ry));
        const i = (row + 1) * columns + col + 1;
        u[i] = u[i]! + force * (vx + noise(col * 0.15 + phase * 0.045, row * 0.55) * 4.4);
        v[i] = v[i]! + force * (vy + noise(col * 0.35, row * 0.42 + phase * 0.038 + 18) * 1.73);
      }
    }
  }

  ctx.putImageData(wash.paint(ink), 0, 0);
  let still: OffscreenCanvas | undefined;
  let restingInk: Float32Array | undefined;
  let fade = 0;
  return (dt: number, idle: number, point?: Point) => {
    phase += dt;
    if (point) {
      if (!still) {
        restingInk = ink.slice();
        still = new OffscreenCanvas(width, height);
        still.getContext("2d")!.drawImage(ctx.canvas, 0, 0);
      }
      stroke(point, idle > 90);
      idle = 0;
    }
    flow.advance(dt);
    flow.carry(ink, next, dt);
    [ink, next] = [next, ink];
    ctx.putImageData(wash.paint(ink), 0, 0);
    if (!still || !restingInk) return idle < 1550;

    // Crossfade the print so the grain stays sharp as the stroke fades.
    fade = Math.max(0, (idle - 1250) / 1450, fade - dt / 9);
    if (!fade) return true;
    ctx.globalAlpha = Math.min(1, fade);
    ctx.drawImage(still, 0, 0);
    ctx.globalAlpha = 1;
    if (fade < 1) return true;
    fade = 0;
    ink.set(restingInk);
    flow.reset();
    return false;
  };
}

let surface: OffscreenCanvas;
let draw: ReturnType<typeof drawInk> | undefined;
let pointer: Point | undefined;
let frame = 0;
let lastPaint = 0;
let lastMove = 0;

function animate(now: number) {
  const elapsed = now - lastPaint;
  if (draw && elapsed >= 14) {
    const running = draw(Math.min(2, elapsed * 0.06), now - lastMove, pointer);
    if (pointer) lastMove = now;
    pointer = undefined;
    lastPaint = now;
    if (!running) {
      frame = 0;
      return;
    }
  }
  frame = requestAnimationFrame(animate);
}

onmessage = ({ data }: MessageEvent<InkEvent>) => {
  if (data instanceof OffscreenCanvas) {
    surface = data;
    return;
  }
  if ("width" in data) {
    cancelAnimationFrame(frame);
    frame = 0;
    pointer = undefined;
    draw = undefined;
    surface.width = data.width;
    surface.height = data.height;
    if (!data.width || !data.height) return;
    draw = drawInk(surface.getContext("2d", { alpha: false })!);
    lastMove = lastPaint = performance.now();
  } else pointer = data;
  if (draw && !frame) frame = requestAnimationFrame(animate);
};
