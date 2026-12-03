import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { TranscriptSync } from "./TranscriptSync.ts";

export function useProjectedTranscript(sync: TranscriptSync | undefined, session: string) {
  const [, invalidate] = useState(0);
  const view = sync?.read(session);
  const rendered = useRef(view);
  rendered.current = view;
  useLayoutEffect(() => {
    if (!sync) return;
    const change = () => invalidate((version) => version + 1);
    const unsubscribe = sync.listen(session, change);
    // Catch a publication between render and subscription without rerendering
    // every newly mounted panel against the snapshot it already read.
    if (rendered.current !== sync.read(session)) change();
    return unsubscribe;
  }, [sync, session]);
  return view;
}
