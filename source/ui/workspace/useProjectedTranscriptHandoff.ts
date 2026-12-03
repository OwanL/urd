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
) {
  const [applied, setApplied] = useState<string | null>(null);
  const wanted = useRef(selected);
  wanted.current = selected;
  useLayoutEffect(() => {
    sync?.select(selected, stream);
  }, [sync, selected, stream]);
  useLayoutEffect(() => () => sync?.select(null, null), [sync]);

  const visible =
    !sync || !selected ? selected : applied && open.includes(applied) ? applied : null;
  const staging = sync && selected !== visible ? selected : null;
  useLayoutEffect(() => {
    if (!sync || !visible) return;
    markTranscript("reveal");
    markTranscriptPaint();
  }, [sync, visible]);
  const [failure, setFailure] = useState<{ session: string; message: string } | null>(null);
  useLayoutEffect(() => {
    if (!sync || !staging) {
      setFailure(null);
      return;
    }
    const check = () => {
      const message = sync.read(staging).error;
      setFailure((prior) =>
        message === null
          ? null
          : prior?.session === staging && prior.message === message
            ? prior
            : { session: staging, message },
      );
    };
    const stop = sync.listen(staging, check);
    check();
    return stop;
  }, [sync, staging]);
  const reveal = useCallback((session: string) => {
    if (wanted.current === session) setApplied(session);
  }, []);
  // New chat must not bring back a prior composer when another chat is opened.
  useLayoutEffect(() => {
    if (!selected && applied) setApplied(null);
  }, [selected, applied]);
  return { visible, staging, reveal, error: failure?.session === staging ? failure.message : null };
}
