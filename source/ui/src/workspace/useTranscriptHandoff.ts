import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../sessions/SubagentCall.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { markTranscript, markTranscriptPaint } from "../sessions/transcript/TranscriptTiming.ts";

export interface Conversation {
  readonly rootId: string;
  readonly path: readonly SubagentLink[];
}

export function conversationId(conversation: Conversation | null): string | null {
  return conversation?.path.at(-1)?.id ?? conversation?.rootId ?? null;
}

// Tab selection is immediate. Inspections and draft promotions wait for a measured pane.
export function useTranscriptHandoff(
  sync: TranscriptSync,
  selected: Conversation | null,
  open: readonly string[],
  stream: string | null,
  paused: boolean,
  registered: ReadonlySet<string> | null,
) {
  const [applied, setApplied] = useState<Conversation | null>(null);
  const wanted = useRef(selected);
  wanted.current = selected;
  const visible = selected && applied && open.includes(applied.rootId) ? applied : null;
  const visibleId = conversationId(visible);
  const staging = conversationId(selected) !== visibleId ? selected : null;
  const watch = useCallback(
    (conversation: Conversation | null) => {
      const root = conversation?.rootId;
      sync.select({
        session: conversationId(conversation),
        stream,
        displayed: visibleId,
        paused,
        root: conversation?.path.length ? root : undefined,
        displayedRoot: visible?.path.length ? visible.rootId : undefined,
        registered: root !== undefined && registered?.has(root) === true,
      });
    },
    [sync, stream, registered, visibleId, paused, visible],
  );
  const begin = useCallback(
    (conversation: Conversation, source?: "breadcrumb") => {
      const id = conversationId(conversation)!;
      if (conversationId(wanted.current) !== id) {
        // Start against the still-visible pane, before the destination mounts.
        wanted.current = conversation;
        watch(conversation);
      } else if (id !== visibleId && sync.read(id).error) {
        sync.retry(id);
      }
      // Switch the composer with the tab. Cached rows can display while the watch refreshes.
      if (id !== visibleId && !conversation.path.length && source !== "breadcrumb")
        setApplied(conversation);
    },
    [sync, visibleId, watch],
  );
  useLayoutEffect(() => watch(selected), [watch, selected]);
  useLayoutEffect(() => () => sync.select({ session: null, stream: null }), [sync]);
  useLayoutEffect(() => {
    if (!visibleId) return;
    markTranscript("reveal");
    markTranscriptPaint();
  }, [visibleId]);
  const reveal = useCallback((session: string) => {
    if (conversationId(wanted.current) === session) setApplied(wanted.current);
  }, []);
  // New chat must not bring back a prior composer when another chat is opened.
  useLayoutEffect(() => {
    if (!selected && applied) setApplied(null);
  }, [selected, applied]);
  return { visible, staging, begin, reveal };
}
