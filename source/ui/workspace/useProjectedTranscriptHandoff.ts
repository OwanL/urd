import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { ProjectedTranscriptSync } from "../sessions/transcript/ProjectedTranscriptSync.ts";
import {
  markTranscript,
  markTranscriptPaint,
} from "../sessions/transcript/ProjectedTranscriptTiming.ts";

// Navigation owns selection intent. The projected panel owns when that intent can be revealed.
export function useProjectedTranscriptHandoff(
  sync: ProjectedTranscriptSync | undefined,
  selected: string | null,
  open: readonly string[],
  stream: string | null,
  paused: boolean,
) {
  const [applied, setApplied] = useState<string | null>(null);
  const wanted = useRef(selected);
  wanted.current = selected;
  const visible =
    !sync || !selected ? selected : applied && open.includes(applied) ? applied : null;
  const staging = sync && selected !== visible ? selected : null;
  const begin = useCallback(
    (session: string) => {
      if (!sync || wanted.current === session) return;
      // Start the watch against the still-visible pane before mounting the destination.
      // Keep the layout effect for restore, other navigation and stream changes.
      wanted.current = session;
      sync.select(session, stream, visible, paused);
    },
    [sync, stream, visible, paused],
  );
  useLayoutEffect(() => {
    sync?.select(selected, stream, visible, paused);
  }, [sync, selected, stream, visible, paused]);
  useLayoutEffect(() => () => sync?.select(null, null), [sync]);
  useLayoutEffect(() => {
    if (!sync || !visible) return;
    markTranscript("reveal");
    markTranscriptPaint();
  }, [sync, visible]);
  const reveal = useCallback((session: string) => {
    if (wanted.current === session) setApplied(session);
  }, []);
  // New chat must not bring back a prior composer when another chat is opened.
  useLayoutEffect(() => {
    if (!selected && applied) setApplied(null);
  }, [selected, applied]);
  return {
    visible,
    staging,
    begin,
    reveal,
  };
}
