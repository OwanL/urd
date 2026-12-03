import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import {
  markTranscript,
  markTranscriptPaint,
} from "../sessions/transcript/ProjectedTranscriptTiming.ts";

// Navigation owns selection intent. The projected panel owns when that intent can be revealed.
export function useProjectedTranscriptHandoff(
  sync: TranscriptSync | undefined,
  selected: string | null,
  open: readonly string[],
  stream: string | null,
  paused: boolean,
  registered?: ReadonlySet<string> | null,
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
      sync.select(session, watchStream(session, stream, registered), visible, paused);
    },
    [sync, stream, visible, paused, registered],
  );
  useLayoutEffect(() => {
    sync?.select(selected, watchStream(selected, stream, registered), visible, paused);
  }, [sync, selected, stream, visible, paused, registered]);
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

function watchStream(
  session: string | null,
  stream: string | null,
  registered?: ReadonlySet<string> | null,
) {
  return registered === undefined || (session && registered?.has(session)) ? stream : null;
}
