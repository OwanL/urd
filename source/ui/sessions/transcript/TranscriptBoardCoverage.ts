import type { ProjectedTranscriptLayout } from "./ProjectedTranscriptFrames.ts";
import type {
  ProjectedTranscriptCursor,
  ProjectedTranscriptPosition,
  ProjectedTranscriptTarget,
} from "./ProjectedTranscriptProtocol.ts";

export function sameEpoch(
  left: ProjectedTranscriptCursor,
  right: ProjectedTranscriptCursor,
): boolean {
  return left.epoch === right.epoch && left.historyRevision === right.historyRevision;
}

export function samePosition(
  left: ProjectedTranscriptPosition,
  right: ProjectedTranscriptPosition,
): boolean {
  if (left.followsLatest !== right.followsLatest || left.viewportOffset !== right.viewportOffset)
    return false;
  if (!left.target || !right.target) return left.target === right.target;
  return (
    left.target.utf8Offset === right.target.utf8Offset &&
    left.target.before === right.target.before &&
    left.target.entry.entryId === right.target.entry.entryId &&
    left.target.entry.historyRevision === right.target.entry.historyRevision
  );
}

export function coversTarget(
  request: ProjectedTranscriptTarget,
  target: ProjectedTranscriptTarget,
  window: ProjectedTranscriptLayout,
): boolean {
  if (!sameTarget(request, target)) return false;
  if (request.kind === "tail") return !window.hasAfter;
  const resolved = window.anchor;
  if (!resolved) return request.kind === "fraction" && window.state.entryCount === 0;
  const row = window.rows.find(({ entry }) => entry.entry.entryId === resolved.entry.entryId);
  return Boolean(
    row &&
    window.blocks.some(
      (block) =>
        block.entryOrder === row.entryOrder &&
        (block.kind !== "markdown" ||
          (block.markdown &&
            block.markdown.source.start <= resolved.utf8Offset &&
            resolved.utf8Offset <= block.markdown.source.end)),
    ),
  );
}

export function sameTarget(
  left: ProjectedTranscriptTarget,
  right: ProjectedTranscriptTarget,
): boolean {
  if (left.kind === "tail") return right.kind === "tail";
  if (left.kind === "fraction")
    return right.kind === "fraction" && left.fraction === right.fraction;
  if (left.kind === "anchor")
    return (
      right.kind === "anchor" &&
      left.utf8Offset === right.utf8Offset &&
      Boolean(left.before) === Boolean(right.before) &&
      left.entry.entryId === right.entry.entryId &&
      left.entry.executionId === right.entry.executionId &&
      left.entry.historyRevision === right.entry.historyRevision
    );
  return (
    (right.kind === "before" || right.kind === "after") &&
    left.kind === right.kind &&
    left.cursor === right.cursor
  );
}
