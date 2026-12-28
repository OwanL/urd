import { RequestError } from "../../http/RequestError.ts";
import type { ProviderModelCatalog } from "../ProviderModels.ts";
import type { ProviderSignIn } from "../ProviderSignIn.ts";

export type CatalogDiscoveryState =
  | { readonly phase: "refreshing" | "succeeded" | "suppressed" }
  | { readonly phase: "failed" | "uncertain" | "alreadyRunning"; readonly message: string };

type DiscoveryListener = (
  id: string,
  state: CatalogDiscoveryState | undefined,
  catalog?: ProviderModelCatalog,
) => void;

interface DiscoveryEntry {
  generation: number;
  state?: CatalogDiscoveryState | undefined;
  pending?: { readonly generation: number; readonly result: Promise<boolean> } | undefined;
  serverSignInPending?: boolean;
  replacement?: CatalogDiscoveryState | undefined;
}

// One discovery attempt per ready connection; only an acknowledged failure can be retried.
export class ProviderCatalogDiscovery {
  private readonly entries = new Map<string, DiscoveryEntry>();
  private readonly listeners = new Set<DiscoveryListener>();

  private readonly refresh: (id: string) => Promise<ProviderModelCatalog>;

  constructor(refresh: (id: string) => Promise<ProviderModelCatalog>) {
    this.refresh = refresh;
  }

  get(id: string): CatalogDiscoveryState | undefined {
    return this.entries.get(id)?.state;
  }

  subscribe(listener: DiscoveryListener): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  ensure(id: string): Promise<boolean> {
    const entry = this.entry(id);
    if (entry.serverSignInPending) return Promise.resolve(false);
    if (entry.pending) {
      const { generation } = entry;
      if (entry.pending.generation === generation) return entry.pending.result;
      // Only a genuine binding or grant change can admit a replacement attempt later.
      return entry.pending.result.then(() =>
        this.entries.get(id) === entry && entry.generation === generation ? this.ensure(id) : false,
      );
    }
    if (entry.state) return Promise.resolve(entry.state.phase === "succeeded");
    return this.start(id, entry);
  }

  retry(id: string): Promise<boolean> {
    const entry = this.entries.get(id);
    if (!entry || entry.pending || entry.serverSignInPending || entry.state?.phase !== "failed")
      return Promise.resolve(false);
    return this.start(id, entry);
  }

  invalidate(id: string): void {
    if (this.entries.has(id)) this.retire(id);
  }

  suppress(id: string): void {
    this.retire(id, { phase: "suppressed" });
  }

  private retire(id: string, replacement?: CatalogDiscoveryState): void {
    const entry = this.entry(id);
    entry.serverSignInPending = false;
    if (entry.pending) {
      entry.generation++;
      entry.replacement = replacement;
    } else if (replacement) this.publish(id, entry, replacement);
    else {
      this.entries.delete(id);
      this.notify(id);
    }
  }

  observeServerRefreshedSignIn(signIn: ProviderSignIn): void {
    const id = signIn.connectionId;
    const entry = this.entry(id);
    entry.serverSignInPending = signIn.status === "pending" || signIn.status === "completing";
    if (signIn.status !== "completed") return;
    const state: CatalogDiscoveryState = signIn.catalogRefreshFailed
      ? { phase: "failed", message: "Signed in, but models could not be refreshed." }
      : { phase: "succeeded" };
    this.retire(id, state);
  }

  private entry(id: string): DiscoveryEntry {
    let entry = this.entries.get(id);
    if (!entry) {
      entry = { generation: 0 };
      this.entries.set(id, entry);
    }
    return entry;
  }

  private start(id: string, entry: DiscoveryEntry): Promise<boolean> {
    const { generation } = entry;
    const result = Promise.resolve().then(async () => {
      let state: CatalogDiscoveryState;
      let catalog: ProviderModelCatalog | undefined;
      try {
        const refreshed = await this.refresh(id);
        if (
          refreshed.connectionId !== id ||
          !refreshed.refreshedAt ||
          !Array.isArray(refreshed.models)
        )
          throw new TypeError("Server did not acknowledge a refreshed catalog.");
        catalog = refreshed;
        state = { phase: "succeeded" };
      } catch (error) {
        state = discoveryFailure(error);
      }
      entry.pending = undefined;
      const current = entry.generation === generation;
      const replacement = entry.replacement;
      entry.replacement = undefined;
      this.publish(id, entry, current ? state : replacement, current ? catalog : undefined);
      return current && state.phase === "succeeded";
    });
    entry.pending = { generation, result };
    this.publish(id, entry, { phase: "refreshing" });
    return result;
  }

  private publish(
    id: string,
    entry: DiscoveryEntry,
    state?: CatalogDiscoveryState,
    catalog?: ProviderModelCatalog,
  ): void {
    entry.state = state;
    this.notify(id, catalog);
  }

  private notify(id: string, catalog?: ProviderModelCatalog): void {
    const state = this.get(id);
    for (const listener of this.listeners) listener(id, state, catalog);
  }
}

function discoveryFailure(error: unknown): CatalogDiscoveryState {
  if (error instanceof RequestError) {
    const body = error.responseBody;
    const code = body && typeof body === "object" && "error" in body ? body.error : undefined;
    if (error.status === 409 && code === "catalogRefreshInProgress")
      return { phase: "alreadyRunning", message: "Another client had already started a refresh." };
    if (
      [400, 404, 409, 415, 422, 504].includes(error.status) ||
      (error.status === 502 &&
        (code === "providerUnavailable" ||
          code === "invalidProviderResponse" ||
          code === "rateLimited"))
    ) {
      const message =
        code === "planAccessDenied"
          ? "The provider denied access to its model list."
          : `Could not refresh models (HTTP ${error.status}).`;
      return { phase: "failed", message };
    }
  }
  return { phase: "uncertain", message: "Could not confirm the model refresh result." };
}
