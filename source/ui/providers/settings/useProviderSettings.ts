import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import type { ProviderClient } from "../ProviderClient.ts";
import { ProviderSettingsController } from "./ProviderSettingsController.ts";

type ProviderPanel =
  | { kind: "overview" }
  | { kind: "connection"; id: string }
  | { kind: "chooser" | "custom"; withoutCredentials?: boolean };

// Parent keeps this hook mounted when the settings view is closed.
export function useProviderSettings(
  client: ProviderClient,
  active: boolean,
  onChanged: () => void,
  providersTab: boolean,
  onProviderReady: ((connectionId: string) => Promise<boolean>) | undefined,
  refreshPreferences: () => Promise<void>,
  offerProviderBuckets = true,
  profileConfigurationRevision = 0,
) {
  const callbacks = useRef({ onChanged, onProviderReady, refreshPreferences });
  callbacks.current = { onChanged, onProviderReady, refreshPreferences };
  const controller = useMemo(
    () =>
      new ProviderSettingsController(
        client,
        () => callbacks.current.onChanged(),
        (id) => callbacks.current.onProviderReady?.(id),
        () => callbacks.current.refreshPreferences(),
        offerProviderBuckets,
      ),
    [client, offerProviderBuckets],
  );
  const [panel, setPanel] = useState<ProviderPanel>();
  const creating = useRef<ReadonlySet<string> | null>(null);
  const [, render] = useState(0);
  const previousConfigurationRevision = useRef(profileConfigurationRevision);

  useLayoutEffect(() => controller.subscribe(() => render((version) => version + 1)), [controller]);
  useLayoutEffect(() => () => controller.dispose(), [controller]);
  useEffect(() => {
    if (previousConfigurationRevision.current === profileConfigurationRevision) return;
    previousConfigurationRevision.current = profileConfigurationRevision;
    if (active) void controller.refresh();
  }, [active, controller, profileConfigurationRevision]);
  useLayoutEffect(() => {
    const update = () =>
      controller.setActivity(active, document.visibilityState === "visible", providersTab);
    const focus = () => {
      if (active) void controller.read();
    };
    update();
    document.addEventListener("visibilitychange", update);
    window.addEventListener("focus", focus);
    return () => {
      document.removeEventListener("visibilitychange", update);
      window.removeEventListener("focus", focus);
      controller.setActivity(false, false);
    };
  }, [controller, active, providersTab]);

  return {
    ...controller.snapshot,
    active,
    panel,
    setPanel,
    creating,
    discovery: client.catalogDiscovery,
    profileSecrets: client.profileSecrets,
    actions: controller,
  };
}

export type ProviderSettingsState = ReturnType<typeof useProviderSettings>;
