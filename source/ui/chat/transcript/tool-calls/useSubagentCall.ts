import { useEffect, useMemo, useState } from "preact/hooks";
import { RequestError } from "../../../http/RequestError.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../../sessions/SubagentCall.ts";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";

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

function cacheKey(sessionId: string, revision: number, requestId: string, callId: string) {
  return JSON.stringify([sessionId, revision, requestId, callId]);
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
  historyRevision: number,
  tool: TranscriptToolFacts | null,
  visible: boolean,
): SubagentCall | null {
  const { requestId, callId, started, isClosed, outcome } = tool ?? {
    requestId: "",
    callId: "",
    started: false,
    isClosed: false,
    outcome: null,
  };
  const key = cacheKey(sessionId, historyRevision, requestId, callId);
  const lookup = useMemo(
    () => ({ client, sessionId, historyRevision, requestId, callId, key }),
    [client, sessionId, historyRevision, requestId, callId, key],
  );
  const [resolved, setResolved] = useState<{ key: string; child: SubagentCall } | null>(() => {
    const child = cacheFor(client).get(key);
    return child ? { key, child } : null;
  });
  const child = resolved?.key === key ? resolved.child : (cacheFor(client).get(key) ?? null);

  useEffect(() => {
    if (!visible || (!started && !isClosed)) return;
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
          if (controller.signal.aborted) return;
          if (link === null) {
            if (!isClosed || attempt < childRetryDelays.length) retrySoon();
            return;
          }
          if (link.parentId !== lookup.sessionId || (lastLink && link.id !== lastLink.id)) return;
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
  }, [lookup, visible, started, isClosed, outcome]);
  return child;
}
