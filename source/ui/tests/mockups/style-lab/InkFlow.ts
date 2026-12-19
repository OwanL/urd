// Water moves on a coarse grid. Carrying the pigment separately at canvas
// resolution keeps even very thin strands visible as the current folds them.
export const cell = 6;

export function sample(field: Float32Array, stride: number, x: number, y: number) {
  const col = Math.floor(x);
  const row = Math.floor(y);
  const i = row * stride + col;
  const fx = x - col;
  const fy = y - row;
  const top = field[i]! * (1 - fx) + field[i + 1]! * fx;
  const bottom = field[i + stride]! * (1 - fx) + field[i + stride + 1]! * fx;
  return top * (1 - fy) + bottom * fy;
}

export function inkFlow(width: number, height: number) {
  const columns = Math.ceil(width / cell) + 2;
  const rows = Math.ceil(height / cell) + 2;
  const grid = () => new Float32Array(columns * rows);
  const u = grid();
  const v = grid();
  const nextU = grid();
  const nextV = grid();
  const divergence = grid();
  const curl = grid();
  const pressure = grid();

  // Leave a still border around the field for neighbour samples.
  function sweep(visit: (i: number, x: number, y: number) => void) {
    for (let y = 1; y < rows - 1; y++) {
      for (let x = 1; x < columns - 1; x++) visit(y * columns + x, x, y);
    }
  }

  function advance(dt: number) {
    sweep((i, x, y) => {
      const sx = Math.max(0, Math.min(columns - 1.01, x - (u[i]! * dt) / cell));
      const sy = Math.max(0, Math.min(rows - 1.01, y - (v[i]! * dt) / cell));
      nextU[i] = sample(u, columns, sx, sy);
      nextV[i] = sample(v, columns, sx, sy);
    });

    // Correct for compression so a stroke pushes the wash aside instead of
    // swallowing it. Feed some rotation back into small, dissipating eddies.
    const n = columns;
    sweep((i) => {
      divergence[i] = (nextU[i + 1]! - nextU[i - 1]! + nextV[i + n]! - nextV[i - n]!) / 2;
      curl[i] = (nextV[i + 1]! - nextV[i - 1]! - nextU[i + n]! + nextU[i - n]!) / 2;
    });
    for (let pass = 0; pass < 8; pass++) {
      sweep((i) => {
        const horizontal = pressure[i - 1]! + pressure[i + 1]!;
        const vertical = pressure[i - n]! + pressure[i + n]!;
        pressure[i] = (horizontal + vertical - divergence[i]!) / 4;
      });
    }
    const drag = 0.972 ** dt;
    sweep((i) => {
      const dx = Math.abs(curl[i + 1]!) - Math.abs(curl[i - 1]!);
      const dy = Math.abs(curl[i + n]!) - Math.abs(curl[i - n]!);
      const spin = (0.22 * dt * curl[i]!) / (Math.sqrt(dx * dx + dy * dy) + 0.03);
      u[i] = (nextU[i]! - (pressure[i + 1]! - pressure[i - 1]!) / 2 + spin * dy) * drag;
      v[i] = (nextV[i]! - (pressure[i + n]! - pressure[i - n]!) / 2 - spin * dx) * drag;
    });
  }

  function reset() {
    u.fill(0);
    v.fill(0);
    pressure.fill(0);
  }

  function carry(from: Float32Array, to: Float32Array, dt: number) {
    // Interpolate the current once per grid edge, then walk the scanline
    // between those edges without resampling both velocity grids per pixel.
    for (let y = 0; y < height; y++) {
      let i = (Math.floor(y / cell) + 1) * columns + 1;
      const t = (y % cell) / cell;
      let leftU = u[i]! * (1 - t) + u[i + columns]! * t;
      let leftV = v[i]! * (1 - t) + v[i + columns]! * t;
      for (let x = 0; x < width; x += cell) {
        i++;
        const rightU = u[i]! * (1 - t) + u[i + columns]! * t;
        const rightV = v[i]! * (1 - t) + v[i + columns]! * t;
        const dx = 1 - (dt * (rightU - leftU)) / cell;
        const dy = (-dt * (rightV - leftV)) / cell;
        let sx = x - dt * leftU;
        let sy = y - dt * leftV;
        const stop = Math.min(x + cell, width);
        for (let col = x; col < stop; col++) {
          to[y * width + col] = sample(
            from,
            width,
            Math.max(0, Math.min(width - 1.01, sx)),
            Math.max(0, Math.min(height - 1.01, sy)),
          );
          sx += dx;
          sy += dy;
        }
        leftU = rightU;
        leftV = rightV;
      }
    }
  }

  return { columns, rows, u, v, sweep, advance, carry, reset };
}
