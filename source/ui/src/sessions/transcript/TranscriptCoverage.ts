import {
  maximumViewportBlocks,
  type TranscriptCoverageRequest,
  type TranscriptPosition,
} from "./TranscriptProtocol.ts";

export interface AdjacentCoverage {
  readonly size: TranscriptCoverageRequest;
  readonly direction: "before" | "after";
  readonly preserveMounted: boolean;
}

export interface TranscriptUnderfill {
  readonly placement: TranscriptPosition;
  readonly direction: "before" | "after";
  readonly extraBlocks: number;
  readonly beforeBlocks: number;
}

// A selection anchors the first mounted block. Keep the entire slice and leave
// room beyond it, including a leading margin when extending towards older rows.
export function adjacentCoverage(
  mountedBlocks: number,
  direction: "before" | "after",
  preserveMounted = false,
): AdjacentCoverage | null {
  const margin = 8;
  const leadingLimit = Math.floor(maximumViewportBlocks / 3);
  let beforeBlocks: number;
  let total: number;
  if (preserveMounted) {
    const available = maximumViewportBlocks - mountedBlocks - margin;
    if (available <= (direction === "before" ? margin : 0)) return null;
    beforeBlocks =
      direction === "before"
        ? Math.min(leadingLimit, Math.max(margin, Math.ceil(mountedBlocks / 2)), available)
        : 0;
    total = mountedBlocks + beforeBlocks + margin;
  } else {
    beforeBlocks = Math.min(leadingLimit, Math.max(margin, mountedBlocks));
    total = beforeBlocks * 3;
  }
  return {
    size: { maximumBlocks: Math.max(48, total), beforeBlocks },
    direction,
    preserveMounted,
  };
}

// Leave room for the visible rows and a reversal, but favor the direction of travel.
export function readAheadCoverage(direction: "before" | "after", requested = 0): AdjacentCoverage {
  const maximumBlocks = Math.min(maximumViewportBlocks, Math.max(96, requested));
  const third = Math.floor(maximumBlocks / 3);
  const beforeBlocks = direction === "before" ? 2 * third : third;
  return { size: { maximumBlocks, beforeBlocks }, direction, preserveMounted: false };
}

export function growCoverage(
  windowBlocks: number,
  underfill: TranscriptUnderfill,
  prior?: TranscriptCoverageRequest,
): TranscriptCoverageRequest | null {
  const { placement, direction, extraBlocks } = underfill;
  const requested = prior?.maximumBlocks ?? 0;
  const maximumBlocks = Math.min(
    maximumViewportBlocks,
    Math.max(requested + 8, Math.ceil(requested * 1.5), windowBlocks + extraBlocks),
  );
  const preceding = prior?.beforeBlocks ?? 0;
  const beforeBlocks =
    direction === "before" && !placement.followsLatest
      ? Math.min(maximumBlocks - 1, Math.max(preceding + 4, underfill.beforeBlocks + extraBlocks))
      : preceding;
  if (prior && maximumBlocks <= requested && beforeBlocks <= preceding) return null;
  return { maximumBlocks, beforeBlocks };
}
