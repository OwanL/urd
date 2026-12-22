import { useEffect, useMemo, useReducer } from "preact/hooks";
import { RequestError } from "../../../../http/RequestError.ts";
import type { SessionClient } from "../../../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../../../sessions/SubagentCall.ts";
import type { TranscriptRow } from "../../../../sessions/transcript/TranscriptProtocol.ts";

interface CachedChild {
  child: SubagentCall;
  refreshAt: number | null;
}

const childRetryDelays = [250, 750, 1_500, 3_000];
const livePollInterval = 2_000;
const maxCachedChildren = 200;
const childCache = new WeakMap<SessionClient, Map<string, CachedChild>>();

function cacheFor(client: SessionClient) {
  let cache = childCache.get(client);
  if (!cache) {
    cache = new Map();
    childCache.set(client, cache);
  }
  return cache;
}

function remember(cache: Map<string, CachedChild>, key: string, child: SubagentCall) {
  cache.delete(key);
  cache.set(key, { child, refreshAt: performance.now() + livePollInterval });
  if (cache.size > maxCachedChildren) cache.delete(cache.keys().next().value!);
}

// Give a due poll one interval to finish without flashing stale on every normal read.
function freshFor(cached: CachedChild | undefined) {
  if (cached?.refreshAt == null) return 0;
  return cached.refreshAt + livePollInterval - performance.now();
}

export function useSubagentCall(
  client: SessionClient,
  sessionId: string,
  row: TranscriptRow,
  visible: boolean,
) {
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
  const [, render] = useReducer((version: number, _: void) => version + 1, 0);

  useEffect(() => {
    // The transcript publishes the link on creation. A call can fail before it has a child.
    if (!visible || !childId || (!started && !isClosed)) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let attempt = 0;
    const cache = cacheFor(lookup.client);
    const previous = cache.get(lookup.key);
    let lastLink = previous?.child;
    function retrySoon() {
      const delay = childRetryDelays[Math.min(attempt++, childRetryDelays.length - 1)];
      timer = setTimeout(read, delay);
    }
    function read() {
      const remaining = freshFor(cache.get(lookup.key));
      if (remaining > 0) timer = setTimeout(render, Math.ceil(remaining));
      void lookup.client
        .getSubagentForCall(lookup.sessionId, lookup.requestId, lookup.callId, controller.signal)
        .then((link) => {
          if (controller.signal.aborted) return;
          clearTimeout(timer);
          if (!link || link.parentId !== lookup.sessionId || link.id !== childId) {
            cache.delete(lookup.key);
            render();
            return;
          }
          const current = lastLink;
          const updated: SubagentCall = current
            ? {
                ...current,
                ...link,
                title: link.title.trim() ? link.title : current.title,
                modelId: link.modelId ?? current.modelId,
                contextUsage: link.contextUsage ?? current.contextUsage ?? null,
                contextWindow: link.contextWindow ?? current.contextWindow ?? null,
                // A fresh quiet phase must not be hidden by the previous poll's tool or text.
                activity:
                  link.activity ??
                  (link.live && link.phaseLabel ? null : (current.activity ?? null)),
                phaseLabel: link.phaseLabel ?? null,
                backgroundTools:
                  link.backgroundTools !== undefined
                    ? link.backgroundTools
                    : (current.backgroundTools ?? null),
              }
            : link;
          lastLink = updated;
          remember(cache, lookup.key, updated);
          render();
          if (updated.titlePending) retrySoon();
          else if (updated.live || (!isClosed && updated.elapsedMilliseconds === null))
            timer = setTimeout(read, livePollInterval);
        })
        .catch((failure: unknown) => {
          if (controller.signal.aborted) return;
          clearTimeout(timer);
          const retained = cache.get(lookup.key);
          if (retained) {
            retained.refreshAt = null;
            render();
          }
          if (
            (!isClosed || lastLink?.live || attempt < childRetryDelays.length) &&
            (!(failure instanceof RequestError) || failure.status >= 500)
          )
            retrySoon();
        });
    }
    // Remounting a live row resumes its existing cadence, not a new round of reads.
    const remaining = (previous?.refreshAt ?? 0) - performance.now();
    if (!isClosed && lastLink?.live && !lastLink.titlePending && remaining > 0)
      timer = setTimeout(read, remaining);
    else read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [lookup, childId, visible, started, isClosed, outcome, render]);
  const cached = cacheFor(client).get(key);
  return { details: cached?.child ?? null, fresh: freshFor(cached) > 0 };
}
