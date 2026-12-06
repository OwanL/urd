import type { RefObject } from "preact";
import { useEffect, type Dispatch, type StateUpdater } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { ActiveTarget, Preview, PreviewIdentity } from "./ToolRowInteractionTypes.ts";

export function useToolPreview(
  active: ActiveTarget | null,
  activeRef: RefObject<ActiveTarget | null>,
  client: SessionClient,
  sessionId: string,
  setPreview: Dispatch<StateUpdater<Preview | null>>,
) {
  const resultStamp = active?.kind === "inspection" ? active.resultStamp : undefined;
  useEffect(() => {
    const target = activeRef.current;
    if (!target || target.kind !== "inspection") return;
    const controller = new AbortController();
    const identity: PreviewIdentity = {
      id: target.id,
      requestId: target.requestId,
      callId: target.callId,
      historyRevision: target.historyRevision,
      payloadFinished: target.payloadFinished,
    };
    setPreview((current) =>
      current?.id === target.id && current.state === "ready"
        ? current
        : { ...identity, state: "loading" },
    );
    const current = () => {
      const active = activeRef.current;
      return (
        !controller.signal.aborted &&
        active?.kind === "inspection" &&
        active.id === target.id &&
        active.resultStamp === target.resultStamp
      );
    };
    void client
      .readToolCallTranscript(
        sessionId,
        target.requestId,
        target.callId,
        {
          expectedHistoryRevision: target.historyRevision,
          returned: target.returned,
          full: false,
        },
        controller.signal,
      )
      .then((transcript) => {
        if (!current()) return;
        setPreview(
          transcript
            ? { ...identity, state: "ready", transcript }
            : { ...identity, state: "missing" },
        );
      })
      .catch(() => {
        if (current()) setPreview({ ...identity, state: "error" });
      });
    return () => controller.abort();
    // The ref tracks the latest target for asynchronous completion, not effect scheduling.
    // oxlint-disable-next-line react-hooks/exhaustive-deps
  }, [active?.id, activeRef, client, resultStamp, sessionId, setPreview]);
}
