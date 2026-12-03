import { useLayoutEffect, useState } from "preact/hooks";
import type { TranscriptSync } from "./TranscriptSync.ts";

export function useProjectedTranscript(sync: TranscriptSync | undefined, session: string) {
  const [, invalidate] = useState(0);
  useLayoutEffect(() => {
    if (!sync) return;
    const change = () => invalidate((version) => version + 1);
    const unsubscribe = sync.listen(session, change);
    // The owner can register a watch before this panel's subscription is attached.
    change();
    return unsubscribe;
  }, [sync, session]);
  return sync?.read(session);
}
