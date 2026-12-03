import assert from "node:assert/strict";
import test from "node:test";
import type {
  ProjectedTranscriptBlockBody,
  ProjectedTranscriptFrame,
  ProjectedTranscriptRow,
  ProjectedTranscriptWatch,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { followLatest } from "../../sessions/transcript/ProjectedTranscriptPosition.ts";
import { ProjectedTranscriptSync } from "../../sessions/transcript/ProjectedTranscriptSync.ts";

function fixture() {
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

void test("multipart baseline is indivisible and reconnect uses the last measured sequence", async () => {
  const { sync, posted, frame, delta, apply, postedTask } = fixture();
  try {
    sync.select("chat", "one");
    const baseline = frame(2);
    sync.receive("transcriptSnapshot", { ...baseline, partIndex: 0, partCount: 2 }, 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptSnapshot", { ...baseline, partIndex: 1, partCount: 2 }, 100);
    assert.equal(sync.read("chat").ready, null);
    apply("chat");
    sync.receive("transcriptDelta", delta(3), 100);
    sync.receive("transcriptDelta", delta(4), 100);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 2);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 3);
    sync.select("chat", "two");
    await postedTask();
    assert.equal(posted.at(-1)?.resume?.sequence, 2);
    sync.receive("transcriptDelta", delta(3), 100);
    sync.receive("transcriptDelta", delta(3), 100);
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 3);
  } finally {
    sync.select(null, null);
  }
});

void test("placement acknowledgement advances only with an applied ordered batch", () => {
  const { sync, frame, delta, apply } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const placedInputIds = ["1923015c-cb91-45eb-9ad9-dcb553f84430"];
    sync.receive(
      "transcriptDelta",
      { ...delta(2), partIndex: 0, partCount: 2, placedInputIds },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    sync.receive("transcriptDelta", { ...delta(2), partIndex: 1, partCount: 2 }, 100);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    apply("chat");
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, placedInputIds);
    // A control-only delta does not require a redundant layout, but still advances the cursor.
    sync.receive("transcriptDelta", { ...frame(3), window: null }, 100);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 3);
  } finally {
    sync.select(null, null);
  }
});

void test("a missing final delta repairs on heartbeat and never advances an older sought view", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    const old = frame(4);
    sync.receive("transcriptSnapshot", old, 100);
    apply("chat");
    sync.receive("transcriptHeartbeat", frame(5), 100);
    await postedTask();
    assert.notEqual(posted.at(-1)?.requestId, old.requestId);
    assert.equal(posted.at(-1)?.resume, undefined);
    sync.receive("transcriptDelta", { ...old, sequence: 5 }, 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptSnapshot", frame(3), 100);
    assert.match(sync.read("chat").error ?? "", /stale/);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 4);
    sync.retry("chat");
    await postedTask();
    sync.receive("transcriptSnapshot", frame(6), 100);
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 6);
  } finally {
    sync.select(null, null);
  }
});

void test("reconnect reissues unfulfilled explicit seek intent without resuming stale layout", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "first-stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const target = { kind: "fraction", fraction: 0.25 } as const;
    sync.seek("chat", target);
    await postedTask();
    const abandoned = frame(2);
    sync.select("chat", null);
    sync.select("chat", "second-stream");
    await postedTask();
    assert.deepEqual(posted.at(-1)?.target, target);
    assert.equal(posted.at(-1)?.resume, undefined);
    sync.receive("transcriptSnapshot", abandoned, 100);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
  } finally {
    sync.select(null, null);
  }
});

void test("a tail seek supersedes an in-flight historical seek and rejects incomplete tail coverage", async () => {
  const { sync, posted, frame, delta, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    sync.seek("chat", { kind: "fraction", fraction: 0.5 });
    await postedTask();
    const historic = frame(2);
    sync.receive("transcriptSnapshot", historic, 100);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 2);
    sync.seek("chat", { kind: "tail" });
    assert.equal(sync.read("chat").staging, null, "discard the superseded unmeasured seek");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    await postedTask();
    assert.equal(posted.at(-1)?.target.kind, "tail");
    sync.receive("transcriptSnapshot", historic, 100);
    assert.equal(sync.read("chat").staging, null);
    const incomplete = frame(2);
    sync.receive(
      "transcriptSnapshot",
      { ...incomplete, window: { ...incomplete.window!, hasAfter: true } },
      100,
    );
    assert.equal(sync.read("chat").staging, null);
    await postedTask();
    sync.receive("transcriptSnapshot", frame(3), 100);
    assert.equal(sync.read("chat").staging, null, "do not offer an unverified seek response");
    await postedTask();
    assert.equal(posted.at(-1)?.resume?.sequence, 3);
    sync.receive("transcriptDelta", delta(4), 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptHeartbeat", frame(4), 100);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 4);
    sync.receive("transcriptDelta", delta(5), 100);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 5, "an unapplied seek can catch up");
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 5);
    assert.equal(sync.read("chat").seekingLatest, false);
  } finally {
    sync.select(null, null);
  }
});

function body(entryOrder: number, contentStamp = "stable"): ProjectedTranscriptBlockBody {
  return { id: `row-${entryOrder}`, contentStamp, entryOrder, kind: "user" };
}

function version({ id, contentStamp }: ProjectedTranscriptBlockBody) {
  return { id, contentStamp };
}

function row(entryOrder: number): ProjectedTranscriptRow {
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

void test("fold choices belong to the applied window, not an outstanding watch", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const marker = row(1);
    const entry = marker.entry.entry;
    sync.toggleFold("chat", entry, 24);
    await postedTask();
    const watch = posted.at(-1)!;
    assert.deepEqual(watch.openWork, [entry.executionId]);
    assert.equal(watch.foldGeneration, 1);
    assert.equal(watch.resume, undefined);
    assert.deepEqual(watch.target, { kind: "anchor", entry, utf8Offset: 0, before: true });
    assert.equal(sync.read("chat").position.viewportOffset, 24);
    const next = frame(1);
    sync.receive(
      "transcriptSnapshot",
      {
        ...next,
        anchor: watch.target.kind === "anchor" ? watch.target : null,
        window: { ...next.window!, blockCount: 1, blocks: [body(1)], rows: [marker] },
      },
      100,
    );
    assert.equal(sync.read("chat").ready?.window?.openWork?.size, 0);
    assert.ok(sync.read("chat").staging?.window?.openWork?.has(entry.executionId));
    apply("chat");
    sync.toggleFold("chat", entry, 24);
    await postedTask();
    assert.deepEqual(posted.at(-1)?.openWork, []);
    assert.equal(posted.at(-1)?.foldGeneration, 2);
    assert.ok(sync.read("chat").ready?.window?.openWork?.has(entry.executionId));
  } finally {
    sync.select(null, null);
  }
});

void test("a sliding multipart range uses the previous received board, not the older laid-out board", () => {
  const { sync, frame, apply } = fixture();
  try {
    sync.select("chat", "stream");
    const initial = frame(1);
    const a = body(1),
      b = body(2),
      c = body(3),
      d = body(4);
    sync.receive(
      "transcriptSnapshot",
      {
        ...initial,
        window: {
          ...initial.window!,
          blockCount: 3,
          blocks: [a, b, c],
          rows: [row(1), row(2), row(3)],
        },
      },
      100,
    );
    apply("chat");
    const next = frame(2);
    const slide = { ...next, replaceRange: { start: 0, deleteCount: 3 }, partCount: 2 };
    sync.receive(
      "transcriptDelta",
      {
        ...slide,
        partIndex: 0,
        window: { ...slide.window!, blockCount: 3, blocks: [version(b), version(c)], rows: [] },
      },
      100,
    );
    assert.equal(sync.read("chat").staging, null);
    sync.receive(
      "transcriptDelta",
      {
        ...slide,
        partIndex: 1,
        window: { ...slide.window!, blockCount: 3, blocks: [d], rows: [row(2), row(3), row(4)] },
      },
      100,
    );
    assert.deepEqual(sync.read("chat").staging?.window?.blocks, [b, c, d]);
    assert.equal(sync.read("chat").staging?.window?.blocks[0], b);
    assert.deepEqual(sync.read("chat").ready?.window?.blocks, [a, b, c]);

    const third = frame(3);
    const changed = body(3, "revised");
    sync.receive(
      "transcriptDelta",
      {
        ...third,
        replaceRange: { start: 1, deleteCount: 1 },
        window: {
          ...third.window!,
          blockCount: 3,
          blocks: [changed],
          rows: [row(2), row(3), row(4)],
        },
      },
      100,
    );
    apply("chat");
    assert.deepEqual(sync.read("chat").staging?.window?.blocks, [b, changed, d]);
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 3);
  } finally {
    sync.select(null, null);
  }
});

void test("seeks pin advertised bodies; a bad reference repairs with no pins or stale resume", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    const initial = frame(1);
    const a = body(1);
    const window = { ...initial.window!, blockCount: 1, blocks: [a], rows: [row(1)] };
    sync.receive("transcriptSnapshot", { ...initial, window }, 100);
    apply("chat");
    const target = {
      kind: "anchor",
      entry: row(1).entry.entry,
      utf8Offset: 0,
    } as const;
    sync.seek("chat", target);
    await postedTask();
    assert.deepEqual(posted.at(-1)?.knownBlocks, [version(a)]);
    const seek = { ...frame(1), anchor: target, window: { ...window, blocks: [version(a)] } };
    sync.receive("transcriptSnapshot", seek, 100);
    assert.equal(sync.read("chat").staging?.window?.blocks[0], a);
    apply("chat");
    sync.receive("transcriptSnapshot", seek, 100);
    await postedTask();
    assert.equal(
      posted.at(-1)?.requestId,
      seek.requestId,
      "ignore a duplicate after releasing pins",
    );
    const wrong = frame(2);
    sync.receive(
      "transcriptDelta",
      {
        ...wrong,
        anchor: target,
        replaceRange: { start: 0, deleteCount: 1 },
        window: { ...window, blocks: [version(body(1, "wrong"))] },
      },
      100,
    );
    await postedTask();
    assert.notEqual(posted.at(-1)?.requestId, wrong.requestId);
    assert.equal(posted.at(-1)?.knownBlocks, undefined);
    assert.equal(posted.at(-1)?.resume, undefined);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.window?.blocks[0], a);
    sync.retry("chat");
    await postedTask();
    assert.equal(posted.at(-1)?.knownBlocks, undefined, "retry must not resurrect invalid pins");
  } finally {
    sync.select(null, null);
  }
});

void test("exact rebuild state is not coverage; only explicit Retry and the latest seek apply", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const previous = sync.read("chat").ready;
    const destination = { kind: "fraction", fraction: 0.25 } as const;
    sync.seek("chat", destination);
    await postedTask();
    const pending = frame(1);
    sync.receive(
      "transcriptProjection",
      { ...pending, projection: { error: null, retryable: false } },
      100,
    );
    sync.receive("transcriptHeartbeat", pending, 100);
    assert.equal(sync.read("chat").ready, previous);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").current, false);
    assert.equal(sync.read("chat").error, null);

    sync.receive(
      "transcriptProjection",
      {
        ...pending,
        projection: { error: "budgetExceeded", retryable: true },
      },
      100,
    );
    assert.match(sync.read("chat").error ?? "", /memory limit/);
    sync.refresh("chat");
    await postedTask();
    assert.equal(posted.at(-1)?.requestId, pending.requestId);
    sync.retry("chat");
    await postedTask();
    assert.deepEqual(posted.at(-1)?.target, destination);
    assert.equal(posted.at(-1)?.retryExact, true);
    const superseded = frame(2);
    const latest = { kind: "fraction", fraction: 0.75 } as const;
    sync.seek("chat", latest);
    await postedTask();
    assert.equal(posted.at(-1)?.retryExact, undefined);
    sync.receive("transcriptSnapshot", superseded, 100);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready, previous);
    sync.receive("transcriptSnapshot", frame(3), 100);
    assert.equal(sync.read("chat").current, false);
    apply("chat");
    assert.deepEqual(sync.read("chat").ready?.target, latest);
    assert.equal(sync.read("chat").current, true);
  } finally {
    sync.select(null, null);
  }
});

void test("a cold open cannot claim coverage, and a retained chat discards retracted content", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("old", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("old");
    sync.select("cold", "stream", "old");
    await postedTask();
    assert.equal(posted.at(-1)?.retainedBoards?.[0]?.session, "old");
    const cold = frame(0);
    sync.receive(
      "transcriptProjection",
      { ...cold, projection: { error: null, retryable: false } },
      100,
    );
    assert.equal(sync.read("cold").ready, null);
    assert.equal(sync.read("cold").current, false);
    assert.ok(sync.read("old").ready);
    sync.receive("transcriptInvalidate", { ...cold, invalidatedSessions: ["old"] }, 100);
    assert.equal(sync.read("old").ready, null);
    assert.equal(sync.read("cold").staging, null);
    assert.equal(posted.at(-1)?.requestId, cold.requestId);
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("cold");
    assert.equal(sync.read("cold").current, true);
  } finally {
    sync.select(null, null);
  }
});
