import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import type { ProviderClient } from "../ProviderClient.ts";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { errorMessage } from "../../http/ErrorMessages.ts";
import { ModelOptions, type ModelOption, type ModelCatalogRead } from "./ModelOptions.ts";
import { sortModelPickerOptions } from "./ModelPickerOrder.ts";

export interface ModelOptionsState {
  options: ModelOption[];
  hasProviders: boolean | null;
  availableProviderIds: ReadonlySet<string> | null;
  availableConnections: readonly ProviderConnection[] | null;
  loading: boolean;
  refreshing: boolean;
  error: string | null;
  canRetry: boolean;
  providersChanged(): void;
  providerReady(connectionId: string): Promise<boolean>;
  retry(): Promise<void>;
}

interface ReferenceObservation {
  readonly controller: AbortController;
  refreshAfterRead: boolean;
}

export function useModelOptions(client: ProviderClient, enabled = true): ModelOptionsState {
  const catalog = useMemo(() => new ModelOptions(client), [client]);
  const [options, setOptions] = useState<ModelOption[]>([]);
  const [providers, setProviders] = useState<readonly ProviderConnection[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [readError, setReadError] = useState<string | null>(null);
  const [, render] = useState(0);
  const readAbort = useRef<AbortController | null>(null);
  const reference = useRef<ReferenceObservation | null>(null);
  const discovery = client.catalogDiscovery;

  const load = useCallback(
    async function load(mode: "discover" | "cachedOnly" = "discover") {
      if (!enabled) return;
      // A new read already sees any publication that queued a cached reread.
      if (reference.current) reference.current.refreshAfterRead = false;
      readAbort.current?.abort();
      const abort = new AbortController();
      readAbort.current = abort;
      const cached = await catalog.readCached(abort.signal);
      if (abort.signal.aborted) return;
      readAbort.current = null;
      const available = cached.providers;
      if (available) {
        setProviders(available);
        setOptions((current) => replaceProviderOptions(current, cached));
        // /available is the server's offline admission check. ensure() only starts once
        // for this connection unless a credential or binding change made it newly ready.
        if (mode === "discover") for (const { id } of available) void discovery.ensure(id);
      }
      setLoading(false);
      setReadError(cached.error === null ? null : errorMessage(cached.error));

      if (reference.current) {
        if (reference.current.refreshAfterRead) void load("cachedOnly");
        return;
      }
      if (cached.successfulProviderIds.length === 0) return;
      const observation: ReferenceObservation = {
        controller: new AbortController(),
        refreshAfterRead: false,
      };
      reference.current = observation;
      const { signal } = observation.controller;
      void client.observeModelReference(cached.referenceCapturedAt, signal).then(
        (result) => {
          if (signal.aborted || result?.changed !== true) return;
          // Don't cut off an active read that may need to admit a newly ready provider.
          if (readAbort.current) observation.refreshAfterRead = true;
          else void load("cachedOnly");
        },
        () => {}, // The reference endpoint is optional; keep using the cached rows.
      );
    },
    [catalog, client, discovery, enabled],
  );

  useEffect(() => {
    if (!enabled) return;
    const unsubscribe = discovery.subscribe((_id, state) => {
      render((version) => version + 1);
      if (
        state?.phase === "succeeded" ||
        state?.phase === "uncertain" ||
        state?.phase === "alreadyRunning"
      )
        void load();
    });
    void load();
    return () => {
      unsubscribe();
      readAbort.current?.abort();
      readAbort.current = null;
      reference.current?.controller.abort();
      reference.current = null;
    };
  }, [discovery, enabled, load]);

  const providersChanged = useCallback(() => void load(), [load]);
  const providerReady = useCallback(
    (connectionId: string) => {
      void load();
      return discovery.ensure(connectionId);
    },
    [discovery, load],
  );
  const availableProviderIds = useMemo(
    () => (providers === null ? null : new Set(providers.map(({ id }) => id))),
    [providers],
  );
  const failedIds = providers?.filter(({ id }) => discovery.get(id)?.phase === "failed") ?? [];
  const retry = async () => {
    await Promise.all([
      ...failedIds.map(({ id }) => discovery.retry(id)),
      readError ? load() : undefined,
    ]);
  };
  const states = providers?.map(({ id }) => discovery.get(id)) ?? [];
  const discoveryError =
    states.find((state) => state?.phase === "failed") ??
    states.find((state) => state?.phase === "uncertain");

  return {
    options,
    hasProviders: providers === null ? null : providers.length > 0,
    availableProviderIds,
    availableConnections: providers,
    loading,
    refreshing: states.some((state) => state?.phase === "refreshing"),
    error:
      readError ?? (discoveryError && "message" in discoveryError ? discoveryError.message : null),
    canRetry: readError !== null || failedIds.length > 0,
    providersChanged,
    providerReady,
    retry,
  };
}

export function replaceProviderOptions(
  current: ModelOption[],
  { providers, options, successfulProviderIds }: ModelCatalogRead,
): ModelOption[] {
  if (!providers || !options) return current;
  // Keep old rows only for still-available providers whose cached read failed.
  const retain = new Set(providers.map(({ id }) => id));
  for (const id of successfulProviderIds) retain.delete(id);
  if (!retain.size) return sortModelPickerOptions(options);
  return sortModelPickerOptions([
    ...options,
    ...current.filter(({ connectionId }) => retain.has(connectionId)),
  ]);
}
