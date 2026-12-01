export type PopoverPlacement = "above" | "above-end" | "below" | "center" | "diagonal" | "beside";

interface AnchorBounds {
  left: number;
  right?: number;
  top: number;
  bottom: number;
}

interface PopoverPosition {
  placement: "above" | "below" | "center" | "left" | "right" | "overlap";
  left: number;
  top: number;
  maxWidth: number;
  maxHeight: number;
  anchorX?: number;
  diagonalSide?: "left" | "right";
}

// Keep geometry independent of the DOM so clipped anchors and small viewports stay testable.
export function placePopover(
  anchor: AnchorBounds,
  size: { width: number; height: number },
  viewport: { width: number; height: number },
  preferred: PopoverPlacement = "below",
): PopoverPosition {
  const margin = 8;
  const gap = 6;
  const maxWidth = Math.max(0, viewport.width - margin * 2);
  const viewportHeight = Math.max(0, viewport.height - margin * 2);
  const width = Math.min(size.width, maxWidth);
  if (preferred === "beside") {
    const right = (anchor.right ?? anchor.left) + 8;
    const left = anchor.left - width - 8;
    const fitsRight = right + width <= viewport.width - margin;
    const fitsLeft = left >= margin;
    const alongside = fitsRight || fitsLeft;
    const height = Math.min(size.height, viewportHeight);
    return {
      placement: alongside ? (fitsRight ? "right" : "left") : "overlap",
      left: Math.max(
        Math.min(margin, viewport.width / 2),
        Math.min(
          fitsRight ? right : fitsLeft ? left : anchor.left,
          viewport.width - margin - width,
        ),
      ),
      top: Math.max(
        Math.min(margin, viewport.height / 2),
        Math.min(anchor.top, viewport.height - margin - height),
      ),
      maxWidth,
      maxHeight: viewportHeight,
    };
  }
  if (preferred === "center")
    return {
      placement: preferred,
      left: Math.max(0, (viewport.width - Math.min(size.width, maxWidth)) / 2),
      top: Math.max(0, (viewport.height - Math.min(size.height, viewportHeight)) / 2),
      maxWidth,
      maxHeight: viewportHeight,
    };
  const above = Math.min(viewportHeight, Math.max(0, anchor.top - gap - margin));
  const below = Math.min(
    viewportHeight,
    Math.max(0, viewport.height - margin - anchor.bottom - gap),
  );
  if (
    preferred === "diagonal" &&
    anchor.right !== undefined &&
    anchor.top <= viewport.height - margin &&
    size.height <= above
  ) {
    const diagonalGap = 18;
    const diagonalAbove = Math.min(viewportHeight, Math.max(0, anchor.top - diagonalGap - margin));
    const right = anchor.right;
    const left = anchor.left - width;
    if (size.height <= diagonalAbove && right >= margin && right + width <= viewport.width - margin)
      return {
        placement: "above" as const,
        diagonalSide: "right" as const,
        left: right,
        top: anchor.top - diagonalGap - size.height,
        maxWidth,
        maxHeight: diagonalAbove,
      };
    if (size.height <= diagonalAbove && left >= margin && left + width <= viewport.width - margin)
      return {
        placement: "above" as const,
        diagonalSide: "left" as const,
        left,
        top: anchor.top - diagonalGap - size.height,
        maxWidth,
        maxHeight: diagonalAbove,
      };
  }
  const space = { above, below };
  const side = preferred === "diagonal" || preferred === "above-end" ? "above" : preferred;
  const opposite = side === "above" ? "below" : "above";
  const placement = size.height > space[side] && space[opposite] > space[side] ? opposite : side;
  const maxHeight = space[placement];
  const height = Math.min(size.height, maxHeight);
  const top = placement === "above" ? anchor.top - gap - height : anchor.bottom + gap;
  const leftEdge = Math.min(margin, viewport.width / 2);
  const topEdge = Math.min(margin, viewport.height / 2);
  const preferredLeft =
    preferred === "above-end" ? (anchor.right ?? anchor.left) - width : anchor.left;
  return {
    placement,
    left: Math.max(leftEdge, Math.min(preferredLeft, viewport.width - margin - width)),
    top: Math.max(topEdge, Math.min(top, viewport.height - margin - height)),
    maxWidth,
    maxHeight,
    ...(preferred === "diagonal"
      ? { anchorX: (anchor.left + (anchor.right ?? anchor.left)) / 2 }
      : {}),
  };
}
