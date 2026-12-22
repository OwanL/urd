import { requestEmpty } from "../../src/http/Requests.ts";
import { SessionEvents } from "../../src/sessions/SessionEvents.ts";
import { followLatest } from "../../src/sessions/transcript/TranscriptPosition.ts";
import { TranscriptSync } from "../../src/sessions/transcript/TranscriptSync.ts";
import type { TranscriptWindow } from "../../src/sessions/transcript/TranscriptProtocol.ts";

// Read the same admitted, assembled tail window that the UI uses. The caller owns the deadline.
export async function readTranscript(
  origin: URL,
  session: string,
  signal: AbortSignal,
  root = session,
): Promise<TranscriptWindow> {
  const lifecycle = new AbortController();
  const sync = new TranscriptSync(
    (stream, watch, requestSignal) =>
      requestEmpty(
        new URL(`/api/events/${encodeURIComponent(stream)}/transcript`, origin),
        "POST",
        watch,
        AbortSignal.any([signal, requestSignal, lifecycle.signal]),
      ),
    () => ({ width: 1280, height: 800 }),
    () => followLatest,
    () => {},
  );
  const events = new SessionEvents(origin, {
    connected: () => {},
    registered: (stream, open) => {
      if (open.includes(root))
        sync.select({ session, stream, root: root === session ? undefined : root });
    },
    status: () => {},
    transcript: (name, frame, characters) => sync.receive(name, frame, characters),
    disconnected: () => {},
  });
  let removeAbort = () => {};
  let unlisten = () => {};
  try {
    return await new Promise<TranscriptWindow>((resolve, reject) => {
      const finish = () => {
        const view = sync.read(session);
        if (view.error) reject(new Error(view.error));
        else if (view.staging?.window) resolve(view.staging.window);
      };
      unlisten = sync.listen(session, finish);
      const abort = () => reject(signal.reason);
      signal.addEventListener("abort", abort, { once: true });
      removeAbort = () => signal.removeEventListener("abort", abort);
      if (signal.aborted) return reject(signal.reason);
      events.update([root], [root]);
      events.start();
    });
  } finally {
    removeAbort();
    unlisten();
    sync.select({ session: null, stream: null });
    lifecycle.abort();
    events.stop();
  }
}
