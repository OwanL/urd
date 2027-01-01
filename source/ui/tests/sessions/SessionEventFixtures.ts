import assert from "node:assert/strict";
import type { TestContext } from "node:test";
import { SessionEvents, type SessionEventCallbacks } from "../../src/sessions/SessionEvents.ts";

export const encoder = new TextEncoder();

export async function waitFor(predicate: () => boolean): Promise<void> {
  const deadline = Date.now() + 2_000;
  while (!predicate()) {
    if (Date.now() >= deadline) throw new Error("Timed out waiting for session event activity.");
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
}

export async function flush(): Promise<void> {
  for (let index = 0; index < 8; index++)
    await new Promise<void>((resolve) => setImmediate(resolve));
}

export { deferred } from "../support/Deferred.ts";

// One live SSE stream. Registration tests can hold individual acknowledgements.
export function sessionEventStream(
  t: TestContext,
  callbacks: Partial<SessionEventCallbacks>,
  register?: (registration: { open: string[]; watched: string[] }) => Promise<void | number>,
  capabilities: { initialTranscript?: boolean } = {},
) {
  let controller!: ReadableStreamDefaultController<Uint8Array>;
  const body = new ReadableStream<Uint8Array>({
    start(stream) {
      controller = stream;
    },
  });
  function emit(event: string, data: object) {
    controller.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
  }
  emit("connected", { stream: "a", boot: "b", ...capabilities });
  let connections = 0;
  t.mock.method(globalThis, "fetch", async (input: RequestInfo | URL, options?: RequestInit) => {
    assert.ok(input instanceof URL);
    if (input.pathname === "/api/events") {
      connections++;
      return new Response(body, { headers: { "Content-Type": "text/event-stream" } });
    }
    assert.equal(input.pathname, "/api/events/a");
    const status = await register?.(JSON.parse(String(options?.body)));
    return new Response(null, { status: status ?? 204 });
  });
  const events = new SessionEvents(new URL("https://server.example"), {
    connected() {},
    status() {},
    disconnected() {},
    ...callbacks,
  });
  t.after(() => {
    events.stop();
    assert.equal(connections, 1);
  });
  return { events, emit };
}
