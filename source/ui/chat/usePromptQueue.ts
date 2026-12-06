import { useCallback, useEffect, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { PromptQueue } from "../sessions/inputs/PromptQueue.ts";

export function usePromptQueue(client: SessionClient, sessionId: string, notice: string | null) {
  const [list, setList] = useState<PromptQueue | null>(null);
  const [loadError, setLoadError] = useState(false);
  const [change, setChange] = useState<{ id: string | null; failed: boolean } | null>(null);
  const changing = useRef(false);
  const reader = useRef<((replace?: boolean) => void) | null>(null);
  const enabled = notice !== null;
  const refresh = useCallback(() => reader.current?.(true), []);

  useEffect(() => {
    if (!enabled) return;
    let pending: AbortController | null = null;
    let rerun = false;
    const read = (replace = false) => {
      if (pending && !replace) {
        rerun = true;
        return;
      }
      pending?.abort();
      rerun = false;
      const controller = new AbortController();
      pending = controller;
      void client
        .getPromptQueue(
          sessionId,
          AbortSignal.any([controller.signal, AbortSignal.timeout(10_000)]),
        )
        .then((snapshot) => {
          if (controller.signal.aborted) return;
          if (snapshot?.sessionId !== sessionId || !Array.isArray(snapshot.entries))
            throw new Error("Queue response is invalid.");
          setList(snapshot);
          setLoadError(false);
        })
        .catch(() => {
          if (!controller.signal.aborted) setLoadError(true);
        })
        .finally(() => {
          if (pending !== controller) return;
          pending = null;
          if (rerun) read();
        });
    };
    reader.current = read;
    return () => {
      pending?.abort();
      pending = null;
      reader.current = null;
    };
  }, [client, sessionId, enabled]);

  useEffect(() => {
    if (notice !== null) reader.current?.();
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

  return {
    list: list?.sessionId === sessionId ? list : null,
    loadError,
    change,
    remove,
    refresh,
    checkChange,
  };
}
