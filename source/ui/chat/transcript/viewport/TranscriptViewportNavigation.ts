import type { TranscriptPositionWindow } from "../../../sessions/transcript/Messages.ts";
import type { TranscriptNavigationState } from "../navigation/TranscriptNavigationStorage.ts";
import {
  transcriptNavigationProfileVersion,
  type TranscriptNavigationStore,
} from "../navigation/useTranscriptNavigation.ts";
import { expandedWork } from "../ExpandedWork.ts";
import { sameEntry } from "./TranscriptRows.ts";
import type { TranscriptViewport } from "./TranscriptViewport.ts";

export function readViewportNavigation(
  model: TranscriptViewport,
  width: number,
): TranscriptNavigationState {
  const { historyRevision, positionVersion, followsLatest, anchor } = model.snapshot();
  return {
    historyRevision,
    positionVersion,
    followsLatest,
    anchor: anchor && {
      entry: anchor.entry,
      sourceCursor: anchor.sourceCursor,
      viewportOffset: anchor.viewportOffset,
    },
    width: width || null,
    profileVersion: transcriptNavigationProfileVersion,
  };
}

export function restoreInitialWindowAnchor(
  model: TranscriptViewport,
  next: TranscriptPositionWindow,
  width: number,
  load: TranscriptNavigationStore["load"],
  restoreAnchor: (anchor: TranscriptNavigationState["anchor"]) => void,
): void {
  const { state: saved, pixelReuse } = load(width).value;
  const work = next.entries.find(
    ({ position }) => next.target && sameEntry(position, next.target),
  )?.work;
  const closedOpener =
    work?.first &&
    work.executionId === saved?.anchor?.entry.executionId &&
    !expandedWork(next.state.sessionId, next.state.historyRevision).includes(work.executionId);
  if (
    !saved ||
    saved.historyRevision !== next.state.historyRevision ||
    saved.followsLatest ||
    !saved.anchor ||
    !next.target ||
    (!closedOpener && !sameEntry(saved.anchor.entry, next.target))
  ) {
    model.jumpToLatest();
    return;
  }
  const hidden =
    closedOpener &&
    (saved.anchor.sourceCursor !== null || !sameEntry(saved.anchor.entry, next.target));
  const viewportOffset = pixelReuse && !hidden ? saved.anchor.viewportOffset : 0;
  if (
    model.jumpToAnchor({
      entry: next.target,
      rank: next.target.rank,
      sourceCursor: hidden ? null : saved.anchor.sourceCursor,
      viewportOffset,
    })
  )
    restoreAnchor(
      !hidden && saved.anchor.sourceCursor ? { ...saved.anchor, viewportOffset } : null,
    );
}
