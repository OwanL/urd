import { useId, useLayoutEffect, useRef } from "preact/hooks";

// Cubic control points as a fraction of the radius, matching base.css.
const cornerHandle = CSS.supports("corner-shape", "squircle") ? 11 / 12 : 0.5523;

// The launcher sits 9px in from the right edge. Snap both stems and its top
// to the same pixel grid as the straight runs of the composer.
function launcherCorner(width: number, scale: number) {
  const snap = (n: number) => Math.round(n * scale) / scale;
  const left = width - snap(38);
  const right = width - snap(9);
  const top = -snap(24);
  const r = snap(6.5);
  return `H${left - 8.5} c4.7 0 8.5 -3.8 8.5 -8.5
    V${top + r} a${r} ${r} 0 0 1 ${r} ${-r}
    H${right - r} a${r} ${r} 0 0 1 ${r} ${r}
    V-7 C${right} -3 ${width - 8.2} -1.5 ${width - 5.3} 0
    C${width - 1.9} 1.8 ${width} 4.5 ${width} 9`;
}

function contour(width: number, height: number, radius: number, launcher: boolean, scale: number) {
  const r = Math.min(radius, width / 2, height / 2);
  const k = r * cornerHandle;
  const corner =
    launcher && width > r + 47
      ? launcherCorner(width, scale)
      : `H${width - r} c${k} 0 ${r} ${r - k} ${r} ${r}`;
  return `M0 ${r} c0 ${-k} ${r - k} ${-r} ${r} ${-r} ${corner}
    V${height - r} c0 ${k} ${k - r} ${r} ${-r} ${r}
    H${r} c${-k} 0 ${-r} ${k - r} ${-r} ${-r} Z`;
}

export function ComposerEdge({ launcher = false }: { launcher?: boolean }) {
  const id = useId();
  const path = useRef<SVGPathElement>(null);
  useLayoutEffect(() => {
    const edge = path.current!;
    const svg = edge.ownerSVGElement!;
    const composer = svg.parentElement!;
    const observer = new ResizeObserver(([entry]) => {
      if (!entry) return;
      // SVG coordinates are local, before transforms. Use the browser's snapped
      // box when available, unless the device scale is being emulated separately.
      const scale = devicePixelRatio * (svg.currentCSSZoom ?? 1);
      const pixels = entry.devicePixelContentBoxSize?.[0];
      const { width, height } = entry.contentRect;
      if (!width || !height) return;
      const snapped = pixels && Math.abs(pixels.inlineSize - width * scale) <= 1;
      const style = getComputedStyle(composer);
      const stroke = parseFloat(style.borderTopWidth);
      const d = contour(
        (snapped ? pixels.inlineSize / scale : width) + stroke,
        (snapped ? pixels.blockSize / scale : height) + stroke,
        parseFloat(style.borderTopLeftRadius),
        launcher,
        scale,
      );
      // The SVG starts inside the transparent CSS border; center the stroke on it.
      svg.style.strokeWidth = `${stroke}px`;
      edge.setAttribute("transform", `translate(${-stroke / 2} ${-stroke / 2})`);
      edge.setAttribute("d", d);
    });
    const physical = "devicePixelContentBoxSize" in ResizeObserverEntry.prototype;
    observer.observe(svg, { box: physical ? "device-pixel-content-box" : "content-box" });
    return () => observer.disconnect();
  }, [launcher]);

  return (
    <svg class="composer-edge" aria-hidden="true" focusable="false">
      <path ref={path} id={id} />
      {/* Lift partially covered pixels on curves without widening the straight edges. */}
      <use href={`#${id}`} fill="none" stroke-opacity="0.85" />
    </svg>
  );
}
