const spacing = 14;
const reach = 156;

export function drawDots(ctx: CanvasRenderingContext2D, scale: number) {
  ctx.scale(scale, scale);
  let x = 0;
  let y = 0;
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

  paint(0, 0, ctx.canvas.clientWidth, ctx.canvas.clientHeight);
  return (nextX: number, nextY: number, lift: number) => {
    const previousX = pressure ? x : nextX;
    const previousY = pressure ? y : nextY;
    x = nextX;
    y = nextY;
    pressure = lift;
    const pad = reach + 3;
    paint(
      Math.floor(Math.min(x, previousX) - pad),
      Math.floor(Math.min(y, previousY) - pad),
      Math.ceil(Math.max(x, previousX) + pad),
      Math.ceil(Math.max(y, previousY) + pad),
    );
  };
}
