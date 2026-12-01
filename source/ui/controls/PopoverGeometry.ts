export type PopoverPlacement = "above" | "below" | "left" | "right" | "center";

interface AnchorBounds {
  left: number;
  right?: number;
  top: number;
  bottom: number;
}

// Keep geometry independent of the DOM so clipped anchors and small viewports stay testable.
export function placePopover(
  anchor: AnchorBounds,
  size: { width: number; height: number },
  viewport: { width: number; height: number },
  preferred: PopoverPlacement = "below",
) {
  const margin = 8;
  const gap = 6;
  const sideGap = 10;
  const maxWidth = Math.max(0, viewport.width - margin * 2);
  const viewportHeight = Math.max(0, viewport.height - margin * 2);
  if (preferred === "center")
    return {
      placement: preferred,
      left: Math.max(0, (viewport.width - Math.min(size.width, maxWidth)) / 2),
      top: Math.max(0, (viewport.height - Math.min(size.height, viewportHeight)) / 2),
      maxWidth,
      maxHeight: viewportHeight,
    };
  const width = Math.min(size.width, maxWidth);
  if (preferred === "right" || preferred === "left") {
    const anchorRight = anchor.right ?? anchor.left;
    const rightSpace = Math.max(0, viewport.width - margin - anchorRight - sideGap);
    const leftSpace = Math.max(0, anchor.left - sideGap - margin);
    const rightFits = width <= rightSpace;
    const leftFits = width <= leftSpace;
    const preferredFits = preferred === "right" ? rightFits : leftFits;
    const oppositeFits = preferred === "right" ? leftFits : rightFits;
    if (preferredFits || oppositeFits) {
      const placement = preferredFits ? preferred : preferred === "right" ? "left" : "right";
      const left = placement === "right" ? anchorRight + sideGap : anchor.left - sideGap - width;
      const top = Math.max(
        Math.min(margin, viewport.height / 2),
        Math.min(anchor.top, viewport.height - margin - size.height),
      );
      return {
        placement,
        left: Math.max(
          Math.min(margin, viewport.width / 2),
          Math.min(left, viewport.width - margin - width),
        ),
        top,
        maxWidth,
        maxHeight: viewportHeight,
      };
    }
  }
  const above = Math.min(viewportHeight, Math.max(0, anchor.top - gap - margin));
  const below = Math.min(
    viewportHeight,
    Math.max(0, viewport.height - margin - anchor.bottom - gap),
  );
  const space = { above, below };
  const verticalPreferred: "above" | "below" =
    preferred === "right" || preferred === "left" ? (above > below ? "above" : "below") : preferred;
  const opposite = verticalPreferred === "above" ? "below" : "above";
  const placement =
    size.height > space[verticalPreferred] && space[opposite] > space[verticalPreferred]
      ? opposite
      : verticalPreferred;
  const maxHeight = space[placement];
  const height = Math.min(size.height, maxHeight);
  const top = placement === "above" ? anchor.top - gap - height : anchor.bottom + gap;
  const leftEdge = Math.min(margin, viewport.width / 2);
  const topEdge = Math.min(margin, viewport.height / 2);
  return {
    placement,
    left: Math.max(leftEdge, Math.min(anchor.left, viewport.width - margin - width)),
    top: Math.max(topEdge, Math.min(top, viewport.height - margin - height)),
    maxWidth,
    maxHeight,
  };
}
