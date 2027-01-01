import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../../src/http/RequestError.ts";
import { deferred } from "../../support/Deferred.ts";
import { snapshot } from "../../support/fixtures/SessionSnapshots.ts";
import { followLatest } from "../../../src/sessions/transcript/TranscriptPosition.ts";
import type {
  TranscriptFrame,
  TranscriptPosition,
  TranscriptBlock,
  TranscriptRow,
  TranscriptClear,
  TranscriptWatch,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";
import { adjacentCoverage } from "../../../src/sessions/transcript/TranscriptCoverage.ts";
import { TranscriptSync } from "../../../src/sessions/transcript/TranscriptSync.ts";
import type { ToolDraft } from "../../../src/sessions/ToolDraft.ts";

type Request = TranscriptWatch | TranscriptClear;

function fixture(register?: (request: Request) => Promise<void>) {
  const posted: Request[] = [];
  const saved = new Map<string, TranscriptPosition>();
  let id = 0;
  const sync = new TranscriptSync(
    (_stream, request) => {
      posted.push(request);
      return register?.(request) ?? Promise.resolve();
    },
    () => ({ width: 800, height: 600 }),
    (session) => saved.get(session) ?? followLatest,
    (session, position) => saved.set(session, position),
    () => String(++id),
  );
  function watch(): TranscriptWatch {
    const request = posted.at(-1);
    assert.ok(request && "session" in request);
    return request;
  }
  function frame(
    sequence: number,
    request = watch(),
  ): TranscriptFrame & {
    watermark: string;
  } {
    return {
      session: request.session,
      requestId: request.requestId,
      epoch: "epoch",
      historyRevision: 0,
      formatterVersion: 2,
      sequence,
      ...(sequence > 1 ? { baseSequence: sequence - 1 } : {}),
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
    return window;
  }
  const settled = () => new Promise<void>((resolve) => setImmediate(resolve));
  return { sync, posted, saved, watch, frame, apply, settled };
}

const pendingFormatting = { error: null, retryable: false };

for (const timing of ["none", "before layout", "after layout", "after queued delta"]) {
  void test(`transcript freshness with pending formatting: ${timing}`, (t) => {
    const { sync, frame, apply } = fixture();
    const session = "chat";
    sync.select({ session, stream: "S" });
    t.after(() => sync.select({ session: null, stream: null }));
    sync.receive("transcriptSnapshot", frame(1), 120);
    const delta = (sequence: number) => ({
      ...frame(sequence),
      replaceRange: { start: 0, deleteCount: 0 },
    });
    const queued = timing === "after queued delta";
    if (queued) sync.receive("transcriptDelta", delta(2), 120);
    if (timing === "after layout") apply(session);
    if (timing !== "none")
      sync.receive(
        "transcriptProjection",
        { ...frame(queued ? 2 : 1), projection: pendingFormatting },
        100,
      );
    if (timing !== "after layout") apply(session);
    if (queued) apply(session);
    const view = sync.read(session);
    assert.ok(view.ready);
    assert.equal(view.sessionFacts, "confirmed");
    assert.equal(view.current, timing === "none");
    assert.equal(view.projection, timing === "none" ? null : pendingFormatting);
    sync.receive("transcriptDelta", delta(queued ? 3 : 2), 120);
    apply(session);
    assert.equal(sync.read(session).current, true);
    assert.equal(sync.read(session).projection, null);
  });
}

for (const [name, projection, readFailed, retry] of [
  ["read failure", null, true, true],
  ["read failure during formatting", pendingFormatting, true, true],
  ["pending formatting", pendingFormatting, false, false],
  ["terminal formatting error", { error: "unavailable", retryable: false }, false, false],
  ["temporary formatting error", { error: "busy", retryable: true }, false, true],
] as const) {
  void test(`transcript Retry eligibility: ${name}`, (t) => {
    const { sync, posted, watch, frame } = fixture();
    const session = "chat";
    sync.select({ session, stream: "S" });
    t.after(() => sync.select({ session: null, stream: null }));
    if (projection) sync.receive("transcriptProjection", { ...frame(0), projection }, 100);
    if (readFailed) sync.receive("transcriptReset", { ...frame(0), reason: "readFailed" }, 100);
    const view = sync.read(session);
    sync.retry(session);
    assert.equal(posted.length, retry ? 2 : 1);
    if (retry) assert.equal(watch().retry, true);
    assert.equal(view.projection, readFailed ? null : projection);
    assert.equal(!!view.error, readFailed || !!projection?.error);
  });
}

void test("terminal formatting failure never advertises Retry, even after a late POST error", async (t) => {
  const { sync, posted, frame, settled } = fixture(() => Promise.reject(new Error("late")));
  const session = "chat";
  sync.select({ session, stream: "S" });
  t.after(() => sync.select({ session: null, stream: null }));
  const projection = { error: "unavailable", retryable: false };
  const unsubscribe = sync.listen(session, () => {
    if (posted.length === 1 && sync.read(session).error) sync.retry(session);
  });
  sync.receive("transcriptProjection", { ...frame(0), projection }, 100);
  await settled();
  unsubscribe();
  assert.equal(posted.length, 1);
  assert.equal(sync.read(session).projection, projection);
});

for (const progress of ["formatting", "partial snapshot", "applied snapshot"]) {
  void test(`a late watch POST timeout cannot interrupt ${progress}`, async (t) => {
    const post = deferred<void>();
    const { sync, posted, frame, apply, settled } = fixture(() => post.promise);
    sync.select({ session: "chat", stream: "stream" });
    t.after(() => sync.select({ session: null, stream: null }));
    const initial = frame(1);
    if (progress === "formatting")
      sync.receive("transcriptProjection", { ...frame(0), projection: pendingFormatting }, 100);
    else if (progress === "partial snapshot")
      sync.receive("transcriptSnapshot", { ...initial, partIndex: 0, partCount: 2 }, 100);
    else {
      sync.receive("transcriptSnapshot", initial, 100);
      apply("chat");
    }

    post.reject(new DOMException("signal timed out", "TimeoutError"));
    await settled();
    assert.equal(sync.read("chat").error, null);
    assert.equal(posted.length, 1);
    if (progress === "formatting") sync.receive("transcriptSnapshot", initial, 100);
    else if (progress === "partial snapshot")
      sync.receive("transcriptSnapshot", { ...initial, partIndex: 1, partCount: 2 }, 100);
    if (progress !== "applied snapshot") apply("chat");
    sync.receive("transcriptDelta", { ...frame(2), window: null }, 100);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 2);
    assert.equal(sync.read("chat").current, true);
  });
}

void test("a watch timeout before any frames retries the pending seek once", async (t) => {
  const { sync, posted, watch, frame, apply, settled } = fixture((request) =>
    "target" in request && request.target.kind === "fraction" && !request.retry
      ? Promise.reject(new DOMException("signal timed out", "TimeoutError"))
      : Promise.resolve(),
  );
  sync.select({ session: "chat", stream: "stream" });
  t.after(() => sync.select({ session: null, stream: null }));
  sync.receive("transcriptSnapshot", frame(1), 100);
  const displayed = apply("chat");
  const target = { kind: "fraction", fraction: 0 } as const;
  sync.seek("chat", target);
  const first = watch();
  await settled();
  assert.equal(posted.length, 3, "one initial watch and two attempts at the seek");
  assert.ok(watch().command > first.command);
  assert.notEqual(watch().requestId, first.requestId);
  assert.deepEqual(watch().target, target);
  assert.equal(sync.read("chat").ready?.window, displayed);
  assert.equal(sync.read("chat").error, "Transcript connection timed out.");
  sync.retry("chat");
  assert.deepEqual(watch().target, target);
  sync.receive("transcriptSnapshot", frame(1), 100);
  apply("chat");
  assert.equal(sync.read("chat").error, null);
});

void test("Send retains a confirmed live tail watch, not an unconfirmed reconnect", () => {
  const { sync, watch, frame, apply } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const active = watch();
    sync.seekTailForSend("chat");
    assert.equal(watch(), active);

    sync.select({ session: "chat", stream: "reconnected" });
    assert.ok(sync.read("chat").ready, "the old tail remains visible during reconnect");
    const reconnecting = watch();
    sync.seekTailForSend("chat");
    assert.notEqual(watch(), reconnecting);
    assert.equal(watch().target.kind, "tail");
    assert.equal(sync.read("chat").seekingLatest, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("detached scrolling saves exact reading points without publishing chat changes", () => {
  const { sync, posted, saved, watch, frame, apply } = fixture();
  const reading = (order: number, viewportOffset: number) =>
    ({
      target: { kind: "anchor", entry: row(order).entry.entry, utf8Offset: order },
      viewportOffset,
      followsLatest: false,
    }) as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1), body(2)), 100);
    apply("chat");
    let notifications = 0;
    const stopListening = sync.listen("chat", () => ++notifications);
    try {
      // Detaching is observable, but a wheel step within the same board is not.
      sync.recordPosition("chat", reading(1, 24));
      assert.ok(notifications > 0);
      assert.equal(sync.read("chat").position.followsLatest, false);
      sync.receive(
        "transcriptSnapshot",
        { ...board(frame(1), body(1), body(2)), anchor: reading(1, 24).target },
        100,
      );
      apply("chat");
      notifications = 0;
      const observable = sync.read("chat");
      const watchCount = posted.length;
      for (let index = 0; index < 12; index++)
        sync.recordPosition("chat", reading(index < 6 ? 1 : 2, 23 - index));
      assert.equal(notifications, 0);
      assert.equal(sync.read("chat"), observable);
      assert.equal(posted.length, watchCount);
      const final = reading(2, 12);
      assert.deepEqual(sync.readingPosition("chat"), final);
      sync.select({ session: "other", stream: "stream" });
      assert.deepEqual(
        saved.get("chat"),
        final,
        "switching flushes the exact latest anchor and offset",
      );
      sync.select({ session: "chat", stream: "stream" });
      assert.deepEqual(watch().target, final.target, "a warm reopen uses the exact latest anchor");
      assert.deepEqual(sync.readingPosition("chat"), final);
      const retained = sync.read("chat").ready?.window;
      assert.ok(retained);
      assert.equal(sync.canApply("chat", retained), true);
      sync.setPosition("chat", reading(3, 12), false);
      assert.equal(sync.canApply("chat", retained), false, "the board does not cover row three");
      sync.setPosition("chat", final, false);
      for (const session of ["one", "two", "three", "four"])
        sync.select({ session, stream: "stream" });
      sync.select({ session: "chat", stream: "stream" });
      assert.deepEqual(
        sync.read("chat").position,
        final,
        "cold reopen restores the exact saved offset",
      );
      sync.seek("chat", { kind: "tail" });
      assert.equal(sync.read("chat").position, followLatest);
      assert.equal(watch().target.kind, "tail");
    } finally {
      stopListening();
    }
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("an initial watch restores the saved anchor and holds early frames until registration", (t) => {
  const { sync, posted, saved, frame, apply } = fixture();
  const session = "chat";
  const stream = "stream";
  const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  saved.set(session, { target: anchor, viewportOffset: 12, followsLatest: false });
  sync.select({ session, stream: null });
  t.after(() => sync.select({ session: null, stream: null }));
  sync.enableRowSplices(stream);
  const initial = sync.prepareInitialWatch(stream, [session], t.signal);
  assert.ok(initial);
  assert.equal(initial.rowSplices, true);
  assert.deepEqual(initial.target, anchor);
  sync.select({ session, stream, registered: false });
  sync.receive("transcriptSnapshot", { ...board(frame(1, initial), body(1)), anchor }, 100);
  const delta = { ...frame(2, initial), window: null, partCount: 2 };
  sync.receive("transcriptDelta", { ...delta, partIndex: 0 }, 100);
  assert.equal(sync.read(session).staging, null);
  assert.equal(sync.read(session).sessionFacts, "unconfirmed");
  sync.select({ session, stream });
  sync.receive("transcriptDelta", { ...delta, partIndex: 1 }, 100);
  apply(session);
  assert.equal(sync.read(session).ready?.cursor.sequence, 2);
  assert.equal(sync.read(session).position.viewportOffset, 12);
  assert.deepEqual(posted, []);
});

void test("an early missing-anchor reset waits for registration before repairing the target", (t) => {
  const { sync, saved, frame, watch, posted } = fixture();
  const session = "chat";
  const stream = "stream";
  const target = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  saved.set(session, { target, viewportOffset: 12, followsLatest: false });
  sync.select({ session, stream, registered: false });
  t.after(() => sync.select({ session: null, stream: null }));
  const initial = sync.prepareInitialWatch(stream, [session], t.signal);
  assert.ok(initial);
  sync.receive("transcriptReset", { ...frame(1, initial), reason: "targetUnavailable" }, 100);
  assert.deepEqual(posted, []);
  sync.select({ session, stream });
  assert.equal(posted.length, 1);
  assert.deepEqual(watch().target, { kind: "fraction", fraction: 1 });
  assert.equal(sync.read(session).position.followsLatest, false);
});

for (const change of ["switch back", "pause", "seek", "reset", "reconnect"] as const) {
  void test(`an initial watch cannot replace a newer selection or target: ${change}`, (t) => {
    const { sync, watch, frame } = fixture();
    const session = "chat";
    const stream = "stream";
    const pending = { session, stream, registered: false };
    sync.select(pending);
    t.after(() => sync.select({ session: null, stream: null }));
    const initial = sync.prepareInitialWatch(stream, [session], t.signal);
    assert.ok(initial);
    sync.receive("transcriptSnapshot", frame(1, initial), 100);
    if (change === "switch back") {
      sync.select({ ...pending, session: "other" });
      sync.select(pending);
    } else if (change === "pause") sync.select({ ...pending, paused: true });
    else if (change === "seek") sync.seek(session, { kind: "fraction", fraction: 0 });
    else if (change === "reset")
      sync.receive("transcriptReset", { ...frame(2, initial), reason: "historyChanged" }, 100);
    sync.select({ session, stream: change === "reconnect" ? "new" : stream });
    assert.ok(watch().command > initial.command);
    assert.equal(watch().target.kind, change === "seek" ? "fraction" : "tail");
    sync.receive("transcriptSnapshot", frame(1, initial), 100);
    assert.equal(sync.read(session).staging, null);
  });
}

void test("Transcript watches supersede held posts and clear with increasing commands", async () => {
  let rejectFirst!: (error: Error) => void;
  const held = new Promise<void>((_resolve, reject) => {
    rejectFirst = reject;
  });
  let calls = 0;
  const { sync, posted, watch, frame, apply, settled } = fixture(() =>
    ++calls === 1 ? held : Promise.resolve(),
  );
  try {
    sync.select({ session: "first", stream: "stream" });
    const first = watch();
    assert.equal(first.version, 4);
    assert.ok(Number.isSafeInteger(first.command) && first.command > 0);
    sync.select({ session: "second", stream: "stream" });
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
    sync.select({ session: null, stream: "stream" });
    const clear = posted.at(-1)!;
    assert.deepEqual(Object.keys(clear).sort(), ["command", "version"]);
    assert.equal(clear.version, 4);
    assert.ok(clear.command > second.command);
    sync.select({ session: "second", stream: "stream" });
    const current = watch();
    sync.select({ session: "second", stream: null });
    assert.equal(posted.at(-1), current, "a dropped stream needs no clear request");
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("only the current pending navigation owns the explicit scroll destination", () => {
  const { sync, posted, frame, watch, apply } = fixture();
  const home = { kind: "fraction", fraction: 0 } as const;
  const tail = { kind: "tail" } as const;
  try {
    sync.select({ session: "chat", stream: "stream", registered: false });
    sync.seek("chat", home);
    assert.equal(posted.length, 0, "the seek waits for registration");
    sync.select({ session: "chat", stream: "stream" });
    const superseded = watch();
    assert.deepEqual(superseded.target, home);

    sync.toggleFold("chat", row(1).entry.entry, 32);
    const fold = watch();
    assert.ok(fold.command > superseded.command);
    assert.equal(fold.target.kind, "anchor", "fold replaces the navigation watch");
    sync.receive("transcriptSnapshot", frame(1, superseded), 100);
    assert.equal(sync.read("chat").staging, null);

    sync.seek("chat", home);
    assert.deepEqual(watch().target, home);
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const live = sync.read("chat").ready;
    assert.ok(live);

    sync.seek("chat", tail);
    assert.deepEqual(watch().target, tail);
    sync.receive("transcriptSnapshot", frame(1), 100);
    assert.equal(sync.read("chat").current, false, "receipt is not yet an applied position");
    const candidate = sync.read("chat").staging?.window;
    assert.ok(candidate);
    sync.seek("chat", home);
    assert.deepEqual(watch().target, home);
    sync.apply("chat", candidate);
    assert.equal(sync.canApply("chat", candidate), false);
    assert.equal(
      sync.read("chat").ready,
      live,
      "a superseded candidate leaves the live board intact",
    );
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    assert.equal(sync.read("chat").current, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript repeated fold changes supersede a pending watch of the same anchor", () => {
  const { sync, watch } = fixture();
  const entry = { entryId: "tool", executionId: "turn", kind: "tool", historyRevision: 0 } as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.toggleFold("chat", entry, 32);
    const opening = watch();
    assert.deepEqual(opening.openWork, [entry.executionId]);
    sync.toggleFold("chat", entry, 32);
    assert.deepEqual(watch().target, opening.target);
    assert.ok(watch().command > opening.command);
    assert.deepEqual(watch().openWork, []);
    assert.equal(sync.read("chat").position.viewportOffset, 32);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("fold state survives transcript eviction and is forgotten with the chat", () => {
  const { sync, watch } = fixture();
  const entry = { entryId: "tool", executionId: "turn", kind: "tool", historyRevision: 0 } as const;
  const evictAndReturn = () => {
    for (let index = 0; index < 20; index++)
      sync.select({ session: `other-${index}`, stream: "stream" });
    assert.equal(sync.read("chat").foldGeneration, 0, "the chat view was evicted");
    sync.select({ session: "chat", stream: "stream" });
  };
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.toggleFold("chat", entry, 32);
    evictAndReturn();
    assert.deepEqual(watch().openWork, [entry.executionId]);
    assert.equal(watch().foldGeneration, 1);
    assert.ok(sync.read("chat").openWork.has(entry.executionId));

    for (let index = 0; index < 129; index++) {
      const id = `neighbor-${index}`;
      sync.select({ session: id, stream: "stream" });
      sync.toggleFold(id, entry, 32);
    }
    sync.select({ session: "chat", stream: "stream" });
    assert.deepEqual(watch().openWork, [entry.executionId], "other tabs must not evict fold state");

    sync.toggleFold("chat", entry, 32);
    evictAndReturn();
    assert.equal(watch().openWork, undefined, "closed work returns to the default after eviction");
    assert.equal(watch().foldGeneration, undefined);
    assert.equal(sync.read("chat").openWork.size, 0);

    sync.forget("chat");
    sync.select({ session: "chat", stream: "stream" });
    assert.equal(watch().openWork, undefined);
    assert.equal(watch().foldGeneration, undefined);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("forgetting a root also forgets its child fold states", () => {
  const { sync, watch } = fixture();
  const entry = { entryId: "tool", executionId: "turn", kind: "tool", historyRevision: 0 } as const;
  try {
    sync.select({ session: "child", stream: "stream", root: "root" });
    sync.toggleFold("child", entry, 32);
    sync.select({ session: "other", stream: "stream" });
    sync.forget("root");
    sync.select({ session: "child", stream: "stream", root: "root" });
    assert.equal(watch().openWork, undefined);
    assert.equal(sync.read("child").openWork.size, 0);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("forgetting reading state leaves the displayed board in place for handoff", () => {
  const { sync, watch, frame, apply } = fixture();
  const entry = { entryId: "tool", executionId: "turn", kind: "tool", historyRevision: 0 } as const;
  try {
    sync.select({ session: "child", stream: "stream", root: "root" });
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("child");
    sync.toggleFold("child", entry, 32);
    const board = sync.read("child").ready;
    sync.forgetReadingState("root");
    assert.equal(sync.read("child").ready, board);
    assert.equal(sync.read("child").openWork.size, 0);
    sync.select({ session: "other", stream: "stream" });
    sync.select({ session: "child", stream: "stream", root: "root" });
    assert.equal(watch().openWork, undefined);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("folding below the reading point preserves the preceding anchor", () => {
  const { sync, watch } = fixture();
  const turn = { executionId: "turn", historyRevision: 0 };
  const entry = { ...turn, entryId: "tool", kind: "tool" } as const;
  const target = {
    kind: "anchor",
    entry: { ...turn, entryId: "user", kind: "user" },
    utf8Offset: 8,
  } as const;
  const reading = { target, viewportOffset: -4, followsLatest: false };
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.toggleFold("chat", entry, 75, reading);
    assert.deepEqual(watch().target, target);
    assert.deepEqual(watch().openWork, [entry.executionId]);
    assert.deepEqual(sync.read("chat").position, reading);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript preserves a detached reading point across revision changes", () => {
  const { sync, frame, watch } = fixture();
  const anchor = {
    kind: "anchor",
    entry: { entryId: "old", executionId: "turn", kind: "user", historyRevision: 0 },
    utf8Offset: 0,
  } as const;
  try {
    sync.select({ session: "chat", stream: null });
    sync.setPosition("chat", { followsLatest: false, target: anchor, viewportOffset: 24 });
    sync.select({ session: "chat", stream: "stream" });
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
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript multipart frames are atomic and duplicate batches cannot advance placement", () => {
  const { sync, frame, apply } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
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
    sync.select({ session: null, stream: null });
  }
});

void test("metadata can update an established transcript but cannot replace its first window", () => {
  const { sync, watch, frame, apply } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
    const first = watch();
    sync.receive("transcriptSnapshot", { ...frame(1), window: null }, 100);
    assert.notEqual(watch(), first);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready, null);

    sync.receive("transcriptSnapshot", frame(1), 100);
    const window = apply("chat");
    sync.receive("transcriptDelta", { ...frame(2), window: null }, 100);
    assert.equal(sync.read("chat").ready?.window, window);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 2);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

function draft(callId: string): ToolDraft {
  return {
    session: "chat",
    boot: "boot",
    version: 1,
    executionId: "execution",
    requestId: "request",
    callId,
    entryId: `entry-${callId}`,
    name: "read",
    order: 0,
    state: "drafted",
    argumentBytes: 1,
    head: "{",
    tail: "",
  };
}

void test("a tool draft does not hide cached messages or confirm a revisited chat", (t) => {
  const { sync, frame, apply } = fixture();
  t.after(() => sync.select({ session: null, stream: null }));
  sync.select({ session: "chat", stream: "stream" });
  sync.receive("transcriptSnapshot", { ...board(frame(1), body(1)), drafts: [draft("tool")] }, 100);
  const cached = apply("chat");
  sync.select({ session: "other", stream: "stream" });
  sync.select({ session: "chat", stream: "stream" });
  assert.equal(sync.canApply("chat", cached), true);
  sync.apply("chat", cached);
  assert.equal(sync.read("chat").sessionFacts, "unconfirmed");
  assert.equal(sync.read("chat").current, false);
});

void test("transcript draft updates preserve omitted and null values but apply empty multipart drafts", () => {
  const { sync, frame, apply } = fixture();
  const first = draft("first");
  const second = draft("second");
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", { ...frame(1), drafts: [first] }, 100);
    apply("chat");

    sync.receive("transcriptDelta", { ...frame(2), window: null }, 100);
    assert.deepEqual(sync.read("chat").ready?.drafts, [first]);
    sync.receive("transcriptDelta", { ...frame(3), window: null, drafts: null }, 100);
    assert.deepEqual(sync.read("chat").ready?.drafts, [first]);

    const batch = frame(4);
    sync.receive(
      "transcriptDelta",
      { ...batch, window: null, partIndex: 0, partCount: 2, drafts: [] },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.drafts, [first]);
    sync.receive(
      "transcriptDelta",
      { ...batch, window: null, partIndex: 1, partCount: 2, drafts: [second] },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.drafts, [second]);

    const unchangedBatch = frame(5);
    sync.receive(
      "transcriptDelta",
      { ...unchangedBatch, window: null, partIndex: 0, partCount: 2, drafts: null },
      100,
    );
    sync.receive(
      "transcriptDelta",
      { ...unchangedBatch, window: null, partIndex: 1, partCount: 2 },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.drafts, [second]);

    const emptyBatch = frame(6);
    sync.receive(
      "transcriptDelta",
      { ...emptyBatch, window: null, partIndex: 0, partCount: 2, drafts: [] },
      100,
    );
    sync.receive(
      "transcriptDelta",
      { ...emptyBatch, window: null, partIndex: 1, partCount: 2, drafts: null },
      100,
    );
    assert.deepEqual(sync.read("chat").ready?.drafts, []);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript gap or wrong splice base repairs from a fresh watch without applying the delta", async () => {
  for (const delta of [
    { sequence: 3, baseSequence: 1 },
    { sequence: 2, baseSequence: 0 },
  ]) {
    const { sync, watch, frame, apply, settled } = fixture();
    try {
      sync.select({ session: "chat", stream: "stream" });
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
      sync.select({ session: null, stream: null });
    }
  }
});

void test("Transcript heartbeat watermark mismatch retains rows but requires fresh facts", async () => {
  const { sync, watch, frame, apply, settled } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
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
    assert.equal(sync.read("chat").sessionFacts, "unconfirmed");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    assert.equal(sync.read("chat").sessionFacts, "confirmed");
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("same-session watch replacement keeps applied facts, not viewport readiness", () => {
  const { sync, frame, apply } = fixture();
  const initial = snapshot({ sessionId: "chat", historyRevision: 0 });
  const metadata = { snapshotVersion: 4, questionsVersion: 2 };
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", { ...frame(1), ...metadata, snapshot: initial }, 100);
    apply("chat");
    const { ready } = sync.read("chat");
    assert.ok(ready);
    assert.equal(sync.read("chat").sessionFacts, "confirmed");

    sync.seek("chat", { kind: "tail" });
    assert.equal(
      sync.read("chat").current,
      false,
      "the explicit destination still needs measurement",
    );
    assert.equal(sync.read("chat").sessionFacts, "confirmed");
    assert.equal(
      sync.read("chat").ready,
      ready,
      "the same applied snapshot and order stay available",
    );
    const changed = { ...initial, contextUsage: { source: "measured", usedTokens: 1200 } } as const;
    sync.receive(
      "transcriptSnapshot",
      { ...frame(1), ...metadata, epoch: "replacement", snapshot: changed },
      100,
    );
    assert.equal(sync.read("chat").ready, ready, "received facts are not yet applied");
    apply("chat");
    const next = sync.read("chat").ready;
    assert.equal(
      next?.snapshot,
      changed,
      "changed snapshot contents are not deduplicated by version",
    );
    assert.equal(next?.snapshotNotice, ready.snapshotNotice);
    assert.equal(next?.questionsNotice, ready.questionsNotice);
    assert.ok(
      next && next.snapshotOrder > ready.snapshotOrder,
      "only an applied replacement contributes a new snapshot observation",
    );

    sync.receive(
      "transcriptDelta",
      { ...frame(2), ...metadata, epoch: "replacement", window: null, snapshotVersion: 5 },
      100,
    );
    assert.notEqual(sync.read("chat").ready?.snapshotNotice, ready.snapshotNotice);
    assert.equal(sync.read("chat").ready?.questionsNotice, ready.questionsNotice);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("a newer history fences the older applied snapshot until the new board applies", () => {
  const { sync, frame, apply } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const retained = sync.read("chat").ready;
    assert.ok(retained?.window);
    sync.seek("chat", { kind: "tail" });
    const revised = frame(1);
    assert.ok(revised.window);
    sync.receive(
      "transcriptSnapshot",
      {
        ...revised,
        historyRevision: 1,
        window: { ...revised.window, state: { ...revised.window.state, historyRevision: 1 } },
      },
      100,
    );
    assert.equal(sync.read("chat").ready, retained);
    assert.equal(sync.read("chat").sessionFacts, "unconfirmed");
    sync.apply("chat", retained.window);
    assert.equal(sync.read("chat").sessionFacts, "unconfirmed");
    apply("chat");
    assert.equal(sync.read("chat").sessionFacts, "confirmed");
    assert.equal(sync.read("chat").ready?.cursor.historyRevision, 1);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("retained invalidation and access failure fence applied facts", async () => {
  let denied = false;
  const { sync, frame, apply, settled } = fixture((request) =>
    denied && "session" in request
      ? Promise.reject(new RequestError(403, null))
      : Promise.resolve(),
  );
  try {
    sync.select({ session: "first", stream: "stream" });
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("first");
    sync.select({ session: "second", stream: "stream", displayed: "first" });
    sync.receive("transcriptInvalidate", { ...frame(1), invalidatedSessions: ["first"] }, 100);
    assert.equal(sync.read("first").ready, null);
    assert.equal(sync.read("first").sessionFacts, "unconfirmed");

    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("second");
    assert.equal(sync.read("second").sessionFacts, "confirmed");

    denied = true;
    sync.seek("second", { kind: "tail" });
    await settled();
    assert.equal(sync.read("second").ready, null);
    assert.equal(sync.read("second").sessionFacts, "unconfirmed");
    assert.match(sync.read("second").error ?? "", /403/);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

const firstStamp = "A".repeat(64);
const nextStamp = "B".repeat(64);

type WindowPart = NonNullable<TranscriptFrame["window"]>;

function board(frame: TranscriptFrame, ...blocks: WindowPart["blocks"]) {
  assert.ok(frame.window);
  return {
    ...frame,
    rowStamp: firstStamp,
    window: {
      ...frame.window,
      state: { ...frame.window.state, entryCount: blocks.length, totalWeight: blocks.length },
      blocks,
      blockCount: blocks.length,
      rows: blocks.map((_, index) => row(index + 1)),
    },
  };
}

void test("Seeking a pane that no longer owns the watch leaves its reading position intact", () => {
  const { sync, watch, saved } = fixture();
  const previous: TranscriptPosition = {
    followsLatest: false,
    target: { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 },
    viewportOffset: 12,
  };
  try {
    sync.select({ session: "first", stream: "stream" });
    sync.setPosition("first", previous);
    sync.select({ session: "second", stream: "stream", displayed: "first" });
    const pending = watch();
    sync.seek("first", { kind: "tail" });
    assert.equal(watch(), pending);
    sync.select({ session: "first", stream: "stream", displayed: "second" });
    assert.deepEqual(watch().target, previous.target);
    assert.deepEqual(saved.get("first"), previous);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript handoff holds only the displayed facts and confirms revisits atomically", () => {
  const { sync, frame, watch, apply } = fixture();
  const block = body(1);
  try {
    sync.select({ session: "first", stream: "stream" });
    const first = watch();
    sync.receive("transcriptSnapshot", board(frame(1), block), 100);
    apply("first");
    const retained = sync.read("first").ready?.window;
    assert.ok(retained);
    sync.select({ session: "second", stream: "stream", displayed: "first", registered: false });
    assert.equal(sync.read("first").sessionFacts, "held");
    assert.equal(sync.read("second").sessionFacts, "unconfirmed");
    sync.receive("transcriptSnapshot", frame(1, first), 100);
    assert.equal(sync.read("first").ready?.window, retained);
    assert.equal(sync.read("first").sessionFacts, "held");
    sync.select({ session: "second", stream: null, displayed: "first" });
    assert.equal(sync.read("first").sessionFacts, "unconfirmed", "disconnect ends the hold");

    sync.select({ session: "second", stream: "resumed", displayed: "first" });
    assert.equal(watch().retainedBlocks, undefined, "different sessions cannot share client pins");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("second");
    sync.select({ session: "second", stream: "resumed", displayed: "second" });
    sync.select({ session: "first", stream: "resumed", displayed: "second" });
    assert.equal(sync.read("second").sessionFacts, "held");
    assert.equal(sync.read("first").ready?.window, retained);
    assert.equal(sync.read("first").current, false);
    assert.equal(sync.canApply("first", retained), true);
    sync.apply("first", retained);
    sync.select({ session: "first", stream: "resumed", displayed: "first" });
    assert.equal(sync.read("first").current, false, "local layout cannot confirm freshness");
    assert.equal(sync.read("first").sessionFacts, "unconfirmed");
    assert.equal(
      sync.read("second").sessionFacts,
      "unconfirmed",
      "revealing another chat ends the hold",
    );
    assert.deepEqual(watch().retainedBlocks, {
      historyRevision: 0,
      formatterVersion: 2,
      blocks: [version(block)],
    });
    const fresh = { ...board(frame(1), version(block)), epoch: "fresh" };
    sync.receive("transcriptSnapshot", { ...fresh, partIndex: 0, partCount: 2 }, 100);
    assert.equal(sync.read("first").current, false);
    sync.receive(
      "transcriptSnapshot",
      {
        ...fresh,
        partIndex: 1,
        partCount: 2,
        window: { ...fresh.window, rows: [], blocks: [] },
      },
      100,
    );
    assert.equal(sync.read("first").ready?.cursor.epoch, "fresh");
    assert.equal(sync.read("first").ready?.window, retained, "unchanged layout needs no restaging");
    assert.equal(sync.read("first").staging, null);
    assert.equal(sync.read("first").current, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("an explicit jump to latest measures its position even with the same blocks", () => {
  const { sync, frame, watch, apply } = fixture();
  const block = body(1);
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), block), 100);
    apply("chat");
    const before = sync.read("chat").ready?.window;
    assert.ok(before);

    sync.setPosition(
      "chat",
      {
        target: { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 },
        viewportOffset: 40,
        followsLatest: false,
      },
      false,
    );
    sync.seek("chat", { kind: "tail" });
    assert.equal(watch().target.kind, "tail");
    sync.receive("transcriptSnapshot", board(frame(1), version(block)), 100);
    const staged = sync.read("chat").staging?.window;
    assert.ok(staged);
    assert.notEqual(staged, before);
    assert.equal(staged.blocks[0], before.blocks[0]);
    assert.equal(sync.read("chat").seekingLatest, true);

    apply("chat");
    assert.equal(sync.read("chat").seekingLatest, false);
    assert.equal(sync.read("chat").position, followLatest);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript stages fresh row facts and misses together, preserving exact reused bodies", () => {
  const { sync, frame, apply } = fixture();
  const block = body(1);
  const miss = body(2, "new");
  try {
    sync.select({ session: "chat", stream: "one" });
    sync.receive("transcriptSnapshot", board(frame(1), block, body(2)), 100);
    apply("chat");
    const retained = sync.read("chat").ready;
    sync.select({ session: "chat", stream: "two" });
    const update = board(frame(1), version(block), miss);
    sync.receive("transcriptSnapshot", { ...update, rowStamp: nextStamp }, 100);
    assert.equal(sync.read("chat").ready, retained);
    assert.equal(sync.read("chat").staging?.window?.blocks[0], block);
    assert.equal(sync.read("chat").staging?.window?.blocks[1], miss);
    assert.ok((sync.read("chat").staging?.bytes ?? 0) > 100 * 6, "charge reused body bytes");
    apply("chat");
    assert.equal(sync.read("chat").current, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript rejects missing, stale and unadvertised references and retries once body-only", () => {
  for (const variant of ["unknown", "stamp", "formatter", "revision"] as const) {
    const { sync, watch, frame, apply } = fixture();
    const block = body(1);
    try {
      sync.select({ session: "chat", stream: "one" });
      sync.receive("transcriptSnapshot", board(frame(1), block), 100);
      apply("chat");
      sync.select({ session: "chat", stream: "two" });
      const request = watch();
      const hit = variant === "unknown" ? body(2) : variant === "stamp" ? body(1, "wrong") : block;
      const next = board(frame(1), version(hit));
      const formatterVersion = variant === "formatter" ? 3 : next.formatterVersion;
      const historyRevision = variant === "revision" ? 1 : next.historyRevision;
      sync.receive(
        "transcriptSnapshot",
        {
          ...next,
          formatterVersion,
          historyRevision,
          window: {
            ...next.window,
            formatterVersion,
            state: { ...next.window.state, historyRevision },
          },
        },
        100,
      );
      assert.notEqual(watch().requestId, request.requestId, variant);
      assert.equal(watch().retainedBlocks, undefined, variant);
      assert.equal(sync.read("chat").staging, null, variant);
      assert.equal(sync.read("chat").current, false, variant);
      const repair = watch();
      sync.receive("transcriptSnapshot", board(frame(1), version(block)), 100);
      assert.equal(watch().requestId, repair.requestId, variant);
      assert.match(sync.read("chat").error ?? "", /exact transcript block body/, variant);
    } finally {
      sync.select({ session: null, stream: null });
    }
  }
});

void test("Transcript failed retained layout waits for and measures the authoritative board", () => {
  const { sync, frame, watch, apply } = fixture();
  const block = body(1);
  try {
    sync.select({ session: "chat", stream: "one" });
    sync.receive("transcriptSnapshot", board(frame(1), block), 100);
    apply("chat");
    const retained = sync.read("chat").ready?.window;
    assert.ok(retained);
    sync.select({ session: "chat", stream: "two" });
    const request = watch();
    sync.failLayout("chat", retained);
    assert.equal(sync.canApply("chat", retained), false);
    assert.equal(sync.read("chat").error, null);
    assert.equal(watch(), request);
    sync.receive("transcriptSnapshot", board(frame(1), version(block)), 100);
    assert.notEqual(sync.read("chat").staging?.window, retained);
    apply("chat");
    assert.equal(sync.read("chat").current, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("twenty small chats stay warm and a revisit refreshes eviction order", (t) => {
  const { sync, frame, watch, apply } = fixture();
  t.after(() => sync.select({ session: null, stream: null }));
  for (let index = 0; index < 20; index++) {
    const session = `chat-${index}`;
    sync.select({ session, stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1, session)), 42_000);
    apply(session);
  }

  sync.select({ session: "chat-0", stream: "stream" });
  assert.deepEqual(watch().retainedBlocks?.blocks, [version(body(1, "chat-0"))]);
  assert.equal(sync.read("chat-0").current, false);
  sync.select({ session: "next", stream: "stream" });
  assert.ok(sync.read("chat-0").ready);
  assert.equal(sync.read("chat-1").ready, null);
});

void test("transcript byte budgets evict old bodies before the chat count limit", () => {
  const { sync, posted, frame, watch, apply } = fixture();
  try {
    // Each board costs 2.25 MiB: five fit while visible, one while hidden.
    for (const id of ["oldest", "old", "third", "fourth", "fifth", "recent"]) {
      sync.select({ session: id, stream: "stream" });
      const fresh = board(frame(1), body(1));
      for (let index = 0; index < 8; index++) {
        sync.receive(
          "transcriptSnapshot",
          {
            ...fresh,
            partIndex: index,
            partCount: 8,
            window: index === 0 ? fresh.window : { ...fresh.window, blocks: [], rows: [] },
          },
          48 * 1024,
        );
      }
      apply(id);
    }
    assert.equal(sync.read("oldest").ready, null);
    assert.ok(sync.read("old").ready);
    const current = watch();
    sync.select({ session: "recent", stream: "stream", displayed: "recent", paused: true });
    assert.equal(posted.at(-1), current, "hiding already unregisters the entire chat");
    assert.equal(sync.read("old").ready, null);
    assert.ok(sync.read("recent").ready);
    assert.equal(sync.read("recent").current, false);
    sync.select({ session: "old", stream: "resumed", displayed: "recent" });
    assert.equal(watch().retainedBlocks, undefined);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("row splices replace mutable facts independently of blocks and reject a bad base range", () => {
  const { sync, frame, apply, watch } = fixture();
  try {
    sync.enableRowSplices("stream");
    sync.select({ session: "chat", stream: "stream" });
    const first = board(frame(1), body(1), body(2), body(3));
    sync.receive("transcriptSnapshot", first, 100);
    apply("chat");
    const request = watch();
    assert.equal(request.rowSplices, true);
    const changed = { ...row(2), preparationInWork: ["tools"] };
    const delta = {
      ...frame(2),
      replaceRange: { start: 3, deleteCount: 0 },
      window: {
        ...first.window,
        blocks: [],
        rows: [changed],
        rowRange: { start: 1, deleteCount: 1 },
      },
    };
    const metadata = { ...delta, window: { ...delta.window, rows: [] } };
    sync.receive("transcriptDelta", { ...metadata, partIndex: 0, partCount: 2 }, 100);
    assert.equal(sync.read("chat").staging, null);
    sync.receive("transcriptDelta", { ...delta, partIndex: 1, partCount: 2 }, 100);
    apply("chat");
    const updated = sync.read("chat").ready?.window;
    assert.deepEqual(updated?.rows, [row(1), changed, row(3)]);
    assert.equal(updated?.rows[0], first.window.rows[0]);
    assert.equal(watch(), request);
    const window = { ...delta.window, rowRange: { start: 3, deleteCount: 1 } };
    sync.receive("transcriptDelta", { ...delta, sequence: 3, baseSequence: 2, window }, 100);
    assert.notEqual(watch(), request);
    assert.equal(sync.read("chat").ready?.window, updated);
    sync.select({ session: "chat", stream: "older-host" });
    assert.ok(!("rowSplices" in watch()));
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("Transcript admission counts shared warm and spliced bodies once but retains their settled cost", () => {
  const { sync, frame, apply, watch } = fixture();
  const source = { start: 0, end: 1_300_000 };
  const block = {
    ...body(1),
    kind: "markdown" as const,
    markdown: {
      id: "markdown-1",
      representationVersion: 1,
      identity: { entryId: "entry-1", messageId: "message-1", entryOrder: 1 },
      order: 1,
      kind: "markdown" as const,
      source,
      contentStamp: "stable",
      geometry: { textUtf8Bytes: source.end, lineBreaks: 0 },
      contexts: [],
      text: [],
      values: [{ context: 0, kind: "title" as const, text: "x".repeat(source.end), source }],
    },
  };
  const receiveParts = (event: "transcriptSnapshot", value: ReturnType<typeof board>) => {
    for (let index = 0; index < 15; index++)
      sync.receive(
        event,
        {
          ...value,
          partIndex: index,
          partCount: 15,
          window: index ? { ...value.window, blocks: [], rows: [] } : value.window,
        },
        48 * 1024,
      );
  };
  try {
    sync.select({ session: "chat", stream: "one" });
    receiveParts("transcriptSnapshot", board(frame(1), block));
    apply("chat");
    sync.select({ session: "chat", stream: "two" });
    receiveParts("transcriptSnapshot", { ...board(frame(1), version(block)), rowStamp: nextStamp });
    assert.ok(sync.read("chat").staging);
    const request = watch();
    const delta = { ...board(frame(2)), replaceRange: { start: 1, deleteCount: 0 } };
    delta.window = { ...delta.window, blockCount: 1, rows: [row(1)] };
    sync.receive("transcriptDelta", delta, 100);
    assert.equal(watch(), request, "shared splice bodies must not trigger a repair");
    apply("chat");
    const staged = sync.read("chat").staging;
    assert.equal(staged?.window?.blocks[0], block);
    assert.ok((staged?.bytes ?? 0) > 2_600_000, "the copied-out splice keeps its own estimate");
    apply("chat");
    assert.ok((sync.read("chat").ready?.bytes ?? 0) > 2_600_000);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("underfilled seek reprojects its measured edge without replacing the visible board", () => {
  const { sync, frame, watch, apply } = fixture();
  const target = { kind: "anchor", entry: row(3).entry.entry, utf8Offset: 0 } as const;
  const placement = { target, viewportOffset: 38, followsLatest: false };
  const fraction = { kind: "fraction", fraction: 0.5 } as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const visible = sync.read("chat").ready;
    sync.seek("chat", fraction);
    const seek = board(frame(1), body(3));
    sync.receive(
      "transcriptSnapshot",
      {
        ...seek,
        anchor: target,
        beforeCursor: "before-3",
        window: { ...seek.window, hasBefore: true, rows: [row(3)] },
      },
      100,
    );
    const incomplete = sync.read("chat").staging?.window;
    assert.ok(incomplete);
    sync.failLayout("chat", incomplete, {
      direction: "before",
      placement,
      extraBlocks: 12,
      beforeBlocks: 0,
    });
    assert.equal(sync.read("chat").ready, visible);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").error, null);
    assert.deepEqual(watch().target, target);
    assert.deepEqual(watch().coverage, { maximumBlocks: 13, beforeBlocks: 12 });

    const expanded = board(frame(1), body(1), body(2), body(3));
    sync.receive("transcriptSnapshot", { ...expanded, anchor: target }, 100);
    assert.equal(sync.read("chat").ready, visible);
    assert.deepEqual(sync.read("chat").staging?.target, fraction);
    assert.deepEqual(sync.read("chat").staging?.placement, placement);
    apply("chat");
    assert.equal(sync.read("chat").current, true);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("a reconnect retries the destination, not the intermediate coverage anchor", () => {
  const { sync, frame, watch } = fixture();
  const destination = { kind: "fraction", fraction: 0.5 } as const;
  const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.seek("chat", destination);
    sync.receive("transcriptSnapshot", { ...board(frame(1), body(1)), anchor }, 100);
    const window = sync.read("chat").staging?.window;
    assert.ok(window);
    sync.failLayout("chat", window, {
      direction: "before",
      placement: { target: anchor, viewportOffset: 0, followsLatest: false },
      extraBlocks: 4,
      beforeBlocks: 0,
    });
    assert.equal(watch().target, anchor);
    sync.select({ session: "chat", stream: null });
    sync.select({ session: "chat", stream: "new-stream" });
    assert.equal(watch().target, destination);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("an overlapping history watch survives scrolling but not an explicit seek", () => {
  const { sync, frame, watch, apply } = fixture();
  const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  const reading = { target: anchor, viewportOffset: 20, followsLatest: false };
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.setPosition("chat", reading, false);
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const displayed = sync.read("chat").ready?.window;
    assert.ok(displayed);

    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(20, "before")!);
    assert.equal(sync.read("chat").loadingAdjacent, "before");
    const adjacent = watch();
    assert.equal(adjacent.target, anchor);
    assert.deepEqual(adjacent.coverage, { maximumBlocks: 60, beforeBlocks: 20 });
    const moved = { ...anchor, utf8Offset: 1 };
    sync.recordPosition("chat", { ...reading, target: moved });
    sync.loadAdjacent("chat", displayed, moved, adjacentCoverage(20, "before")!);
    assert.equal(watch(), adjacent);

    const destination = { kind: "fraction", fraction: 0 } as const;
    sync.seek("chat", destination);
    assert.equal(sync.read("chat").loadingAdjacent, null);
    sync.loadAdjacent("chat", displayed, moved, adjacentCoverage(20, "before")!);
    assert.equal(watch().target, destination);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("a late reading window cannot pull the reader back to its original anchor", () => {
  const reading = (entryOrder: number) =>
    ({
      target: { kind: "anchor", entry: row(entryOrder).entry.entry, utf8Offset: 0 },
      viewportOffset: 20,
      followsLatest: false,
    }) as const;
  for (const phase of ["leaving latest", "paging", "staged"]) {
    const { sync, frame, watch, apply } = fixture();
    const edge = reading(2);
    const reversed = reading(1);
    try {
      sync.select({ session: "chat", stream: "stream" });
      sync.receive("transcriptSnapshot", board(frame(1), body(1), body(2)), 100);
      apply("chat");
      const displayed = sync.read("chat").ready?.window;
      assert.ok(displayed);
      if (phase === "leaving latest") sync.recordPosition("chat", edge);
      else {
        sync.setPosition("chat", edge, false);
        sync.loadAdjacent("chat", displayed, edge.target, adjacentCoverage(10, "after")!);
      }
      const pending = watch();
      const projected = board(frame(1), body(2));
      const offer = {
        ...projected,
        anchor: edge.target,
        window: { ...projected.window, rows: [row(2)] },
      };
      if (phase === "staged") {
        sync.receive("transcriptSnapshot", offer, 100);
        assert.ok(sync.read("chat").staging?.window);
      }
      sync.recordPosition("chat", reversed);
      if (phase !== "staged") sync.receive("transcriptSnapshot", offer, 100);

      assert.equal(sync.read("chat").ready?.window, displayed);
      assert.equal(sync.read("chat").staging, null);
      assert.equal(watch().target, reversed.target);
      assert.equal(sync.read("chat").error, null);
      assert.deepEqual(watch().coverage, pending.coverage);
      if (phase !== "leaving latest") assert.equal(sync.read("chat").loadingAdjacent, "after");
    } finally {
      sync.select({ session: null, stream: null });
    }
  }
});

void test("slow transcript delivery widens reading windows until fast reads resume", (t) => {
  let now = 0;
  t.mock.method(performance, "now", () => now);
  const { sync, frame, watch, apply } = fixture();
  sync.select({ session: "chat", stream: "stream" });
  t.after(() => sync.select({ session: null, stream: null }));
  const target = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  function deliverAfter(ms: number) {
    now += ms;
    const snapshot = board(frame(1), body(1));
    const anchor = watch().target.kind === "anchor" ? target : null;
    sync.receive("transcriptSnapshot", { ...snapshot, anchor }, 100);
    return apply("chat");
  }

  assert.equal(watch().coverage, undefined);
  const tail = deliverAfter(250);
  sync.recordPosition("chat", { target, viewportOffset: -5, followsLatest: false });
  assert.equal(sync.read("chat").loadingAdjacent, "before");
  assert.deepEqual(watch().coverage, { maximumBlocks: 96, beforeBlocks: 64 });
  const selection = adjacentCoverage(20, "before", true)!;
  sync.loadAdjacent("chat", tail, target, selection);
  assert.deepEqual(watch().coverage, selection.size);

  sync.loadAdjacent("chat", deliverAfter(110), target, adjacentCoverage(10, "after")!);
  assert.deepEqual(watch().coverage, { maximumBlocks: 96, beforeBlocks: 32 });
  const compact = adjacentCoverage(10, "before")!;
  sync.loadAdjacent("chat", deliverAfter(10), target, compact);
  assert.deepEqual(watch().coverage, compact.size);
});

void test("an opposite adjacent direction supersedes a pending read at the same anchor", () => {
  const { sync, frame, watch, apply } = fixture();
  const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.setPosition("chat", { target: anchor, viewportOffset: 0, followsLatest: false }, false);
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const displayed = sync.read("chat").ready?.window;
    assert.ok(displayed);
    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(10, "before")!);
    const prior = frame(1);
    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(10, "after")!);
    assert.notEqual(watch().requestId, prior.requestId);
    assert.equal(sync.read("chat").loadingAdjacent, "after");
    sync.receive("transcriptSnapshot", { ...board(prior, body(1)), anchor }, 100);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.window, displayed);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("selection coverage reserves bounded space around the mounted slice", () => {
  for (const [direction, mountedBlocks, maximumBlocks, beforeBlocks] of [
    ["before", 20, 48, 10],
    ["before", 120, 188, 60],
    ["before", 175, 192, 9],
    ["after", 183, 191, 0],
  ] as const) {
    assert.deepEqual(adjacentCoverage(mountedBlocks, direction, true)?.size, {
      maximumBlocks,
      beforeBlocks,
    });
  }
  assert.equal(adjacentCoverage(176, "before", true), null);
  assert.equal(adjacentCoverage(184, "after", true), null);
});

void test("selection coverage upgrades an ordinary pending adjacent watch only once", () => {
  const { sync, frame, watch, apply } = fixture();
  const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.setPosition("chat", { target: anchor, viewportOffset: 0, followsLatest: false }, false);
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const displayed = sync.read("chat").ready?.window;
    assert.ok(displayed);
    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(20, "before")!);
    const ordinary = watch().requestId;
    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(20, "before", true)!);
    const selection = watch().requestId;
    assert.notEqual(selection, ordinary);
    assert.deepEqual(watch().coverage, { maximumBlocks: 48, beforeBlocks: 10 });
    sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(20, "before", true)!);
    assert.equal(watch().requestId, selection);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("adjacent direction survives coverage repair and clears when applied or failed", () => {
  for (const fail of [false, true]) {
    const { sync, frame, apply } = fixture();
    const anchor = { kind: "anchor", entry: row(1).entry.entry, utf8Offset: 0 } as const;
    const placement = { target: anchor, viewportOffset: 0, followsLatest: false };
    try {
      sync.select({ session: "chat", stream: "stream" });
      sync.setPosition("chat", placement, false);
      sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
      apply("chat");
      const displayed = sync.read("chat").ready?.window;
      assert.ok(displayed);
      sync.loadAdjacent("chat", displayed, anchor, adjacentCoverage(10, "after")!);
      sync.receive("transcriptSnapshot", { ...board(frame(1), body(1)), anchor }, 100);
      const staged = sync.read("chat").staging?.window;
      assert.ok(staged);
      sync.failLayout("chat", staged, {
        direction: "before",
        placement,
        extraBlocks: 4,
        beforeBlocks: 0,
      });
      assert.equal(sync.read("chat").loadingAdjacent, "after");
      sync.receive("transcriptSnapshot", { ...board(frame(1), body(1)), anchor }, 100);
      const repaired = sync.read("chat").staging?.window;
      assert.ok(repaired);
      if (fail) sync.failLayout("chat", repaired);
      else sync.apply("chat", repaired);
      assert.equal(sync.read("chat").loadingAdjacent, null);
    } finally {
      sync.select({ session: null, stream: null });
    }
  }
});

void test("scrolling supersedes a pending background coverage repair", () => {
  const { sync, frame, watch, apply } = fixture();
  const reading = (entryOrder: number) =>
    ({
      target: { kind: "anchor", entry: row(entryOrder).entry.entry, utf8Offset: 0 },
      viewportOffset: 0,
      followsLatest: false,
    }) as const;
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1), body(2)), 100);
    apply("chat");
    const visible = sync.read("chat").ready;
    const initial = reading(1);
    sync.setPosition("chat", initial);
    const clipped = board(frame(1), body(1));
    sync.receive("transcriptSnapshot", { ...clipped, anchor: initial.target }, 100);
    const incomplete = sync.read("chat").staging?.window;
    assert.ok(incomplete);
    sync.failLayout("chat", incomplete, {
      direction: "after",
      placement: initial,
      extraBlocks: 4,
      beforeBlocks: 0,
    });
    const repair = watch();
    assert.ok(repair.coverage);
    sync.recordPosition("chat", reading(2));
    assert.deepEqual(watch().target, reading(2).target);
    assert.equal(watch().coverage, undefined);
    sync.receive(
      "transcriptSnapshot",
      { ...board(frame(1, repair), body(1), body(2)), anchor: initial.target },
      100,
    );
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready, visible);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

void test("coverage exhaustion preserves the ready board and is distinct from a missing anchor", () => {
  const { sync, frame, watch, apply } = fixture();
  try {
    sync.select({ session: "chat", stream: "stream" });
    sync.receive("transcriptSnapshot", board(frame(1), body(1)), 100);
    apply("chat");
    const ready = sync.read("chat").ready;
    const clipped = () => {
      const offer = board(frame(1), body(2));
      sync.receive(
        "transcriptSnapshot",
        {
          ...offer,
          window: { ...offer.window, hasBefore: true, rows: [row(2)] },
        },
        100,
      );
      const window = sync.read("chat").staging?.window;
      assert.ok(window);
      return window;
    };
    const underfill = {
      direction: "before",
      placement: followLatest,
      extraBlocks: 300,
      beforeBlocks: 0,
    } as const;
    sync.seek("chat", { kind: "tail" });
    sync.failLayout("chat", clipped(), underfill);
    const request = watch();
    assert.equal(request.coverage?.maximumBlocks, 192);
    sync.failLayout("chat", clipped(), underfill);
    assert.equal(watch(), request, "a limited candidate must not start another identical watch");
    assert.equal(sync.read("chat").ready, ready);
    assert.match(sync.read("chat").error ?? "", /viewport coverage limit/);
    sync.seek("chat", { kind: "tail" });
    sync.failLayout("chat", clipped());
    assert.match(sync.read("chat").error ?? "", /position was not reached/);
  } finally {
    sync.select({ session: null, stream: null });
  }
});

function body(entryOrder: number, contentStamp = "stable"): TranscriptBlock {
  return { id: `row-${entryOrder}`, contentStamp, entryOrder, kind: "user" };
}

function version({ id, contentStamp }: TranscriptBlock) {
  return { id, contentStamp };
}

function row(entryOrder: number): TranscriptRow {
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
