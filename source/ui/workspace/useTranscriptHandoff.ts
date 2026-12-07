import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../chat/subagents/SubagentNavigation.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { markTranscript, markTranscriptPaint } from "../sessions/transcript/TranscriptTiming.ts";
import { useTranscriptCrossfade } from "./useTranscriptCrossfade.ts";

export interface Conversation {
  readonly rootId: string;
  readonly path: readonly SubagentLink[];
}

export function conversationId(conversation: Conversation | null): string | null {
  return conversation?.path.at(-1)?.id ?? conversation?.rootId ?? null;
}

// Navigation owns selection intent. The transcript pane owns when it can be revealed.
export function useTranscriptHandoff(
  sync: TranscriptSync,
  selected: Conversation | null,
  open: readonly string[],
  stream: string | null,
  paused: boolean,
  registered: ReadonlySet<string> | null,
  stack: RefObject<HTMLDivElement | null>,
) {
  const [applied, setApplied] = useState<Conversation | null>(null);
  const wanted = useRef(selected);
  wanted.current = selected;
  const visible = selected && applied && open.includes(applied.rootId) ? applied : null;
  const visibleId = conversationId(visible);
  const { play, cancel } = useTranscriptCrossfade(stack, visibleId);
  const staging = conversationId(selected) !== visibleId ? selected : null;
  const watch = useCallback(
    (conversation: Conversation | null) => {
      const root = conversation?.rootId;
      sync.select(
        conversationId(conversation),
        stream,
        visibleId,
        paused,
        conversation?.path.length ? root : undefined,
        visible?.path.length ? visible.rootId : undefined,
        root !== undefined && registered?.has(root) === true,
      );
    },
    [sync, stream, registered, visibleId, paused, visible],
  );
  const begin = useCallback(
    (conversation: Conversation) => {
      const id = conversationId(conversation)!;
      if (conversationId(wanted.current) === id) {
        // Reselecting a failed destination retries it without disturbing the visible pane.
        if (id !== visibleId && sync.read(id).error) sync.retry(id);
        return;
      }
      // Start against the still-visible pane, before the destination mounts.
      wanted.current = conversation;
      cancel(id);
      watch(conversation);
    },
    [cancel, sync, visibleId, watch],
  );
  useLayoutEffect(() => cancel(conversationId(selected)), [cancel, selected]);
  useLayoutEffect(() => watch(selected), [watch, selected]);
  useLayoutEffect(() => () => sync.select(null, null), [sync]);
  useLayoutEffect(() => {
    if (!visibleId) return;
    markTranscript("reveal");
    markTranscriptPaint();
  }, [visibleId]);
  const reveal = useCallback(
    (session: string) => {
      const next = wanted.current;
      if (!next || conversationId(next) !== session) return;
      if (visible?.path.length === 0 && next.path.length === 0 && visible.rootId !== session) {
        play(session, () => {
          const current = wanted.current;
          if (conversationId(current) !== session) return false;
          const window = sync.read(session).ready?.window;
          if (!window || !sync.canApply(session, window)) return false;
          setApplied(current);
          return true;
        });
      } else setApplied(next);
    },
    [play, sync, visible],
  );
  // New chat must not bring back a prior composer when another chat is opened.
  useLayoutEffect(() => {
    if (!selected && applied) setApplied(null);
  }, [selected, applied]);
  return { visible, staging, begin, reveal };
}
