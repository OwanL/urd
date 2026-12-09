import type { RefObject } from "preact";
import { useEffect, type Dispatch, type StateUpdater } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { InspectionTarget, Preview, PreviewIdentity } from "./ToolRowInteractionTypes.ts";

export function useToolPreview(
  active: InspectionTarget | null,
  activeRef: RefObject<InspectionTarget | null>,
  client: SessionClient,
  sessionId: string,
  setPreview: Dispatch<StateUpdater<Preview | null>>,
) {
  const resultStamp = active?.resultStamp;
  const returned = active?.returned;
  useEffect(() => {
    const target = activeRef.current;
    if (!target) return;
    const controller = new AbortController();
    const identity: PreviewIdentity = {
      id: target.id,
      requestId: target.requestId,
      callId: target.callId,
      historyRevision: target.historyRevision,
      payloadFinished: target.payloadFinished,
      returned: target.returned,
    };
    setPreview((current) =>
      current?.id === target.id && current.returned === target.returned && current.state === "ready"
        ? current
        : { ...identity, state: "loading" },
    );
    const current = () => {
      const active = activeRef.current;
      return (
        !controller.signal.aborted &&
        active?.id === target.id &&
        active.resultStamp === target.resultStamp &&
        active.returned === target.returned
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
  }, [active?.id, activeRef, client, resultStamp, returned, sessionId, setPreview]);
}
