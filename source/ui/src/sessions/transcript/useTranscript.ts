import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { TranscriptSync } from "./TranscriptSync.ts";

// Navigation controls only need to stop showing progress on failure, not on every frame.
export function useTranscriptFailed(sync?: TranscriptSync, session?: string | null) {
  const [, invalidate] = useState(0);
  const failed = !!(sync && session && sync.read(session).error);
  useLayoutEffect(() => {
    if (!sync || !session) return;
    let previous = failed;
    const update = () => {
      const next = !!sync.read(session).error;
      if (next === previous) return;
      previous = next;
      invalidate((version) => version + 1);
    };
    const unsubscribe = sync.listen(session, update);
    update();
    return unsubscribe;
  }, [sync, session, failed]);
  return failed;
}

export function useTranscript(
  sync: TranscriptSync,
  session: string,
): ReturnType<TranscriptSync["read"]>;
export function useTranscript(
  sync: TranscriptSync,
  session: string | null,
): ReturnType<TranscriptSync["read"]> | undefined;
export function useTranscript(sync: TranscriptSync, session: string | null) {
  const [, invalidate] = useState(0);
  const view = session === null ? undefined : sync.read(session);
  const rendered = useRef(view);
  rendered.current = view;
  useLayoutEffect(() => {
    if (session === null) return;
    const change = () => invalidate((version) => version + 1);
    const unsubscribe = sync.listen(session, change);
    // Catch a publication between render and subscription without rerendering
    // every newly mounted panel against the snapshot it already read.
    if (rendered.current !== sync.read(session)) change();
    return unsubscribe;
  }, [sync, session]);
  return view;
}
