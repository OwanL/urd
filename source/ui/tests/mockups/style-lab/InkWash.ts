import { sample } from "./InkFlow.ts";

// A concentration can cross several light and dark bands. This gives the
// wash a ragged silver edge, with flecks of ochre where wet strokes overlap.
function inkPalette() {
  const ctx = new OffscreenCanvas(1024, 1).getContext("2d")!;
  const gradient = ctx.createLinearGradient(0, 0, 1024, 0);
  const stops: [number, string][] = [
    [0.05, "#050505"],
    [0.16, "#0e1215"],
    [0.265, "#233035"],
    [0.285, "#586165"],
    [0.31, "#2f3a3f"],
    [0.4, "#080a0d"],
    [0.5, "#29373f"],
    [0.55, "#4e606a"],
    [0.6, "#9ba6aa"],
    [0.62, "#a7afac"],
    [0.64, "#1b232a"],
    [0.66, "#090b0d"],
    [0.73, "#0c1218"],
    [0.82, "#4a4c4a"],
    [0.84, "#c5a277"],
    [0.88, "#0f0f14"],
    [0.92, "#090b0f"],
    [1.03, "#cccdc4"],
    [1.09, "#0c0e11"],
    [1.28, "#606e78"],
    [1.41, "#0b0f13"],
    [2, "#050505"],
  ];
  for (const [density, color] of stops) gradient.addColorStop(density / 2, color);
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, 1024, 1);
  return new Uint32Array(ctx.getImageData(0, 0, 1024, 1).data.buffer);
}

const palette = inkPalette();
let seed = 345;
const texture = Float32Array.from({ length: 256 * 256 }, () => {
  seed = (seed * 16807) % 2147483647;
  return seed / 2147483647 - 0.5;
});

export function noise(x: number, y: number) {
  const col = Math.floor(x);
  const row = Math.floor(y);
  const a = col & 255;
  const b = (col + 1) & 255;
  const top = (row & 255) * 256;
  const bottom = ((row + 1) & 255) * 256;
  const fx = (x - col) ** 2 * (3 - 2 * (x - col));
  const fy = (y - row) ** 2 * (3 - 2 * (y - row));
  return (
    (texture[top + a]! * (1 - fx) + texture[top + b]! * fx) * (1 - fy) +
    (texture[bottom + a]! * (1 - fx) + texture[bottom + b]! * fx) * fy
  );
}

function grain(x: number, y: number) {
  return (
    noise(x, y) +
    0.51 * noise(x * 2.16 + 48, y * 2.11) +
    0.22 * noise(31 + x * 5.28, 11 + y * 4.56) +
    0.11 * noise(x * 10.54, y * 10.3)
  );
}

// Twist a band of pigment around the empty centre before wetting the paper.
const eddies = [
  [0.216, 0.69, 4.9],
  [0.81, 0.355, -5.1],
  [0.113, 0.845, -3.74],
  [0.715, 0.267, 3.68],
  [0.943, 0.22, 3.7],
] as const;

function density(u: number, v: number) {
  let x = u * 2.8;
  let y = v * 1.47;
  for (const [cx, cy, strength] of eddies) {
    const dx = x - cx * 2.8;
    const dy = y - cy * 1.47;
    const angle = strength / (1 + (dx * dx + dy * dy) * 19);
    const cos = Math.cos(angle) - 1;
    const sin = Math.sin(angle);
    x += dx * cos - dy * sin;
    y += dy * cos + dx * sin;
  }
  const a = x + 0.34 * grain(x * 1.8 + 23, y * 1.81 + 57);
  const b = y + 0.29 * grain(x * 1.8 + 9, y * 1.9);
  x = a + 0.23 * grain(1.7 * a + 2.17, b * 1.7 + 35);
  y = b + 0.22 * grain(1.7 * a + 8, b * 1.7 + 81);
  const distance = Math.abs(y / 1.47 - 0.535 - 0.216 * Math.cos(x * 1.63 + 0.3));
  const centre = Math.exp(-((u - 0.5) ** 2 * 21 + (v - 0.5) ** 2 * 12));
  const ripple = grain(x * 1.2 + 7, y * 2.1) + 0.38 * noise(5 * x, 5 * y);
  const veins = 0.137 * Math.sin(y * 21 + 7 * x) + 0.058 * Math.sin(y * 52 + x * 11);
  return Math.max(0, 0.635 - 1.35 * distance + 0.455 * ripple + veins - 0.66 * centre);
}

export function inkWash(width: number, height: number) {
  const stride = Math.ceil(width / 2) + 1;
  const coarse = new Float32Array(stride * (Math.ceil(height / 2) + 1));
  for (let i = 0; i < coarse.length; i++) {
    const x = ((i % stride) * 2) / width;
    const y = (Math.floor(i / stride) * 2) / height;
    coarse[i] = width > height ? density(x, y) : density(y, 1 - x);
  }
  const pigment = new Float32Array(width * height);
  const paper = new Float32Array(width * height);
  const image = new ImageData(width, height);
  const pixels = new Uint32Array(image.data.buffer);
  for (let i = 0; i < pigment.length; i++) {
    pigment[i] = sample(coarse, stride, (i % width) / 2, Math.floor(i / width) / 2);
    paper[i] = Math.random() - 0.5;
  }
  function paint(ink: Float32Array) {
    for (let i = 0; i < pixels.length; i++) {
      const level = ink[i]!;
      const color = level * 512 + paper[i]! * (5 + level * 11);
      pixels[i] = palette[Math.min(1023, Math.max(0, Math.floor(color)))]!;
    }
    return image;
  }
  return { pigment, paint };
}
