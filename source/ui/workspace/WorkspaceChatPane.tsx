import type { ComponentProps } from "preact";
import { useLayoutEffect, useState } from "preact/hooks";
import { Chat } from "../chat/Chat.tsx";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";

function hasWindow(sync: TranscriptSync, session: string): boolean {
  const view = sync.read(session);
  return Boolean(view.staging?.window ?? view.ready?.window);
}

export function WorkspaceChatPane({
  waitForWindow,
  ...props
}: ComponentProps<typeof Chat> & { waitForWindow: boolean }) {
  const { transcriptViewport, sessionId } = props;
  const sync = transcriptViewport?.sync;
  const [started, setStarted] = useState(
    () => !waitForWindow || !sync || hasWindow(sync, sessionId),
  );
  useLayoutEffect(() => {
    if (started || !sync) return;
    const start = () => {
      if (!waitForWindow || hasWindow(sync, sessionId)) setStarted(true);
    };
    const unsubscribe = sync.listen(sessionId, start);
    start();
    return unsubscribe;
  }, [sessionId, started, sync, waitForWindow]);
  // The old pane still owns the transcript and composer; don't build a second
  // composer against an empty snapshot while the replacement is on the wire.
  return started || !waitForWindow ? <Chat {...props} /> : null;
}
