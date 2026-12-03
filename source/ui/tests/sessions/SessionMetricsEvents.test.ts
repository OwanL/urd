import assert from "node:assert/strict";
import test from "node:test";
import { SessionEvents } from "../../sessions/SessionEvents.ts";
import { encoder, waitFor } from "./SessionEventFixtures.ts";

void test("metric pushes are scoped to the latest background candidates and live busy status", async (t) => {
  let controller!: ReadableStreamDefaultController<Uint8Array>;
  const posts: unknown[] = [];
  const costs: number[] = [];
  let barriers = 0;
  t.mock.method(globalThis, "fetch", async (url: URL, options?: RequestInit) => {
    if (url.pathname !== "/api/events") {
      posts.push(JSON.parse(String(options?.body)));
      return new Response(null, { status: 204 });
    }
    return new Response(
      new ReadableStream<Uint8Array>({
        start(stream) {
          controller = stream;
        },
      }),
      {
        headers: { "Content-Type": "text/event-stream" },
      },
    );
  });
  const events = new SessionEvents(new URL("https://server.example"), {
    connected() {},
    change() {},
    status() {},
    metrics(_session, value) {
      if (value.usage) costs.push(value.usage.totals.costUsd);
    },
    sessionsChanged() {
      barriers++;
    },
    disconnected() {},
  });
  t.after(() => events.stop());
  events.update(
    ["focused", "background"],
    ["focused"],
    ["focused", "background", "closed", "background"],
  );
  events.start();
  emit("connected", { stream: "1", boot: "boot" });
  await waitFor(() => posts.length === 1);
  assert.deepEqual(posts[0], {
    open: ["focused", "background"],
    watched: ["focused"],
    metrics: ["background"],
  });

  push("background", 1); // Not eligible without current busy status.
  status("focused", "running");
  status("background", "waiting");
  push("focused", 2);
  push("background", 3, "old-boot");
  push("background", 4);
  status("background", "waiting", true);
  push("background", 5);
  status("background", "compacting");
  push("background", 6);
  emit("sessions-changed", {});
  await waitFor(() => barriers === 1);
  assert.deepEqual(costs, [4, 6]);

  events.update(["focused", "background"], ["background"], ["focused"]);
  push("background", 7);
  emit("sessions-changed", {});
  await waitFor(() => barriers === 2 && posts.length === 2);
  assert.deepEqual(costs, [4, 6]);
  assert.deepEqual(posts[1], {
    open: ["focused", "background"],
    watched: ["background"],
    metrics: ["focused"],
  });

  function emit(event: string, data: object) {
    controller.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
  }
  function status(session: string, status: string, hasPendingUserQuestion = false) {
    emit("status", { boot: "boot", session, status, version: 1, hasPendingUserQuestion });
  }
  function push(session: string, costUsd: number, boot = "boot") {
    emit("session-metrics", {
      boot,
      session,
      metrics: null,
      usage: {
        totals: {
          costUsd,
          requests: 1,
          unknownRequests: 0,
          estimatedRequests: 0,
          activeRequests: 0,
        },
        totalsComplete: true,
      },
      snapshotFailed: true,
      usageFailed: false,
    });
  }
});
