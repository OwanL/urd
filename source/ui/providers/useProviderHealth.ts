import { useEffect, useState } from "preact/hooks";
import type { ProviderClient } from "./ProviderClient.ts";
import { noProviderHealth, type ProviderHealth } from "./ProviderHealth.ts";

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
        const active = next.some(({ state, waitingCount }) => state === "down" || waitingCount > 0);
        setHealth(active ? next : noProviderHealth);
        // A page can reconnect to an older host that doesn't advertise health hints.
        if (!active && healthRevision !== null) return;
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
