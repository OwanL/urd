import { sample } from "./InkFlow.ts";

// Keep the tones ordered so thinning ink reveals grey paper, not a shiny rim.
function inkPalette() {
  const ctx = new OffscreenCanvas(512, 1).getContext("2d")!;
  const gradient = ctx.createLinearGradient(0, 0, 512, 0);
  const stops: [number, string][] = [
    [0, "#050505"],
    [0.12, "#0c0e10"],
    [0.22, "#191d21"],
    [0.25, "#2d3238"],
    [0.42, "#353c42"],
    [0.44, "#505960"],
    [0.68, "#656c72"],
    [0.71, "#868d92"],
    [1, "#a2a9ab"],
  ];
  for (const [light, color] of stops) gradient.addColorStop(light, color);
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, 512, 1);
  return new Uint32Array(ctx.getImageData(0, 0, 512, 1).data.buffer);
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

function clamp(value: number, min = 0, max = 1) {
  return Math.max(min, Math.min(max, value));
}

// Two banks of grey behind tapering strokes from opposite edges. The same
// composition runs top to bottom in a tall chat, keeping the middle clear.
function wash(u: number, y: number) {
  const x = u * 2.1;
  const tilt = y + 0.29 * x;
  const mist = grain(x * 3.9, tilt * 6.4);
  const flurry = grain(x * 7.6 + 8, y * 13);
  const streak = grain(x * 7.5, tilt * 45 + flurry * 2.1);
  const left = x + 0.077 * mist + 0.046 * flurry + 0.04 * streak;
  const right = 2.1 - left;
  const height = y + 0.089 * mist + 0.062 * flurry + 0.025 * streak;
  const light = Math.max(
    1.1 - Math.hypot((left - 1.71) / 0.59, (height - 0.46 + 0.33 * (left - 1.71)) / 0.45),
    0.94 - Math.hypot((left - 0.31) / 0.51, (height - 0.63 + 0.36 * (left - 0.31)) / 0.35),
    0.72 - Math.hypot((left - 1.47) / 0.93, (height - 0.58 + 0.47 * (left - 1.47)) / 0.27),
  );
  const sky =
    light + 0.46 * mist + 0.29 * flurry + 0.17 * streak + 0.28 * noise(x * 2, tilt * 7 + 21);

  const bristles = grain(x * 12, tilt * 118 + 0.52 * flurry);
  const v = y + 0.042 * flurry + 0.03 * mist - 0.012 * bristles;
  const stroke = (distance: number, origin: number, length: number, slope: number, width: number) =>
    1 - distance / length - Math.abs(v - origin - slope * distance) / width;
  const brush = Math.max(
    stroke(right, 0.345, 0.59, 0.37, 0.178),
    stroke(right, 0.391, 0.51, -0.55, 0.093),
    stroke(right, 0.414, 0.655, 0.53, 0.077),
    stroke(right, 0.248, 0.711, 0.227, 0.058),
    stroke(left, 0.672, 0.538, -0.538, 0.137),
    stroke(left, 0.767, 0.68, -0.21, 0.128),
    stroke(left, 0.957, 0.53, -0.89, 0.094),
  );
  const shadow = clamp(0.175 + 2.25 * brush + 0.47 * flurry + 0.51 * bristles + 0.35 * mist);
  return Math.max(-0.35, sky * 0.81 + 0.14 * clamp(1 + sky * 3)) - 1.22 * shadow;
}

// Cluster short scratches and occasional runs of ink rather than adding
// uniform speckle. Mid-grey leaves the wash untouched.
function scuffs(width: number, height: number) {
  const ctx = new OffscreenCanvas(width, height).getContext("2d")!;
  ctx.fillStyle = "#808080";
  ctx.fillRect(0, 0, width, height);
  ctx.lineCap = "round";
  let mark = 0;
  const random = () => texture[mark++ % texture.length]! + 0.5;
  const spread = () => random() + random() + random() - 1.5;
  const clusters = Math.round((width * height) / 3700);
  for (let i = 0; i < clusters; i++) {
    const cx = random() * width;
    const cy = random() * height;
    const slope = -0.32 + spread() * 0.15;
    const drip = i % 5 === 0;
    ctx.strokeStyle = drip || i % 3 !== 0 ? "black" : "white";
    for (let j = 0; j < 58; j++) {
      const x = cx + spread() * 58;
      const y = cy + spread() * 24 + slope * (x - cx);
      const length = drip ? random() ** 27 * 43 : 1 + random() ** 9 * 100;
      ctx.globalAlpha = drip ? 1 : random() * 0.69 + 0.19;
      ctx.lineWidth = 0.33 + random() ** 6 * (drip ? 5.16 : 2.32);
      ctx.beginPath();
      ctx.moveTo(x, y);
      if (drip) ctx.lineTo(x + length * spread() * 0.15, y + length);
      else ctx.lineTo(x + length, y + length * slope);
      ctx.stroke();
    }
  }
  return ctx.getImageData(0, 0, width, height).data;
}

export function inkWash(width: number, height: number) {
  const stride = Math.ceil(width / 2) + 1;
  const coarse = new Float32Array(stride * (Math.ceil(height / 2) + 1));
  for (let i = 0; i < coarse.length; i++) {
    const x = ((i % stride) * 2) / width;
    const y = (Math.floor(i / stride) * 2) / height;
    coarse[i] = width > height ? wash(x, y) : wash(y, 1 - x);
  }

  // The paper stays put while pigment moves across it. Cache where each
  // fibre picks up ink so even a moving edge breaks into dry streaks.
  const marks = scuffs(width, height);
  const pigment = new Float32Array(width * height);
  const paper = new Float32Array(pigment.length);
  const pickup = new Int32Array(pigment.length);
  for (let i = 0; i < pigment.length; i++) {
    const x = i % width;
    const y = Math.floor(i / width);
    const tilt = y + 0.31 * x;
    const fibre = noise(x * 0.029, tilt * 0.43) + 0.44 * noise(x * 0.117, tilt * 0.8);
    const grit = noise(x * 0.234, y * 0.24) + 0.69 * texture[i % texture.length]!;
    const rough = noise(x * 0.022, tilt * 0.16);
    const offset = Math.round(1.14 * grit + 1.73 * fibre + 0.54 * noise(x * 0.059, y * 0.09));
    const mark = y * width + clamp(x + offset, 0, width - 1);
    const scuff = marks[mark * 4]! / 128 - 1;
    const scratch = scuff * ((scuff < 0 ? 1.44 : 0.69) + 0.59 * fibre + 0.49 * grit);
    pigment[i] = sample(coarse, stride, x / 2, y / 2) + 0.21 * scratch;
    paper[i] = 0.21 * fibre + 0.19 * grit + 0.13 * rough + 0.88 * scratch;

    const slip = clamp(2.5 * rough + 1.5 * fibre + 0.43 * grit, -1, 1);
    const drift = slip * slip * slip * 10 + 1.6 * offset;
    const px = clamp(x + Math.round(drift), 0, width - 1);
    const py = clamp(y - Math.round(drift * 0.32), 0, height - 1);
    pickup[i] = py * width + px;
  }

  const image = new ImageData(width, height);
  const pixels = new Uint32Array(image.data.buffer);
  function paint(ink: Float32Array) {
    for (let i = 0; i < pixels.length; i++) {
      const light = clamp(ink[pickup[i]!]! + paper[i]!);
      pixels[i] = palette[Math.floor(511 * light)]!;
    }
    return image;
  }
  return { pigment, paint };
}
