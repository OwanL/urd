import type { TranscriptWatch } from "./transcript/TranscriptProtocol.ts";

// A refused watch can leave even the open set unregistered. Retry that set on its own.
export async function postSessionEventRegistration(
  origin: string,
  streamId: string,
  open: string[],
  watched: string[],
  signal: AbortSignal,
  metrics: string[],
  transcript?: TranscriptWatch,
): Promise<boolean> {
  const response = await fetch(new URL(`/api/events/${encodeURIComponent(streamId)}`, origin), {
    method: "POST",
    headers: {
      "X-Urd-Client": "browser",
      "Content-Type": "application/json",
    },
    body: JSON.stringify({ open, watched, ...(metrics.length ? { metrics } : {}), transcript }),
    cache: "no-store",
    credentials: "omit",
    redirect: "error",
    signal,
  });
  signal.throwIfAborted();
  if (response.status === 204) return true;
  if (transcript && [400, 403, 409, 503].includes(response.status)) return false;
  throw new Error(`Session event registration failed (HTTP ${response.status}).`);
}
