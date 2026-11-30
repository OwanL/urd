import assert from "node:assert/strict";
import type { ServerResponse } from "node:http";
import test from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import { MarkdownClient } from "../../markdown-rendering/MarkdownClient.ts";
import { MarkdownTextGenerations } from "../../markdown-rendering/MarkdownTextGenerations.ts";
import { prepareInitialWindow } from "../../markdown-rendering/windowing/MarkdownWindowPreparation.ts";
import type {
  TranscriptEntryRef,
  TranscriptTextFacts,
} from "../../sessions/transcript/Messages.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";

const generation = "00000000-0000-4000-8000-000000000001";
const sessionId = "00000000-0000-4000-8000-000000000002";
const executionId = "00000000-0000-4000-8000-000000000003";
const entryId = "00000000-0000-4000-8000-000000000004";
const messageId = "00000000-0000-4000-8000-000000000005";
const streamId = "00000000-0000-4000-8000-000000000006";
const entry: TranscriptEntryRef = {
  executionId,
  entryId,
  kind: "text",
  historyRevision: 7,
};
const manifest = {
  generation,
  sourceUtf8Bytes: 4,
  pieceCount: 2,
  contextCount: 1,
};
const sourceFacts: TranscriptTextFacts = {
  from: {
    message: { executionId, messageId, role: "assistant", historyRevision: 7 },
    segmentIndex: 0,
    utf8Offset: 0,
  },
  availableThrough: {
    message: { executionId, messageId, role: "assistant", historyRevision: 7 },
    segmentIndex: 0,
    utf8Offset: 4,
  },
  isClosed: true,
  finalOutputCommitted: true,
};

function context(overrides: Record<string, unknown> = {}) {
  return {
    id: 0,
    kind: 0,
    parent: -1,
    firstChild: -1,
    nextSibling: -1,
    childCount: 0,
    source: { start: 0, end: 4 },
    firstPiece: 0,
    pieceCount: 2,
    firstValue: 0,
    valueCount: 1,
    position: 0,
    level: 0,
    ordered: false,
    loose: false,
    header: false,
    alignment: 2,
    headerCell: -1,
    ...overrides,
  };
}

function opened() {
  return { manifest, source: sourceFacts };
}

function piecePage(from = 0, hasMore = true) {
  return {
    generation,
    from,
    next: from + 1,
    hasMore,
    contexts: [context()],
    pieces: [
      {
        id: from,
        context: 0,
        kind: 0,
        text: from === 0 ? "Hi" : "ya",
        source: { start: from * 2, end: from * 2 + 2 },
        mapping: 0,
        part: 0,
        continued: false,
      },
    ],
  };
}

function sendJson(response: ServerResponse, value: unknown, status = 200) {
  response.writeHead(status, { "Content-Type": "application/json" });
  response.end(JSON.stringify(value));
}

function isRoute(
  request: { method: string; url: string },
  method: string,
  suffix: string,
): boolean {
  return (
    request.method === method &&
    new URL(request.url, "http://server.example").pathname.endsWith(suffix)
  );
}

void test("maps lease and page routes, bodies, and numeric Markdown enums", async (t) => {
  const server = await startHttpServer((request, response) => {
    if (isRoute(request, "POST", "/release")) {
      response.writeHead(204);
      response.end();
    } else if (isRoute(request, "POST", "/locate")) {
      sendJson(response, { generation, index: 0 });
    } else if (request.url.includes("/source?")) {
      sendJson(response, sourceFacts.from);
    } else if (request.method === "POST" && !request.url.endsWith("/contexts")) {
      sendJson(response, opened());
    } else if (request.url.includes("/locate?")) {
      sendJson(response, { generation, index: 0 });
    } else if (request.url.includes("/pieces/before?") || request.url.includes("/pieces?")) {
      sendJson(response, piecePage());
    } else if (request.url.includes("/contexts/0/children/1")) {
      sendJson(response, { generation, index: 2 });
    } else if (request.url.includes("/contexts/0?")) {
      sendJson(response, {
        generation,
        context: context(),
        from: 0,
        next: 1,
        hasMore: false,
        values: [{ kind: 0, text: "destination", part: 0, continued: false }],
      });
    } else if (request.url.endsWith("/contexts")) {
      sendJson(response, { generation, from: 0, next: 1, hasMore: false, contexts: [context()] });
    } else {
      response.writeHead(404);
      response.end();
    }
  });
  t.after(() => server.close());

  const client = new MarkdownClient(server.origin);
  const signal = new AbortController().signal;
  const owned = await client.request(streamId, sessionId, entry).open(signal);
  const cursor = await owned.locate(1, signal);
  const pieces = await owned.readPieces(cursor, signal);
  const preceding = await owned.readPiecesBefore({ generation, index: 1 }, signal);
  const contextPage = await owned.readContext(0, { generation, index: 0 }, signal);
  const childCursor = await owned.locateChild(0, 1, signal);
  const descriptors = await owned.readContexts([0], { generation, index: 0 }, signal);
  const saved = await owned.sourceCursor(1, signal);
  assert.deepEqual(saved, sourceFacts.from);
  assert.deepEqual(await owned.locateSource(saved, signal), cursor);

  assert.deepEqual(owned.source, sourceFacts);
  assert.equal(pieces.pieces[0]?.kind, "text");
  assert.equal(pieces.pieces[0]?.mapping, "exact");
  assert.equal(preceding.pieces[0]?.kind, "text");
  for (const page of [pieces, preceding]) {
    assert.equal(page.contexts?.[0]?.kind, "document");
    assert.equal(page.contexts?.[0]?.alignment, "center");
  }
  assert.equal(contextPage.context.kind, "document");
  assert.equal(contextPage.context.alignment, "center");
  assert.deepEqual(childCursor, { generation, index: 2 });
  assert.equal(contextPage.values[0]?.kind, "destination");
  assert.equal(descriptors.contexts[0]?.kind, "document");

  await Promise.all([owned.dispose(), owned.dispose()]);
  assert.equal(server.requests.filter((request) => request.url.endsWith("/release")).length, 1);
  await assert.rejects(owned.readPieces(cursor, signal), /disposed/u);
  await assert.rejects(owned.sourceCursor(1, signal), /disposed/u);
  await assert.rejects(owned.locateSource(saved, signal), /disposed/u);

  const open = server.requests[0]!;
  const leasePath = new URL(open.url, server.origin).pathname;
  const leaseId = leasePath.split("/").at(-1)!;
  assert.match(leaseId, /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/iu);
  assert.notEqual(leaseId, generation);
  assert.equal(open.method, "POST");
  assert.equal(leasePath, `/api/events/${streamId}/markdown/${leaseId}`);
  assert.deepEqual(JSON.parse(open.body), { sessionId, entry });
  assert.deepEqual(
    server.requests.map(({ method, url }) => `${method} ${url}`),
    [
      `POST ${leasePath}`,
      `GET ${leasePath}/locate?sourceUtf8Offset=1`,
      `GET ${leasePath}/pieces?generation=${generation}&index=0`,
      `GET ${leasePath}/pieces/before?generation=${generation}&index=1`,
      `GET ${leasePath}/contexts/0?generation=${generation}&index=0`,
      `GET ${leasePath}/contexts/0/children/1`,
      `POST ${leasePath}/contexts`,
      `GET ${leasePath}/source?sourceUtf8Offset=1`,
      `POST ${leasePath}/locate`,
      `POST ${leasePath}/release`,
    ],
  );
  assert.deepEqual(JSON.parse(server.requests[6]!.body), {
    generation,
    index: 0,
    ids: [0],
  });
  assert.deepEqual(JSON.parse(server.requests.at(-2)!.body), saved);
  assert.deepEqual(JSON.parse(server.requests.at(-1)!.body), {});
});

for (const mode of ["bundled", "partial", "legacy", "saved"] as const) {
  void test(`prepares an initial Markdown window: ${mode}`, async (t) => {
    const saved = mode === "saved" ? sourceFacts.from : undefined;
    const complete = mode === "bundled";
    const windowManifest = complete ? { ...manifest, pieceCount: 1 } : manifest;
    const firstPage = complete
      ? { ...piecePage(0, false), contexts: [context({ pieceCount: 1, valueCount: 0 })] }
      : { ...piecePage(), contexts: [context({ valueCount: 0 })] };
    const location = { generation, index: complete ? 0 : 1 };
    const server = await startHttpServer((request, response) => {
      const url = new URL(request.url, "http://server.example");
      if (url.pathname.endsWith("/release")) response.writeHead(204).end();
      else if (url.pathname.endsWith("/locate"))
        sendJson(response, saved ? { generation, index: 0 } : location);
      else if (url.pathname.endsWith("/pieces"))
        sendJson(
          response,
          url.searchParams.get("index") === "0"
            ? firstPage
            : {
                ...piecePage(1, false),
                contexts: [context({ valueCount: 0 })],
              },
        );
      else
        sendJson(response, {
          manifest: windowManifest,
          source: sourceFacts,
          ...((complete || mode === "partial") && { initial: { location, page: firstPage } }),
        });
    });
    t.after(() => server.close());

    const signal = new AbortController().signal;
    const request = new MarkdownClient(server.origin).request(streamId, sessionId, entry);
    const source = await new MarkdownTextGenerations().open(
      request,
      signal,
      saved ? undefined : 256,
    );
    try {
      const prepared = await prepareInitialWindow(source, saved, 256, signal);
      assert.deepEqual(prepared.location, saved ? { generation, index: 0 } : location);
      assert.deepEqual(
        [...prepared.window.snapshot.pieces.values()].map(({ text }) => text),
        complete ? ["Hi"] : ["Hi", "ya"],
      );
      const [open, ...reads] = server.requests;
      assert.deepEqual(JSON.parse(open!.body), {
        sessionId,
        entry,
        ...(!saved && { initialWindowSize: 256 }),
      });
      const leasePath = open!.url;
      const pieces = (index: number) =>
        `${leasePath}/pieces?generation=${generation}&index=${index}`;
      assert.deepEqual(
        reads.map(({ url }) => url),
        complete
          ? []
          : mode === "partial"
            ? [pieces(1)]
            : [`${leasePath}/locate`, pieces(0), pieces(1)],
      );
      if (!complete && mode !== "partial")
        assert.deepEqual(JSON.parse(reads[0]!.body), saved ?? sourceFacts.availableThrough);
    } finally {
      await source.dispose();
    }
  });
}

void test("loads a managed image through the private message route without opening a lease", async (t) => {
  const key = "a".repeat(64);
  const missingKey = "b".repeat(64);
  const unsupportedKey = "c".repeat(64);
  const route = `/api/sessions/${sessionId}/markdown-images/${executionId}/${entryId}`;
  const png = Buffer.from(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aSugAAAAASUVORK5CYII=",
    "base64",
  );
  const server = await startHttpServer((request, response) => {
    if (request.url === `${route}/${key}?historyRevision=7`) {
      response.writeHead(200, { "Content-Type": "image/png" });
      response.end(png);
    } else if (request.url === `${route}/${unsupportedKey}?historyRevision=7`) {
      response.writeHead(200, { "Content-Type": "image/svg+xml" });
      response.end("<svg />");
    } else {
      response.writeHead(404);
      response.end();
    }
  });
  t.after(() => server.close());

  const { imageLoader } = new MarkdownClient(server.origin).request(streamId, sessionId, entry);
  assert.ok(imageLoader);
  const signal = new AbortController().signal;
  const blob = await imageLoader.load(key, signal);
  assert.equal(blob.type, "image/png");
  assert.deepEqual(Buffer.from(await blob.arrayBuffer()), png);
  await assert.rejects(
    imageLoader.load(missingKey, signal),
    (error: unknown) => error instanceof RequestError && error.status === 404,
  );
  await assert.rejects(imageLoader.load(unsupportedKey, signal), TypeError);
  await assert.rejects(imageLoader.load("../../outside.png", signal), TypeError);
  assert.deepEqual(
    server.requests.map(({ method, url, headers }) => [method, url, headers["x-urd-client"]]),
    [key, missingKey, unsupportedKey].map((key) => [
      "GET",
      `${route}/${key}?historyRevision=7`,
      "browser",
    ]),
  );
});

void test("rejects a page from another generation", async (t) => {
  const server = await startHttpServer((request, response) => {
    if (request.url.endsWith("/release")) {
      response.writeHead(204);
      response.end();
    } else if (request.method === "POST" && !request.url.endsWith("/contexts"))
      sendJson(response, opened());
    else
      sendJson(response, {
        generation: "00000000-0000-4000-8000-000000000099",
        from: 0,
        next: 0,
        hasMore: false,
        pieces: [],
      });
  });
  t.after(() => server.close());

  const signal = new AbortController().signal;
  const source = await new MarkdownClient(server.origin)
    .request(streamId, sessionId, entry)
    .open(signal);
  await assert.rejects(source.readPieces({ generation, index: 0 }, signal), /generation changed/u);
  assert.equal(server.requests.length, 2);
  await source.dispose();
});

void test("treats HTTP 404 as an already released Markdown lease", async (t) => {
  const server = await startHttpServer((request, response) => {
    if (request.url.endsWith("/release")) {
      response.writeHead(404);
      response.end();
    } else sendJson(response, opened());
  });
  t.after(() => server.close());

  const source = await new MarkdownClient(server.origin)
    .request(streamId, sessionId, entry)
    .open(new AbortController().signal);
  await source.dispose();
  await source.dispose();
  assert.equal(server.requests.length, 2);
});

for (const [name, payload] of [
  ["missing source", { manifest }],
  [
    "foreign initial page",
    {
      ...opened(),
      initial: {
        location: { generation, index: 1 },
        page: { ...piecePage(), generation: sessionId },
      },
    },
  ],
] as const) {
  void test(`releases the client lease after a malformed open: ${name}`, async (t) => {
    const server = await startHttpServer((request, response) => {
      if (isRoute(request, "POST", "/release")) {
        response.writeHead(204);
        response.end();
      } else sendJson(response, payload);
    });
    t.after(() => server.close());

    await assert.rejects(
      new MarkdownClient(server.origin)
        .request(streamId, sessionId, entry)
        .open(new AbortController().signal, 256),
    );
    assert.equal(server.requests.length, 2);
    const openPath = new URL(server.requests[0]!.url, server.origin).pathname;
    const releasePath = new URL(server.requests[1]!.url, server.origin).pathname;
    assert.equal(releasePath, `${openPath}/release`);
  });
}

void test("aborted opens release the known lease before rejecting", async (t) => {
  let sawOpen!: () => void;
  const openSeen = new Promise<void>((resolve) => (sawOpen = resolve));
  const server = await startHttpServer((request, response) => {
    if (request.url.endsWith("/release")) {
      response.writeHead(204);
      response.end();
    } else sawOpen();
  });
  t.after(() => server.close());

  const controller = new AbortController();
  const opening = new MarkdownClient(server.origin)
    .request(streamId, sessionId, entry)
    .open(controller.signal);
  await openSeen;
  controller.abort();
  await assert.rejects(opening, { name: "AbortError" });
  assert.equal(server.requests.length, 2);
  assert.equal(server.requests[1]!.url.endsWith("/release"), true);
});

void test("waits for failed-open lease cleanup and does not hide cleanup failure", async (t) => {
  let releaseResponse!: ServerResponse;
  let sawRelease!: () => void;
  const releaseSeen = new Promise<void>((resolve) => (sawRelease = resolve));
  const server = await startHttpServer((request, response) => {
    if (request.url.endsWith("/release")) {
      releaseResponse = response;
      sawRelease();
    } else sendJson(response, { error: "open failed" }, 503);
  });
  t.after(() => server.close());

  const opening = new MarkdownClient(server.origin)
    .request(streamId, sessionId, entry)
    .open(new AbortController().signal);
  let settled = false;
  void opening.then(
    () => (settled = true),
    () => (settled = true),
  );
  await releaseSeen;
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(settled, false);
  releaseResponse.writeHead(500, { "Content-Type": "application/json" });
  releaseResponse.end("{}");
  await assert.rejects(opening, (error: unknown) => {
    assert.ok(error instanceof AggregateError);
    assert.equal(error.errors.length, 2);
    assert.ok(error.errors[0] instanceof RequestError);
    assert.ok(error.errors[1] instanceof RequestError);
    assert.equal((error.errors[1] as RequestError).status, 500);
    return true;
  });
  assert.equal(settled, true);
});

void test("rejects duplicate context IDs before making read requests", async (t) => {
  const server = await startHttpServer((request, response) => {
    if (request.url.endsWith("/release")) {
      response.writeHead(204);
      response.end();
    } else sendJson(response, opened());
  });
  t.after(() => server.close());

  const signal = new AbortController().signal;
  const source = await new MarkdownClient(server.origin)
    .request(streamId, sessionId, entry)
    .open(signal);
  await assert.rejects(source.readContexts([0, 0], { generation, index: 0 }, signal), /distinct/u);
  assert.equal(server.requests.length, 1);
  await source.dispose();
});
