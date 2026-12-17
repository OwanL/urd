import type { ComponentProps } from "preact";
import { useSyncExternalStore } from "preact/compat";
import { useLayoutEffect, useState } from "preact/hooks";
import type { PersistedWorkspace } from "./usePersistedWorkspace.ts";
import { Chat } from "../chat/Chat.tsx";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";

function hasWindow(sync: TranscriptSync, session: string): boolean {
  const view = sync.read(session);
  return Boolean(view.staging?.window ?? view.ready?.window);
}

export function WorkspaceChatPane({
  waitForWindow,
  workspace,
  ...props
}: Omit<ComponentProps<typeof Chat>, "chat"> & {
  waitForWindow: boolean;
  workspace: Pick<PersistedWorkspace, "subscribeDrafts" | "access">;
}) {
  const { sync, sessionId } = props;
  const chat = useSyncExternalStore(
    workspace.subscribeDrafts,
    () => workspace.access.read().chats[sessionId],
  );
  const [started, setStarted] = useState(() => !waitForWindow || hasWindow(sync, sessionId));
  useLayoutEffect(() => {
    if (started) return;
    const start = () => {
      if (!waitForWindow || hasWindow(sync, sessionId)) setStarted(true);
    };
    const unsubscribe = sync.listen(sessionId, start);
    start();
    return unsubscribe;
  }, [sessionId, started, sync, waitForWindow]);
  // The old pane still owns the transcript and composer; don't build a second
  // composer against an empty snapshot while the replacement is on the wire.
  return chat && (started || !waitForWindow) ? <Chat {...props} chat={chat} /> : null;
}
