import { useEffect, useMemo, useState } from "preact/hooks";
import { RequestError } from "../../../http/RequestError.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../../sessions/SubagentCall.ts";
import type { TranscriptRow } from "../../../sessions/transcript/TranscriptProtocol.ts";

const childRetryDelays = [250, 750, 1_500, 3_000];
const maxCachedChildren = 200;
const childCache = new WeakMap<SessionClient, Map<string, SubagentCall>>();

function cacheFor(client: SessionClient) {
  let cache = childCache.get(client);
  if (!cache) {
    cache = new Map();
    childCache.set(client, cache);
  }
  return cache;
}

function remember(client: SessionClient, key: string, child: SubagentCall) {
  const cache = cacheFor(client);
  cache.delete(key);
  cache.set(key, child);
  if (cache.size > maxCachedChildren) cache.delete(cache.keys().next().value!);
}

export function useSubagentCall(
  client: SessionClient,
  sessionId: string,
  row: TranscriptRow,
  visible: boolean,
): SubagentCall | null {
  const childId = row.child?.sessionId;
  const { historyRevision } = row.entry.entry;
  const { requestId, callId, started, isClosed, outcome } = row.entry.tool ?? {
    requestId: "",
    callId: "",
    started: false,
    isClosed: false,
    outcome: null,
  };
  const key = JSON.stringify([sessionId, historyRevision, requestId, callId, childId]);
  const lookup = useMemo(
    () => ({ client, sessionId, requestId, callId, key }),
    [client, sessionId, requestId, callId, key],
  );
  const [resolved, setResolved] = useState<{ key: string; child: SubagentCall } | null>(() => {
    const child = cacheFor(client).get(key);
    return child ? { key, child } : null;
  });
  const child = resolved?.key === key ? resolved.child : (cacheFor(client).get(key) ?? null);

  useEffect(() => {
    // The transcript publishes the link on creation. A call can fail before it has a child.
    if (!visible || !childId || (!started && !isClosed)) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let attempt = 0;
    let lastLink: SubagentCall | null = cacheFor(lookup.client).get(lookup.key) ?? null;
    function retrySoon() {
      const delay = childRetryDelays[Math.min(attempt++, childRetryDelays.length - 1)];
      timer = setTimeout(read, delay);
    }
    function read() {
      void lookup.client
        .getSubagentForCall(lookup.sessionId, lookup.requestId, lookup.callId, controller.signal)
        .then((link) => {
          if (controller.signal.aborted || !link) return;
          if (link.parentId !== lookup.sessionId || link.id !== childId) return;
          const current = lastLink;
          const updated: SubagentCall = current
            ? {
                ...current,
                ...link,
                title: link.title.trim() ? link.title : current.title,
                modelId: link.modelId ?? current.modelId,
                contextUsage: link.contextUsage ?? current.contextUsage ?? null,
                contextWindow: link.contextWindow ?? current.contextWindow ?? null,
                activity: link.activity ?? current.activity ?? null,
                backgroundTools:
                  link.backgroundTools !== undefined
                    ? link.backgroundTools
                    : (current.backgroundTools ?? null),
              }
            : link;
          lastLink = updated;
          remember(lookup.client, lookup.key, updated);
          setResolved({ key: lookup.key, child: updated });
          if (updated.titlePending) retrySoon();
          else if (updated.live || (!isClosed && updated.elapsedMilliseconds === null))
            timer = setTimeout(read, 2_000);
        })
        .catch((failure: unknown) => {
          if (
            !controller.signal.aborted &&
            (!isClosed || lastLink?.live || attempt < childRetryDelays.length) &&
            (!(failure instanceof RequestError) || failure.status >= 500)
          )
            retrySoon();
        });
    }
    read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [lookup, childId, visible, started, isClosed, outcome]);
  return child;
}
