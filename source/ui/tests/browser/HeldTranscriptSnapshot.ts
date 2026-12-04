import type { Page } from "playwright";

type SnapshotGate = {
  arm: (target: "anchor" | "tail" | "fraction") => void;
  release: () => void;
  received: number;
  parts: number;
  positionVersion: number | undefined;
  trace: string[];
};

declare global {
  interface Window {
    transcriptSnapshotGate: SnapshotGate;
  }
}

// Reorder one real viewport snapshot relative to server-produced events. The app still owns
// registration, seeks, the SSE parser, and recovery. No fixture constructs protocol data.
export async function installHeldTranscriptSnapshot(page: Page) {
  await page.addInitScript(() => {
    const held: string[] = [];
    let output: TransformStreamDefaultController<Uint8Array> | undefined;
    const encode = new TextEncoder();
    let watchKind: "anchor" | "tail" | "fraction" | null = null;
    let requestId: string | undefined;
    let heldSequence: number | undefined;
    let session: string | undefined;
    let started = 0;
    const trace: string[] = [];
    function note(message: string) {
      trace.push(`${Math.round(performance.now() - started)}ms ${message}`);
      if (trace.length > 64) trace.shift();
    }
    const gate: SnapshotGate = {
      trace,
      received: 0,
      parts: 0,
      positionVersion: undefined,
      arm: (kind) => {
        if (watchKind !== null) throw new Error("Release the previous transcript snapshot first");
        watchKind = kind;
        requestId = session = undefined;
        heldSequence = gate.positionVersion = undefined;
        trace.length = 0;
        started = performance.now();
        gate.received = gate.parts = 0;
      },
      release: () => {
        watchKind = null;
        note(`release ${held.length} part(s)`);
        for (const frame of held.splice(0)) output!.enqueue(encode.encode(frame));
      },
    };
    window.transcriptSnapshotGate = gate;
    const send = window.fetch.bind(window);
    window.fetch = async (input, init) => {
      const url = new URL(input instanceof Request ? input.url : input, location.href);
      const method = init?.method ?? (input instanceof Request ? input.method : "GET");
      if (
        (watchKind !== null || session) &&
        method === "POST" &&
        /\/api\/events\/[^/]+\/transcript$/.test(url.pathname)
      ) {
        const body = JSON.parse(String(init?.body)) as {
          session?: string;
          requestId?: string;
          target?: { kind?: string };
        } | null;
        if (!requestId && body?.target?.kind === watchKind) {
          requestId = body.requestId;
          session = body.session;
        }
        if (session && body?.session === session)
          note(`watch ${body.requestId} ${body.target?.kind}`);
      }
      const response = await send(input, init);
      if (method !== "GET" || url.pathname !== "/api/events" || !response.ok || !response.body)
        return response;
      let pending = "";
      const decoder = new TextDecoder();
      const reordered = response.body.pipeThrough(
        new TransformStream<Uint8Array, Uint8Array>({
          transform(chunk, controller) {
            pending += decoder.decode(chunk, { stream: true });
            for (
              let separator = /\r?\n\r?\n/.exec(pending);
              separator;
              separator = /\r?\n\r?\n/.exec(pending)
            ) {
              const end = separator.index + separator[0].length;
              const frame = pending.slice(0, end);
              pending = pending.slice(end);
              const name =
                session && frame.match(/^event:\s*(transcript\w+|status|change)\s*$/m)?.[1];
              if (name) {
                const payload = JSON.parse(frame.match(/^data:\s*(.+)$/m)![1]!) as {
                  session?: string;
                  sequence?: number;
                  version?: number;
                  snapshotVersion?: number;
                  requestId?: string;
                  partCount?: number;
                  status?: string;
                  window?: { state?: { positionVersion?: number } };
                };
                const hold =
                  watchKind !== null &&
                  name === "transcriptSnapshot" &&
                  payload.requestId === requestId &&
                  (heldSequence === undefined || heldSequence === payload.sequence);
                if (payload.session === session)
                  note(
                    `${hold ? "held" : "pass"} ${name} ${payload.requestId ?? ""} seq=${payload.sequence ?? ""} version=${payload.snapshotVersion ?? payload.version ?? ""} ${typeof payload.status === "string" ? payload.status : ""}`.trimEnd(),
                  );
                if (hold) {
                  heldSequence = payload.sequence;
                  gate.positionVersion ??= payload.window?.state?.positionVersion;
                  output = controller;
                  held.push(frame);
                  gate.received++;
                  gate.parts = payload.partCount ?? 1;
                  continue;
                }
              }
              controller.enqueue(encode.encode(frame));
            }
          },
          flush(controller) {
            const last = pending + decoder.decode();
            if (last) controller.enqueue(encode.encode(last));
          },
        }),
      );
      return new Response(reordered, { status: response.status, headers: response.headers });
    };
  });
}
