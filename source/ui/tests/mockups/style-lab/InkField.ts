// On phones the path through the painting runs above and below the overview
// instead of around its left and right edges.
function paintScene(ctx: CanvasRenderingContext2D, image: HTMLImageElement, scale: number) {
  const { width, height } = ctx.canvas;
  ctx.fillStyle = "#050505";
  ctx.fillRect(0, 0, width, height);
  const layout = getComputedStyle(ctx.canvas).getPropertyValue("--ink-layout").trim();
  const side = Math.min(width / 2, height);
  const stacked = layout === "stacked";
  // The lantern sits 38% of a half-panel from the centre. Keep it clear of the text.
  const gap = layout === "wide" ? Math.max(0, 210 * scale - 0.38 * side) : 0;
  if (!stacked && !gap) {
    ctx.drawImage(image, width / 2 - side, height - side, 2 * side, side);
    return;
  }

  // Feather the cut edges when we need to separate the two groups to fit.
  const size = stacked ? Math.min(width, height / 2 - 32 * scale) : side;
  if (size <= 0) return;
  const half = image.naturalWidth / 2;
  for (const right of [false, true]) {
    const x = stacked ? (right ? width - size : 0) : width / 2 + (right ? gap : -gap - size);
    const y = stacked && !right ? 0 : height - size;
    ctx.drawImage(image, right ? half : 0, 0, half, image.naturalHeight, x, y, size, size);
    const fade = ctx.createLinearGradient(right ? x : x + size, 0, x + size / 2, 0);
    fade.addColorStop(0, "#050505");
    fade.addColorStop(0.69, "#05050500");
    ctx.fillStyle = fade;
    ctx.fillRect(x - 1, y, size + 2, size);
  }
}

// Tile two scales of noise along the diagonal of the brushwork. Cache the
// offsets so a frame just slides the texture past the pointer and samples it.
function windField() {
  const noise = Float32Array.from({ length: 32 * 32 }, () => Math.random() - 0.5);
  function sample(x: number, y: number, columns: number, rows: number) {
    const at = (i: number, j: number) => noise[(j & (rows - 1)) * 32 + (i & (columns - 1))]!;
    const i = Math.floor(x);
    const j = Math.floor(y);
    const u = (x - i) ** 2 * (3 - 2 * (x - i));
    const v = (y - j) ** 2 * (3 - 2 * (y - j));
    const a = at(i, j) * (1 - u) + at(i + 1, j) * u;
    const b = at(i, j + 1) * (1 - u) + at(i + 1, j + 1) * u;
    return a + (b - a) * v;
  }
  const slide = new Float32Array(256 * 256);
  const lift = new Float32Array(slide.length);
  for (let y = 0; y < 256; y++) {
    for (let x = 0; x < 256; x++) {
      const wash = sample(x / 64, y / 32, 4, 8);
      const grain = sample(x / 16, y / 8 + wash * 2, 16, 32);
      const stroke = Math.sin((y * Math.PI) / 32 + wash * 6 + grain * 2);
      const i = y * 256 + x;
      slide[i] = 0.09 + wash * 0.17 + grain * 0.14 + stroke * 0.127;
      lift[i] = slide[i]! * 0.29 + wash * 0.16 - grain * 0.06;
    }
  }
  return { slide, lift };
}

let wind: ReturnType<typeof windField> | undefined;

export function drawInk(ctx: CanvasRenderingContext2D, scale: number, image: HTMLImageElement) {
  paintScene(ctx, image, scale);
  const { width, height } = ctx.canvas;
  const { slide, lift } = (wind ??= windField());
  const reach = Math.ceil(Math.min(206 * scale, width * 0.4, height * 0.46));
  const radius = Math.ceil(reach * 0.72);
  const original = ctx.getImageData(0, 0, width, height);
  const patch = ctx.createImageData(2 * reach, 2 * radius);
  const source = original.data;
  const pixels = patch.data;
  let left = 0;
  let top = 0;

  // Sample the untouched painting, not the previous frame. Reuse one small
  // patch and put the original pixels back exactly when the ink settles.
  return (x: number, y: number, pressure: number, time: number) => {
    ctx.putImageData(original, 0, 0, left, top, patch.width, patch.height);
    if (!pressure) return;
    left = Math.round(x * scale) - reach;
    top = Math.round(y * scale) - radius;
    const drift = time * 0.05;
    for (let row = 0; row < patch.height; row++) {
      const py = row + top;
      if (py < 0 || py >= height) continue;
      const dy = (row - radius) / radius;
      for (let col = 0; col < patch.width; col++) {
        const px = col + left;
        if (px < 0 || px >= width) continue;
        const dx = (col - reach) / reach;
        const weight = Math.max(0, 1 - dx * dx - dy * dy);
        const pull = pressure * weight * weight * reach;
        const u = px / scale - drift;
        const v = (py + px * 0.29) / scale;
        const band = (Math.floor(v) & 255) * 256;
        const i = band + (Math.floor(u) & 255);
        const j = band + ((Math.floor(u) + 1) & 255);
        const t = u - Math.floor(u);
        const shift = pull * (slide[i]! + t * (slide[j]! - slide[i]!));
        const rise = pull * (lift[i]! + t * (lift[j]! - lift[i]!));
        const sx = Math.max(0, Math.min(width - 1, px - shift));
        const sy = Math.max(0, Math.min(height - 1, py + rise));

        // Interpolate between pixels so fine strokes don't jump as they settle.
        const from = (Math.floor(sy) * width + Math.floor(sx)) * 4;
        const to = (row * patch.width + col) * 4;
        const light = 1 + Math.abs(shift) / reach;
        const right = sx < width - 1 ? from + 4 : from;
        const below = sy < height - 1 ? width * 4 : 0;
        const fx = sx - Math.floor(sx);
        const fy = sy - Math.floor(sy);
        for (let channel = 0; channel < 3; channel++) {
          const a = from + channel;
          const b = right + channel;
          const upper = source[a]! * (1 - fx) + source[b]! * fx;
          const lower = source[a + below]! * (1 - fx) + source[b + below]! * fx;
          pixels[to + channel] = (upper + (lower - upper) * fy) * light;
        }
        pixels[to + 3] = 255;
      }
    }
    ctx.putImageData(patch, left, top);
  };
}
