import assert from "node:assert/strict";
import type {
  ProjectedTranscriptBlockBody,
  ProjectedTranscriptFrame,
  ProjectedTranscriptRow,
  ProjectedTranscriptWatch,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { followLatest } from "../../sessions/transcript/ProjectedTranscriptPosition.ts";
import { ProjectedTranscriptSync } from "../../sessions/transcript/ProjectedTranscriptSync.ts";
import type { FetchTranscriptSupport } from "../../sessions/transcript/ProjectedTranscriptSupport.ts";

export function fixture(fetchSupport?: FetchTranscriptSupport) {
  const posted: (ProjectedTranscriptWatch | null)[] = [];
  let id = 0;
  const sync = new ProjectedTranscriptSync(
    (_stream, watch) => {
      posted.push(watch);
      return Promise.resolve();
    },
    () => ({ width: 800, height: 600 }),
    () => followLatest,
    () => {},
    () => String(++id),
    fetchSupport,
  );
  function frame(sequence: number, request = posted.at(-1)!): ProjectedTranscriptFrame {
    return {
      session: request.session,
      requestId: request.requestId,
      epoch: "epoch",
      historyRevision: 0,
      formatterVersion: 2,
      sequence,
      target: request.target,
      window: {
        state: {
          sessionId: request.session,
          historyRevision: 0,
          positionVersion: sequence,
          entryCount: 0,
          totalWeight: 0,
        },
        formatterVersion: 2,
        hasBefore: false,
        hasAfter: false,
        rows: [],
        blocks: [],
        blockCount: 0,
      },
    };
  }
  function delta(sequence: number): ProjectedTranscriptFrame {
    return { ...frame(sequence), replaceRange: { start: 0, deleteCount: 0 } };
  }
  function apply(session: string) {
    const window = sync.read(session).staging?.window;
    assert.ok(window, "a complete window must be staged before application");
    sync.apply(session, window);
  }
  function postedTask() {
    // Let the serialized registration await its immediately-fulfilled POST.
    return new Promise<void>((resolve) => setImmediate(resolve));
  }
  return { sync, posted, frame, delta, apply, postedTask };
}

export function body(entryOrder: number, contentStamp = "stable"): ProjectedTranscriptBlockBody {
  return { id: `row-${entryOrder}`, contentStamp, entryOrder, kind: "user" };
}

export function version({ id, contentStamp }: ProjectedTranscriptBlockBody) {
  return { id, contentStamp };
}

export function row(entryOrder: number): ProjectedTranscriptRow {
  return {
    entryOrder,
    entry: {
      entry: {
        entryId: `entry-${entryOrder}`,
        executionId: "exec",
        kind: "user",
        historyRevision: 0,
      },
      createdAt: null,
      text: null,
      tool: null,
    },
    toolLabel: null,
    child: null,
    fold: null,
    managedImages: [],
  };
}
