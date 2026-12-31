import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PromptQueue } from "../../sessions/inputs/PromptQueue.ts";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
import type { UserImage } from "../../sessions/transcript/Messages.ts";
import type { ChatState } from "../ChatState.ts";

export interface PromptPreview extends UserMessageSubmission {
  readonly images: readonly UserImage[];
}

export function usePromptQueue(
  client: SessionClient,
  sessionId: string,
  notice: string | null,
  chat: ChatState,
  placed: readonly string[],
) {
  const [list, setList] = useState<PromptQueue | null>(null);
  const [loadError, setLoadError] = useState(false);
  const [change, setChange] = useState<{ id: string | null; failed: boolean } | null>(null);
  const changing = useRef(false);
  const reader = useRef<((replace?: boolean) => void) | null>(null);
  const enabled = notice !== null;
  const refresh = useCallback(() => reader.current?.(true), []);
  const startId = chat.queueStart?.kind === "queue" ? chat.queueStart.operationId : null;
  const sending = chat.pendingPrompt?.status === "sending" ? chat.pendingPrompt.original : null;
  // The journal disappears before the POST's promise resolves. Retain the same
  // keyed bubble across that commit, until a subsequent queue read takes over.
  const [recent, setRecent] = useState<readonly PromptPreview[]>([]);
  const journal = useRef<{ sendingId: string | null; startId: string | null }>({
    sendingId: null,
    startId: null,
  });
  useLayoutEffect(() => {
    const prior = journal.current;
    journal.current = { sendingId: sending?.submissionId ?? null, startId };
    setRecent((items) => {
      if (!items.length && !sending) return items;
      const retained = items.filter(
        ({ submissionId }) =>
          !placed.includes(submissionId) &&
          !(chat.promptQueueError && prior.sendingId === submissionId) &&
          !(prior.startId === submissionId && startId !== submissionId),
      );
      if (
        sending &&
        sending.submissionId !== prior.sendingId &&
        !placed.includes(sending.submissionId)
      ) {
        const images = chat.draftImages.filter(({ imageId }) =>
          sending.imageIds?.includes(imageId),
        );
        return [...retained, { ...sending, images }];
      }
      return retained.length === items.length ? items : retained;
    });
  }, [sending, startId, chat.promptQueueError, chat.draftImages, placed]);

  useEffect(() => {
    if (!enabled) return;
    let pending: AbortController | null = null;
    let rerun = false;
    async function read(replace = false) {
      if (pending && !replace) {
        rerun = true;
        return;
      }
      pending?.abort();
      rerun = false;
      const controller = new AbortController();
      pending = controller;
      try {
        const snapshot = await client.getPromptQueue(
          sessionId,
          AbortSignal.any([controller.signal, AbortSignal.timeout(10_000)]),
        );
        if (controller.signal.aborted) return;
        if (snapshot?.sessionId !== sessionId || !Array.isArray(snapshot.entries))
          throw new Error("Queue response is invalid.");
        setList(snapshot);
        // An idle prompt may already have left the queue while the transcript
        // is catching up. Keep its preview with the journaled start.
        const { sendingId, startId } = journal.current;
        setRecent((items) =>
          items.length
            ? items.filter(
                ({ submissionId }) => submissionId === sendingId || submissionId === startId,
              )
            : items,
        );
        setLoadError(false);
      } catch {
        if (!controller.signal.aborted) setLoadError(true);
      } finally {
        if (pending === controller) {
          pending = null;
          if (rerun) void read();
        }
      }
    }
    reader.current = (replace) => void read(replace);
    return () => {
      pending?.abort();
      pending = null;
      reader.current = null;
    };
  }, [client, sessionId, enabled]);

  useEffect(() => {
    reader.current?.();
  }, [client, sessionId, notice]);

  async function remove(id: string | null) {
    if (!enabled || changing.current) return;
    changing.current = true;
    setChange({ id, failed: false });
    const removing = new Set(
      id === null ? list?.entries.map(({ submission }) => submission.submissionId) : [id],
    );
    try {
      if (id === null) await client.clearPromptQueue(sessionId);
      else await client.removeQueuedPrompt(sessionId, id);
      setList((snapshot) =>
        snapshot?.sessionId === sessionId
          ? {
              ...snapshot,
              entries: snapshot.entries.filter(
                ({ submission }) => !removing.has(submission.submissionId),
              ),
            }
          : snapshot,
      );
      setChange(null);
    } catch {
      setChange({ id, failed: true });
    } finally {
      changing.current = false;
      refresh();
    }
  }

  function checkChange() {
    setChange(null);
    refresh();
  }

  const prompt = list?.held
    ? undefined
    : recent.find(({ submissionId }) => submissionId === startId && !placed.includes(submissionId));
  return {
    list: list?.sessionId === sessionId ? list : null,
    placed,
    prompt,
    previews: recent.filter((submission) => submission !== prompt),
    loadError,
    change,
    remove,
    refresh,
    checkChange,
  };
}
