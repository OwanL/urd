import assert from "node:assert/strict";
import test from "node:test";
import type {
  ProjectedTranscriptFrame,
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
      },
    };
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
  return { sync, posted, frame, apply, postedTask };
}

void test("multipart baseline is indivisible and reconnect uses the last measured sequence", async () => {
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "one");
    const baseline = frame(2);
    sync.receive("transcriptSnapshot", { ...baseline, partIndex: 0, partCount: 2 }, 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptSnapshot", { ...baseline, partIndex: 1, partCount: 2 }, 100);
    assert.equal(sync.read("chat").ready, null);
    apply("chat");
    sync.receive("transcriptDelta", frame(3), 100);
    sync.receive("transcriptDelta", frame(4), 100);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 2);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 3);
    sync.select("chat", "two");
    await postedTask();
    assert.equal(posted.at(-1)?.resume?.sequence, 2);
    sync.receive("transcriptDelta", frame(3), 100);
    sync.receive("transcriptDelta", frame(3), 100);
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 3);
  } finally {
    sync.select(null, null);
  }
});

void test("placement acknowledgement advances only with an applied ordered batch", () => {
  const { sync, frame, apply } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const placedInputIds = ["1923015c-cb91-45eb-9ad9-dcb553f84430"];
    sync.receive(
      "transcriptDelta",
      { ...frame(2), partIndex: 0, partCount: 2, placedInputIds },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    sync.receive("transcriptDelta", { ...frame(2), partIndex: 1, partCount: 2 }, 100);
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
  const { sync, posted, frame, apply, postedTask } = fixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    sync.seek("chat", { kind: "fraction", fraction: 0.5 });
    await postedTask();
    const historic = frame(2);
    sync.seek("chat", { kind: "tail" });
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
    sync.receive("transcriptDelta", frame(4), 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptHeartbeat", frame(4), 100);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 4);
    sync.receive("transcriptDelta", frame(5), 100);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 5, "an unapplied seek can catch up");
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 5);
    assert.equal(sync.read("chat").seekingLatest, false);
  } finally {
    sync.select(null, null);
  }
});
