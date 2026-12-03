import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../chat/subagents/SubagentNavigation.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { markTranscript, markTranscriptPaint } from "../sessions/transcript/TranscriptTiming.ts";

export interface Conversation {
  readonly rootId: string;
  readonly path: readonly SubagentLink[];
}

export function conversationId(conversation: Conversation | null): string | null {
  return conversation?.path.at(-1)?.id ?? conversation?.rootId ?? null;
}

// Navigation owns selection intent. The transcript pane owns when it can be revealed.
export function useTranscriptHandoff(
  sync: TranscriptSync | undefined,
  selected: Conversation | null,
  open: readonly string[],
  stream: string | null,
  paused: boolean,
  registered: ReadonlySet<string> | null,
) {
  const [applied, setApplied] = useState<Conversation | null>(null);
  const wanted = useRef(selected);
  wanted.current = selected;
  const visible =
    !sync || !selected ? selected : applied && open.includes(applied.rootId) ? applied : null;
  const visibleId = conversationId(visible);
  const staging = sync && conversationId(selected) !== visibleId ? selected : null;
  const watch = useCallback(
    (conversation: Conversation | null) => {
      const root = conversation?.rootId;
      sync?.select(
        conversationId(conversation),
        root && registered?.has(root) ? stream : null,
        visibleId,
        paused,
        conversation?.path.length ? root : undefined,
        visible?.path.length ? visible.rootId : undefined,
      );
    },
    [sync, stream, registered, visibleId, paused, visible],
  );
  const begin = useCallback(
    (conversation: Conversation) => {
      if (!sync || conversationId(wanted.current) === conversationId(conversation)) return;
      // Start against the still-visible pane, before the destination mounts.
      wanted.current = conversation;
      watch(conversation);
    },
    [sync, watch],
  );
  useLayoutEffect(() => watch(selected), [watch, selected]);
  useLayoutEffect(() => () => sync?.select(null, null), [sync]);
  useLayoutEffect(() => {
    if (!sync || !visibleId) return;
    markTranscript("reveal");
    markTranscriptPaint();
  }, [sync, visibleId]);
  const reveal = useCallback((session: string) => {
    if (conversationId(wanted.current) === session) setApplied(wanted.current);
  }, []);
  // New chat must not bring back a prior composer when another chat is opened.
  useLayoutEffect(() => {
    if (!selected && applied) setApplied(null);
  }, [selected, applied]);
  return { visible, staging, begin, reveal };
}
