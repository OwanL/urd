import { useEffect, useState } from "preact/hooks";
import type { ProviderClient } from "./ProviderClient.ts";
import { noProviderHealth, type ProviderHealth } from "./ProviderHealth.ts";

const pollInterval = 2_000;

// One read loop for the visible workspace, never one per chat or popover.
export function useProviderHealth(
  client: ProviderClient,
  connected: boolean,
): readonly ProviderHealth[] {
  const [health, setHealth] = useState(noProviderHealth);
  useEffect(() => {
    if (!connected) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function read() {
      try {
        const next = await client.getHealth(controller.signal);
        if (!controller.signal.aborted)
          setHealth(
            next.some(({ state, waitingCount }) => state === "down" || waitingCount > 0)
              ? next
              : noProviderHealth,
          );
      } catch {
        // Keep the last observation until a successful read or disconnect.
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(() => void read(), pollInterval);
      }
    }
    void read();
    return () => {
      controller.abort();
      clearTimeout(timer);
      setHealth(noProviderHealth);
    };
  }, [client, connected]);
  return connected ? health : noProviderHealth;
}
