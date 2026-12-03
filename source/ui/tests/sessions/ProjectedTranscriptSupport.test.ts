import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import type {
  ProjectedTranscriptBlockBody,
  ProjectedTranscriptFrame,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { fetchTranscriptSupport } from "../../sessions/transcript/ProjectedTranscriptSupport.ts";
import type { ProjectedTranscriptSync } from "../../sessions/transcript/ProjectedTranscriptSync.ts";
import { body, fixture, row } from "./ProjectedTranscriptFixture.ts";

const supportId = "962bc9f3-4e39-40a7-97f7-134ac9ce9ef7";
const placed = "c39b25f9-ae05-466a-9e08-49c8a77ae5dc";

function supportFixture() {
  const reads: { signal: AbortSignal; respond: (response: Response) => void }[] = [];
  return {
    ...fixture(
      (_stream, _requestId, _id, signal) =>
        new Promise<Response>((respond) => reads.push({ signal, respond })),
    ),
    reads,
  };
}

function supportRecord(value: string | Uint8Array) {
  const bytes = Buffer.from(typeof value === "string" ? new TextEncoder().encode(value) : value);
  const key = createHash("sha256").update(bytes).digest("hex").toUpperCase();
  const header = Buffer.alloc(68);
  header.write(key, "ascii");
  header.writeUInt32BE(bytes.byteLength, 64);
  return { key, wire: Buffer.concat([header, bytes]) };
}

function supportResponse(wire: Uint8Array, contentLength = wire.byteLength): Response {
  let offset = 0;
  return new Response(
    new ReadableStream<Uint8Array>({
      pull(controller) {
        // Split the record header at byte seven, then serve ordinary transport chunks.
        const end = Math.min(wire.length, offset + (offset === 0 ? 7 : 32 * 1024));
        if (offset === end) controller.close();
        else controller.enqueue(wire.subarray(offset, end));
        offset = end;
      },
    }),
    {
      headers: {
        "Content-Type": "application/octet-stream",
        "Content-Length": String(contentLength),
        "Cache-Control": "no-store",
      },
    },
  );
}

function markdownBody(entryOrder: number, ...keys: string[]): ProjectedTranscriptBlockBody {
  const { id } = body(entryOrder);
  const source = { start: 0, end: 12 };
  const contentStamp = keys
    .map((key) => key.slice(0, 12))
    .join("")
    .slice(0, 160);
  return {
    id,
    entryOrder,
    contentStamp,
    kind: "markdown",
    markdown: {
      id,
      representationVersion: 1,
      identity: { entryId: `entry-${entryOrder}`, messageId: `message-${entryOrder}`, entryOrder },
      kind: "markdown",
      order: entryOrder,
      source,
      contentStamp,
      geometry: { textUtf8Bytes: 12, lineBreaks: 0 },
      contexts: keys.map(() => ({ kind: "link", sourceStart: 0 })),
      text: [],
      values: keys.map((key, index) => ({
        key,
        kind: "title",
        text: "",
        context: index + 1,
        source,
      })),
    },
  };
}

function supportBoard(
  frame: ProjectedTranscriptFrame,
  blocks: readonly ProjectedTranscriptBlockBody[],
  byteLength: number,
): ProjectedTranscriptFrame {
  const rows = [...new Set(blocks.map((block) => block.entryOrder))].map(row);
  return {
    ...frame,
    support: { id: supportId, byteLength },
    anchor: rows.length ? { kind: "anchor", entry: rows[0]!.entry.entry, utf8Offset: 0 } : null,
    window: { ...frame.window!, blocks, rows, blockCount: blocks.length },
  };
}

function waitForView(
  sync: ProjectedTranscriptSync,
  session: string,
  match: (view: ReturnType<ProjectedTranscriptSync["read"]>) => boolean,
): Promise<void> {
  if (match(sync.read(session))) return Promise.resolve();
  return new Promise((resolve, reject) => {
    const unlisten = sync.listen(session, () => {
      if (!match(sync.read(session))) return;
      clearTimeout(timer);
      unlisten();
      resolve();
    });
    const timer = setTimeout(() => {
      unlisten();
      reject(new Error(`Expected transcript state: ${sync.read(session).error ?? "no error"}`));
    }, 2_000);
  });
}

void test("v3 replay waits for support, then drains controls and reuses final replacement digests", async () => {
  const { sync, frame, delta, apply, reads, posted, postedTask } = supportFixture();
  try {
    sync.select("chat", "first");
    assert.equal(posted.at(-1)?.version, 3);
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    sync.select("chat", "second");
    await postedTask();
    const resumed = posted.at(-1)!;
    assert.equal(resumed.resume?.sequence, 1);
    const support = supportRecord("replayed title");
    const block = markdownBody(1, support.key);
    const replay = supportBoard(delta(2), [block], support.wire.length);
    sync.receive("transcriptDelta", { ...replay, partIndex: 0, partCount: 2 }, 180);
    assert.equal(reads.length, 0);
    sync.receive(
      "transcriptDelta",
      {
        ...replay,
        partIndex: 1,
        partCount: 2,
        window: { ...replay.window!, rows: [], blocks: [] },
      },
      180,
    );
    assert.equal(reads.length, 1);

    // The replacement inserts nothing: the final board still needs the carried block's digest.
    const carried = supportBoard(delta(3), [block], support.wire.length);
    sync.receive(
      "transcriptDelta",
      {
        ...carried,
        placedInputIds: [placed],
        window: { ...carried.window!, blocks: [] },
      },
      150,
    );
    sync.receive("transcriptHeartbeat", { ...frame(3), window: null }, 100);
    await postedTask();
    assert.equal(
      posted.at(-1),
      resumed,
      "do not repair a heartbeat queued behind verified-byte I/O",
    );
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    reads[0]!.respond(supportResponse(support.wire));
    await waitForView(sync, "chat", (view) => view.staging !== null);
    assert.equal(sync.read("chat").staging?.cursor.sequence, 2);
    assert.equal(
      sync.read("chat").staging?.window?.supportValues.get(support.key),
      "replayed title",
    );
    apply("chat");
    assert.equal(sync.read("chat").staging?.cursor.sequence, 3);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    apply("chat");
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, [placed]);
    assert.equal(reads.length, 1, "no GET when final board is already exactly verified");
  } finally {
    sync.select(null, null);
  }
});

void test("seek supersession aborts its read and waits for it to drain before fetching the new closure", async () => {
  const { sync, frame, reads, apply, postedTask } = supportFixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const old = supportRecord("old seek title");
    sync.seek("chat", { kind: "fraction", fraction: 0.2 });
    await postedTask();
    sync.receive(
      "transcriptSnapshot",
      supportBoard(frame(2), [markdownBody(2, old.key)], old.wire.length),
      300,
    );
    assert.equal(reads.length, 1);

    const next = supportRecord("new seek title");
    const target = { kind: "fraction", fraction: 0.8 } as const;
    sync.seek("chat", target);
    await postedTask();
    sync.receive(
      "transcriptSnapshot",
      supportBoard(frame(3), [markdownBody(3, next.key)], next.wire.length),
      300,
    );
    assert.equal(reads[0]?.signal.aborted, true);
    assert.equal(reads.length, 1, "supersession cannot allocate parallel fetches");
    reads[0]!.respond(supportResponse(old.wire));
    await postedTask();
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.equal(reads.length, 2);
    reads[1]!.respond(supportResponse(next.wire));
    await waitForView(sync, "chat", (view) => view.staging !== null);
    apply("chat");
    assert.deepEqual(sync.read("chat").ready?.target, target);
    assert.deepEqual(
      [...sync.read("chat").ready!.window!.supportValues],
      [[next.key, "new seek title"]],
    );
  } finally {
    sync.select(null, null);
  }
});

void test("an edit reset fences the support read and pending placement before the replacement can stage", async () => {
  const { sync, frame, delta, reads, apply, postedTask } = supportFixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const old = supportRecord("pre-edit title");
    sync.receive(
      "transcriptDelta",
      {
        ...supportBoard(delta(2), [markdownBody(2, old.key)], old.wire.length),
        placedInputIds: [placed],
      },
      300,
    );
    sync.receive(
      "transcriptReset",
      { ...frame(2), historyRevision: 1, reason: "historyChanged", window: null },
      100,
    );
    assert.equal(reads[0]?.signal.aborted, true);
    assert.equal(sync.read("chat").ready, null);
    await postedTask();
    reads[0]!.respond(supportResponse(old.wire));

    await postedTask();
    assert.equal(sync.read("chat").staging, null);
    const edited = frame(1);
    sync.receive(
      "transcriptSnapshot",
      {
        ...edited,
        epoch: "edited",
        historyRevision: 1,
        window: { ...edited.window!, state: { ...edited.window!.state, historyRevision: 1 } },
      },
      100,
    );
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.historyRevision, 1);
    assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
  } finally {
    sync.select(null, null);
  }
});

void test("projection wait overrides an unfinished read and does not become coverage", async () => {
  const { sync, frame, reads, apply, postedTask } = supportFixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    sync.seek("chat", { kind: "fraction", fraction: 0.6 });
    await postedTask();
    const support = supportRecord("waiting title");
    sync.receive(
      "transcriptSnapshot",
      supportBoard(frame(2), [markdownBody(2, support.key)], support.wire.length),
      400,
    );
    sync.receive(
      "transcriptProjection",
      { ...frame(2), window: null, projection: { error: null, retryable: false } },
      100,
    );
    reads[0]!.respond(supportResponse(support.wire));
    await postedTask();
    assert.equal(reads[0]?.signal.aborted, true);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").projection?.error, null);
    assert.equal(sync.read("chat").current, false);
    sync.receive("transcriptSnapshot", frame(3), 100);
    apply("chat");
    assert.equal(sync.read("chat").ready?.cursor.sequence, 3);
  } finally {
    sync.select(null, null);
  }
});

const validSupport = supportRecord("trusted metadata");
const malformedUtf8 = supportRecord(Uint8Array.of(0xed, 0xa0, 0x80));
const extraSupport = supportRecord("extra metadata");
const sortedSupport = [validSupport, extraSupport].sort((a, b) => (a.key < b.key ? -1 : 1));
for (const [name, keys, wire, length] of [
  [
    "digest mismatch",
    [validSupport.key],
    Buffer.concat([validSupport.wire.subarray(0, 68), Buffer.alloc(16, 0x78)]),
    validSupport.wire.length,
  ],
  [
    "malformed UTF-8 proved by its digest",
    [malformedUtf8.key],
    malformedUtf8.wire,
    malformedUtf8.wire.length,
  ],
  [
    "truncated body",
    [validSupport.key],
    validSupport.wire.subarray(0, -1),
    validSupport.wire.length,
  ],
  ["empty body", [validSupport.key], new Uint8Array(0), validSupport.wire.length],
  ["wrong Content-Length", [validSupport.key], validSupport.wire, validSupport.wire.length - 1],
  [
    "duplicate record",
    [validSupport.key],
    Buffer.concat([validSupport.wire, validSupport.wire]),
    validSupport.wire.length * 2,
  ],
  [
    "extra digest",
    [validSupport.key],
    Buffer.concat(sortedSupport.map(({ wire }) => wire)),
    validSupport.wire.length + extraSupport.wire.length,
  ],
  [
    "non-ordinal record order",
    [validSupport.key, extraSupport.key],
    Buffer.concat(sortedSupport.toReversed().map(({ wire }) => wire)),
    validSupport.wire.length + extraSupport.wire.length,
  ],
] as const) {
  void test(`invalid support (${name}) preserves the coherent applied board`, async () => {
    const { sync, frame, delta, reads, apply } = supportFixture();
    try {
      sync.select("chat", "stream");
      sync.receive("transcriptSnapshot", frame(1), 100);
      apply("chat");
      const incoming = supportBoard(delta(2), [markdownBody(2, ...keys)], wire.length);
      sync.receive(
        "transcriptDelta",
        { ...incoming, support: { id: supportId, byteLength: length }, placedInputIds: [placed] },
        300,
      );
      reads[0]!.respond(
        supportResponse(wire, name === "wrong Content-Length" ? wire.length : length),
      );
      await waitForView(sync, "chat", (view) => view.error !== null);
      assert.match(sync.read("chat").error!, /metadata.*invalid/i);
      assert.equal(sync.read("chat").staging, null);
      assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
      assert.deepEqual(sync.read("chat").ready?.placedInputIds, []);
    } finally {
      sync.select(null, null);
    }
  });
}

void test("large support is independent of SSE, exact including BOM, and charged on hidden-page trim", async () => {
  const { sync, frame, reads, apply } = supportFixture();
  try {
    const title = `\uFEFF${"m".repeat(1024 * 1024 + 128)}🏔`;
    const support = supportRecord(title);
    assert.ok(support.wire.length > 1024 * 1024 + 68);
    sync.select("chat", "stream");
    sync.receive(
      "transcriptSnapshot",
      supportBoard(frame(1), [markdownBody(1, support.key)], support.wire.length),
      400,
    );
    reads[0]!.respond(supportResponse(support.wire));
    await waitForView(sync, "chat", (view) => view.staging !== null);
    apply("chat");
    assert.equal(sync.read("chat").ready?.window?.supportValues.get(support.key), title);
    sync.select("chat", null, "chat");
    assert.ok(sync.read("chat").ready, "visible disconnect preserves the last coherent board");
    sync.select("chat", null, "chat", true);
    assert.equal(sync.read("chat").ready, null, "native attrs plus retained string exceed 4 MiB");
  } finally {
    sync.select(null, null);
  }
});

void test("DOM-weighted budget is enforced even when a digest is deduplicated and already verified", async () => {
  const { sync, frame, delta, reads, apply } = supportFixture();
  try {
    const support = supportRecord("v".repeat(655_361));
    sync.select("chat", "stream");
    const first = markdownBody(1, support.key);
    sync.receive("transcriptSnapshot", supportBoard(frame(1), [first], support.wire.length), 300);
    reads[0]!.respond(supportResponse(support.wire));
    await waitForView(sync, "chat", (view) => view.staging !== null);
    apply("chat");
    const added = markdownBody(2, support.key);
    const next = supportBoard(
      { ...delta(2), replaceRange: { start: 1, deleteCount: 0 } },
      [first, added],
      support.wire.length,
    );
    sync.receive("transcriptDelta", { ...next, window: { ...next.window!, blocks: [added] } }, 300);
    assert.equal(reads.length, 1);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.deepEqual(sync.read("chat").projection, {
      error: "supportBudgetExceeded",
      retryable: false,
    });
  } finally {
    sync.select(null, null);
  }
});

void test("retained and staged metadata plus decoding scratch cannot exceed the page budget", async () => {
  const { sync, frame, delta, reads, apply, posted, postedTask } = supportFixture();
  try {
    sync.select("chat", "stream");
    const requestId = posted.at(-1)?.requestId;
    for (const [index, character] of ["a", "b", "c"].entries()) {
      const support = supportRecord(character.repeat(1_250_000));
      const sequence = index + 1;
      const next = supportBoard(
        index === 0
          ? frame(sequence)
          : {
              ...delta(sequence),
              replaceRange: { start: 0, deleteCount: 1 },
            },
        [markdownBody(sequence, support.key)],
        support.wire.length,
      );
      sync.receive(index === 0 ? "transcriptSnapshot" : "transcriptDelta", next, 300);
      reads[index]!.respond(supportResponse(support.wire));
      if (index === 2) break;
      await waitForView(sync, "chat", (view) => view.staging?.cursor.sequence === sequence);
      if (index === 0) apply("chat");
    }
    await waitForView(sync, "chat", (view) => view.staging === null);
    await postedTask();
    assert.notEqual(posted.at(-1)?.requestId, requestId);
    assert.equal(posted.at(-1)?.resume, undefined);
    assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
    assert.equal(sync.read("chat").staging, null);
  } finally {
    sync.select(null, null);
  }
});

for (const [limit, characters, frames] of [
  ["frame count", 100, 33],
  ["frame bytes", 48 * 1024, 9],
] as const) {
  void test(`layout backlog over ${limit} reissues instead of growing behind support`, async () => {
    const { sync, frame, reads, apply, posted, postedTask } = supportFixture();
    try {
      sync.select("chat", "stream");
      sync.receive("transcriptSnapshot", frame(1), 100);
      apply("chat");
      const staged = supportRecord("delayed support");
      const request = supportBoard(
        { ...frame(2), replaceRange: { start: 0, deleteCount: 0 } },
        [markdownBody(2, staged.key)],
        staged.wire.length,
      );
      sync.receive("transcriptDelta", request, 300);
      for (let index = 0; index < frames; index++)
        sync.receive("transcriptDelta", { ...frame(index + 3), window: null }, characters);
      await postedTask();
      assert.equal(reads[0]?.signal.aborted, true);
      assert.notEqual(posted.at(-1)?.requestId, request.requestId);
      assert.equal(posted.at(-1)?.resume, undefined);
      reads[0]!.respond(supportResponse(staged.wire));
      await postedTask();
      assert.equal(sync.read("chat").ready?.cursor.sequence, 1);
      assert.equal(sync.read("chat").staging, null);
    } finally {
      sync.select(null, null);
    }
  });
}

void test("the independent GET uses the browser marker on an ordinary HTTP LAN origin", async () => {
  const controller = new AbortController();
  let requested = false;
  const get = fetchTranscriptSupport(new URL("http://192.0.2.1:8080/workspace"), (url, options) => {
    requested = true;
    assert.equal(
      String(url),
      `http://192.0.2.1:8080/api/events/stream%2Fone/transcript/request%3Ftwo/support/${supportId}`,
    );
    assert.deepEqual(options, {
      method: "GET",
      headers: { "X-Urd-Client": "browser", Accept: "application/octet-stream" },
      cache: "no-store",
      credentials: "omit",
      redirect: "error",
      signal: controller.signal,
    });
    return Promise.resolve(new Response(null, { status: 404 }));
  });
  assert.equal((await get("stream/one", "request?two", supportId, controller.signal)).status, 404);
  assert.equal(requested, true);
});

void test("a multipart support manifest must be repeated exactly", () => {
  const { sync, frame, reads } = supportFixture();
  try {
    sync.select("chat", "stream");
    const first = supportBoard(
      frame(1),
      [markdownBody(1, validSupport.key)],
      validSupport.wire.length,
    );
    sync.receive("transcriptSnapshot", { ...first, partCount: 2, partIndex: 0 }, 300);
    const { support: _omitted, ...missing } = first;
    sync.receive(
      "transcriptSnapshot",
      {
        ...missing,
        partCount: 2,
        partIndex: 1,
        window: { ...first.window!, blocks: [], rows: [] },
      },
      100,
    );
    assert.match(sync.read("chat").error!, /metadata.*invalid/i);
    assert.equal(sync.read("chat").staging, null);
    assert.equal(reads.length, 0);
  } finally {
    sync.select(null, null);
  }
});

void test("oversized unique bytes and digest counts fail before opening a support read", () => {
  const keys = Array.from({ length: 257 }, (_, index) => String(index).padStart(64, "0"));
  for (const [blocks, bytes] of [
    [[markdownBody(1, validSupport.key)], 2 * 1024 * 1024 + 69],
    [[markdownBody(1, ...keys.slice(0, 128)), markdownBody(2, ...keys.slice(128))], 257 * 69],
  ] as const) {
    const { sync, frame, reads } = supportFixture();
    try {
      sync.select("chat", "stream");
      sync.receive("transcriptSnapshot", supportBoard(frame(1), blocks, bytes), 1200);
      assert.deepEqual(sync.read("chat").projection, {
        error: "supportBudgetExceeded",
        retryable: false,
      });
      assert.equal(sync.read("chat").staging, null);
      assert.equal(reads.length, 0);
    } finally {
      sync.select(null, null);
    }
  }
});

void test("an evicted support bundle reissues once without retracting the prior board", async () => {
  const { sync, frame, delta, reads, apply, posted, postedTask } = supportFixture();
  try {
    sync.select("chat", "stream");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    const prior = sync.read("chat").ready;
    const requestId = posted.at(-1)?.requestId;
    const block = markdownBody(2, validSupport.key);
    sync.receive("transcriptDelta", supportBoard(delta(2), [block], validSupport.wire.length), 300);
    reads[0]!.respond(new Response(null, { status: 404 }));
    await postedTask();
    assert.notEqual(posted.at(-1)?.requestId, requestId);
    assert.equal(posted.at(-1)?.resume, undefined);
    assert.equal(sync.read("chat").ready, prior);
    sync.receive(
      "transcriptSnapshot",
      supportBoard(frame(2), [block], validSupport.wire.length),
      300,
    );
    reads[1]!.respond(new Response(null, { status: 409 }));
    await waitForView(sync, "chat", (view) => view.error !== null);
    assert.equal(reads.length, 2);
    assert.match(sync.read("chat").error!, /metadata.*unavailable/i);
    assert.equal(sync.read("chat").ready, prior);
    assert.equal(sync.read("chat").staging, null);
  } finally {
    sync.select(null, null);
  }
});

void test("retained board invalidation fences an already queued replay without waiting for reset", async () => {
  const { sync, frame, apply, posted, postedTask } = fixture();
  try {
    sync.select("chat", "first");
    sync.receive("transcriptSnapshot", frame(1), 100);
    apply("chat");
    sync.select("chat", "second");
    await postedTask();
    const stale = { ...frame(2), window: null, placedInputIds: [placed] };
    assert.equal(posted.at(-1)?.resume?.sequence, 1);
    sync.receive("transcriptInvalidate", { ...stale, invalidatedSessions: ["chat"] }, 100);
    sync.receive("transcriptDelta", stale, 100);
    await postedTask();
    assert.notEqual(posted.at(-1)?.requestId, stale.requestId);
    assert.equal(sync.read("chat").ready, null);
    assert.equal(sync.read("chat").staging, null);
  } finally {
    sync.select(null, null);
  }
});
