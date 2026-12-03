import assert from "node:assert/strict";
import test from "node:test";
import { followLatest } from "../../sessions/transcript/ProjectedTranscriptPosition.ts";
import type {
  ProjectedTranscriptFrame,
  SimpleTranscriptClear,
  SimpleTranscriptWatch,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { SimpleTranscriptSync } from "../../sessions/transcript/SimpleTranscriptSync.ts";

type Request = SimpleTranscriptWatch | SimpleTranscriptClear;

function fixture(register?: (request: Request) => Promise<void>) {
  const posted: Request[] = [];
  let id = 0;
  const sync = new SimpleTranscriptSync(
    (_stream, request) => {
      posted.push(request);
      return register?.(request) ?? Promise.resolve();
    },
    () => ({ width: 800, height: 600 }),
    () => followLatest,
    () => {},
    () => String(++id),
  );
  function watch(): SimpleTranscriptWatch {
    const request = posted.at(-1);
    assert.ok(request && "session" in request);
    return request;
  }
  function frame(
    sequence: number,
    request = watch(),
  ): ProjectedTranscriptFrame & {
    watermark: string;
    baseSequence: number;
  } {
    return {
      session: request.session,
      requestId: request.requestId,
      epoch: "epoch",
      historyRevision: 0,
      formatterVersion: 2,
      sequence,
      baseSequence: sequence - 1,
      watermark: `watermark-${sequence}`,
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
  function apply(session: string) {
    const window = sync.read(session).staging?.window;
    assert.ok(window);
    sync.apply(session, window);
  }
  const settled = () => new Promise<void>((resolve) => setImmediate(resolve));
  return { sync, posted, watch, frame, apply, settled };
}

void test("v4 watches supersede held posts and clear with increasing commands", async () => {
  let rejectFirst!: (error: Error) => void;
  const held = new Promise<void>((_resolve, reject) => {
    rejectFirst = reject;
  });
  let calls = 0;
  const { sync, posted, watch, frame, apply, settled } = fixture(() =>
    ++calls === 1 ? held : Promise.resolve(),
  );
  try {
    sync.select("first", "stream");
    const first = watch();
    assert.equal(first.version, 4);
    assert.ok(Number.isSafeInteger(first.command) && first.command > 0);
    sync.select("second", "stream");
    assert.equal(watch().session, "second", "a held POST must not block the newer watch");
    const second = watch();
    assert.ok(second.command > first.command);
    sync.receive("transcriptSnapshot", frame(1, first), 100);
    assert.equal(sync.read("first").staging, null);
    sync.receive("transcriptSnapshot", frame(1, second), 100);
    apply("second");
    rejectFirst(new Error("obsolete registration failed"));
    await settled();
    assert.equal(sync.read("second").error, null);
    assert.equal(sync.read("second").ready?.cursor.sequence, 1);
    sync.select(null, null);
    const clear = posted.at(-1)!;
    assert.deepEqual(Object.keys(clear).sort(), ["command", "version"]);
    assert.equal(clear.version, 4);
    assert.ok(clear.command > second.command);
  } finally {
    sync.select(null, null);
  }
});

void test("v4 repeated fold changes supersede a pending watch of the same anchor", () => {
  const { sync, watch } = fixture();
  const entry = { entryId: "tool", executionId: "turn", kind: "tool", historyRevision: 0 } as const;
  try {
    sync.select("chat", "stream");
    sync.toggleFold("chat", entry, 32);
    const opening = watch();
    assert.deepEqual(opening.openWork, [entry.executionId]);
    sync.toggleFold("chat", entry, 32);
    assert.deepEqual(watch().target, opening.target);
    assert.ok(watch().command > opening.command);
    assert.deepEqual(watch().openWork, []);
    assert.equal(sync.read("chat").position.viewportOffset, 32);
  } finally {
    sync.select(null, null);
  }
});

void test("v4 preserves a detached reading point across revision changes", () => {
  const { sync, frame, watch } = fixture();
  const anchor = {
    kind: "anchor",
    entry: { entryId: "old", executionId: "turn", kind: "user", historyRevision: 0 },
    utf8Offset: 0,
  } as const;
  try {
    sync.select("chat", null);
    sync.setPosition("chat", { followsLatest: false, target: anchor, viewportOffset: 24 });
    sync.select("chat", "stream");
    assert.deepEqual(watch().target, anchor);
    sync.receive(
      "transcriptReset",
      { ...frame(1), reason: "targetUnavailable", historyRevision: 1 },
      100,
    );
    const revisedAnchor = { ...anchor, entry: { ...anchor.entry, historyRevision: 1 } };
    assert.deepEqual(watch().target, revisedAnchor);
    assert.deepEqual(sync.read("chat").position, {
      followsLatest: false,
      target: revisedAnchor,
      viewportOffset: 24,
    });
    sync.receive(
      "transcriptReset",
      { ...frame(1), reason: "targetUnavailable", historyRevision: 1 },
      100,
    );
    assert.deepEqual(watch().target, { kind: "fraction", fraction: 1 });
    assert.equal(sync.read("chat").position.followsLatest, false);
  } finally {
    sync.select(null, null);
  }
});

void test("v4 multipart frames are atomic and duplicate batches cannot advance placement", () => {
  const { sync, frame, apply } = fixture();
  try {
    sync.select("chat", "stream");
    const initial = frame(1);
    sync.receive("transcriptSnapshot", { ...initial, partIndex: 0, partCount: 2 }, 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptSnapshot", { ...initial, partIndex: 1, partCount: 2 }, 100);
    apply("chat");
    const next = { ...frame(2), replaceRange: { start: 0, deleteCount: 0 } };
    const placedInputIds = ["1923015c-cb91-45eb-9ad9-dcb553f84430"];
    sync.receive("transcriptDelta", { ...next, partIndex: 0, partCount: 2, placedInputIds }, 100);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    sync.receive("transcriptDelta", { ...next, partIndex: 1, partCount: 2 }, 100);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    apply("chat");
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, placedInputIds);
    sync.receive("transcriptDelta", next, 100);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 2);
  } finally {
    sync.select(null, null);
  }
});

void test("v4 gap or wrong splice base repairs from a fresh watch without applying the delta", async () => {
  for (const delta of [
    { sequence: 3, baseSequence: 1 },
    { sequence: 2, baseSequence: 0 },
  ]) {
    const { sync, watch, frame, apply, settled } = fixture();
    try {
      sync.select("chat", "stream");
      sync.receive("transcriptSnapshot", frame(1), 100);
      apply("chat");
      const first = watch();
      sync.receive(
        "transcriptDelta",
        { ...frame(delta.sequence), ...delta, replaceRange: { start: 0, deleteCount: 0 } },
        100,
      );
      await settled();
      assert.notEqual(watch().requestId, first.requestId);
      assert.equal("resume" in watch(), false);
      assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
      assert.equal(sync.read("chat").staging, null);
    } finally {
      sync.select(null, null);
    }
  }
});

void test("v4 heartbeat watermark mismatch repairs even without a sequence gap", async () => {
  const { sync, watch, frame, apply, settled } = fixture();
  try {
    sync.select("chat", "stream");
    const initial = frame(1);
    sync.receive("transcriptSnapshot", initial, 100);
    apply("chat");
    const first = watch();
    sync.receive("transcriptHeartbeat", initial, 100);
    await settled();
    assert.equal(watch().requestId, first.requestId);
    sync.receive("transcriptHeartbeat", { ...initial, watermark: "new-source" }, 100);
    await settled();
    assert.notEqual(watch().requestId, first.requestId);
    assert.equal("resume" in watch(), false);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.equal(sync.read("chat").staging, null);
  } finally {
    sync.select(null, null);
  }
});
