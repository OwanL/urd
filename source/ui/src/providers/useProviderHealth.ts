import { useEffect, useState } from "preact/hooks";
import type { ProviderClient } from "./ProviderClient.ts";
import {
  noProviderHealth,
  providerHealthNeedsPolling,
  type ProviderHealth,
} from "./ProviderHealth.ts";

const pollInterval = 2_000;

// Read on connection or an incident hint. Only active incidents need live retry times.
export function useProviderHealth(
  client: ProviderClient,
  streamId: string | null,
  healthRevision: number | null,
): readonly ProviderHealth[] {
  const [health, setHealth] = useState(noProviderHealth);
  useEffect(() => {
    if (!streamId) {
      setHealth(noProviderHealth);
      return;
    }
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function read() {
      try {
        const next = await client.getHealth(controller.signal);
        if (controller.signal.aborted) return;
        const active = next.some(
          ({ state, waitingCount, slowStreams }) =>
            state === "down" || waitingCount > 0 || (slowStreams?.length ?? 0) > 0,
        );
        const current = active ? next : noProviderHealth;
        setHealth(current);
        // Older hosts lack hints; slow-stream entry and exit hints replace their polling.
        if (!providerHealthNeedsPolling(current, healthRevision !== null)) return;
      } catch {
        // A failed read cannot confirm recovery. Keep the last observation and retry.
      }
      if (!controller.signal.aborted) timer = setTimeout(() => void read(), pollInterval);
    }
    void read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [client, streamId, healthRevision]);
  return streamId ? health : noProviderHealth;
}
