import { useEffect, useMemo, useState } from "preact/hooks";
import { RequestError } from "../../../http/RequestError.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../../sessions/SubagentCall.ts";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";

const childRetryDelays = [250, 750, 1_500, 3_000];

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
  const lookup = useMemo(
    () => ({ client, sessionId, historyRevision, requestId, callId }),
    [client, sessionId, historyRevision, requestId, callId],
  );
  const [resolved, setResolved] = useState<{ lookup: typeof lookup; child: SubagentCall } | null>(
    null,
  );
  const child = resolved?.lookup === lookup ? resolved.child : null;

  useEffect(() => {
    if (!visible || (!started && !isClosed)) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let attempt = 0;
    let lastLink: SubagentCall | null = null;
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
            // Closed legacy calls may never have a unique link, so bound their retries.
            if (!isClosed || attempt < childRetryDelays.length) retrySoon();
            return;
          }
          if (link.parentId !== lookup.sessionId) return;
          lastLink = link;
          setResolved({ lookup, child: link });
          if (link.titlePending) retrySoon();
          else if (link.live) timer = setTimeout(read, 2_000);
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
