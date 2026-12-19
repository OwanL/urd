import { ProfileSecretsClient } from "../profile-secrets/ProfileSecretsClient.ts";
import { requestEmpty, requestJson } from "../http/Requests.ts";
import type { CustomProviderSettings, ProviderConnection } from "./ProviderConnection.ts";
import type { ProviderCredentialStatus, ProviderDisconnectResult } from "./ProviderCredentials.ts";
import type { ProviderSignIn } from "./ProviderSignIn.ts";
import type { ProviderHealth } from "./ProviderHealth.ts";
import type { ProviderModelCatalog } from "./ProviderModels.ts";
import { ProviderCatalogDiscovery } from "./models/ProviderCatalogDiscovery.ts";
import type { ModelSettings } from "./ModelSettings.ts";
import type { ModelBucket } from "../preferences/PreferencesClient.ts";

export interface BucketSuggestions {
  readonly connection: ProviderConnection;
  readonly assignments: readonly { readonly bucket: ModelBucket; readonly modelId: string }[];
}

// Offline reads never trigger discovery; the catalog coordinator owns discovery POSTs.
export class ProviderClient {
  private readonly origin: string;
  readonly profileSecrets: ProfileSecretsClient;
  readonly catalogDiscovery = new ProviderCatalogDiscovery((id) =>
    this.refreshModels(id, { waitForActive: true }),
  );

  constructor(origin: URL) {
    this.origin = origin.origin;
    this.profileSecrets = new ProfileSecretsClient(origin);
  }

  list(signal?: AbortSignal): Promise<readonly ProviderConnection[]> {
    return requestJson(this.url(""), "GET", undefined, signal);
  }

  getHealth(signal?: AbortSignal): Promise<readonly ProviderHealth[]> {
    return requestJson(this.url("/health"), "GET", undefined, signal);
  }

  listAvailable(signal?: AbortSignal): Promise<readonly ProviderConnection[]> {
    return requestJson(this.url("/available"), "GET", undefined, signal);
  }

  get(connectionId: string, signal?: AbortSignal): Promise<ProviderConnection> {
    return requestJson(this.url(`/${encodeURIComponent(connectionId)}`), "GET", undefined, signal);
  }

  createChatGpt(name: string): Promise<ProviderConnection> {
    return requestJson(this.url("/chatgpt"), "POST", { name });
  }

  createGitHubCopilot(name: string): Promise<ProviderConnection> {
    return requestJson(this.url("/github-copilot"), "POST", { name });
  }

  createOpenAI(name: string): Promise<ProviderConnection> {
    return requestJson(this.url("/openai"), "POST", { name });
  }

  createCustom(settings: CustomProviderSettings): Promise<ProviderConnection> {
    return requestJson(this.url("/custom"), "POST", settings);
  }

  rename(connectionId: string, name: string, expectedName: string): Promise<ProviderConnection> {
    return requestJson(this.url(`/${encodeURIComponent(connectionId)}/rename`), "POST", {
      name,
      expectedName,
    });
  }

  updateCustom(
    connectionId: string,
    expected: ProviderConnection,
    settings: CustomProviderSettings,
  ): Promise<ProviderConnection> {
    return requestJson(this.url(`/${encodeURIComponent(connectionId)}/custom-settings`), "POST", {
      expected,
      settings,
    });
  }

  remove(connectionId: string): Promise<void> {
    return requestEmpty(this.url(`/${encodeURIComponent(connectionId)}/remove`), "POST", {});
  }

  getCredentials(connectionId: string, signal?: AbortSignal): Promise<ProviderCredentialStatus> {
    return requestJson(
      this.url(`/${encodeURIComponent(connectionId)}/credentials`),
      "GET",
      undefined,
      signal,
    );
  }

  setApiKey(connection: ProviderConnection, apiKey: string): Promise<ProviderCredentialStatus> {
    return requestJson(this.url(`/${encodeURIComponent(connection.id)}/api-key`), "POST", {
      connection,
      apiKey,
    });
  }

  beginSignIn(connectionId: string): Promise<ProviderSignIn> {
    return requestJson(this.url(`/${encodeURIComponent(connectionId)}/sign-in`), "POST", {});
  }

  getSignIn(signInId: string, signal?: AbortSignal): Promise<ProviderSignIn> {
    return requestJson(
      this.url(`/sign-ins/${encodeURIComponent(signInId)}`),
      "GET",
      undefined,
      signal,
    );
  }

  cancelSignIn(signInId: string): Promise<ProviderSignIn> {
    return requestJson(this.url(`/sign-ins/${encodeURIComponent(signInId)}/cancel`), "POST", {});
  }

  disconnect(connectionId: string): Promise<ProviderDisconnectResult> {
    return requestJson(this.url(`/${encodeURIComponent(connectionId)}/disconnect`), "POST", {});
  }

  getModels(connectionId: string, signal?: AbortSignal): Promise<ProviderModelCatalog> {
    return requestJson(
      this.url(`/${encodeURIComponent(connectionId)}/models`),
      "GET",
      undefined,
      signal,
    );
  }

  observeModelReference(
    since: string | null,
    signal?: AbortSignal,
  ): Promise<{ readonly changed: boolean }> {
    const url = this.url("/model-reference");
    if (since !== null) url.searchParams.set("since", since);
    return requestJson(url, "GET", undefined, signal);
  }

  refreshModels(
    connectionId: string,
    options?: { readonly waitForActive?: boolean },
  ): Promise<ProviderModelCatalog> {
    const url = this.url(`/${encodeURIComponent(connectionId)}/models/refresh`);
    if (options?.waitForActive) url.searchParams.set("waitForActive", "true");
    return requestJson(url, "POST", {});
  }

  getBucketSuggestions(connectionId: string, signal?: AbortSignal): Promise<BucketSuggestions> {
    return requestJson(
      this.url(`/${encodeURIComponent(connectionId)}/bucket-suggestions`),
      "GET",
      undefined,
      signal,
    );
  }

  confirmBucketSuggestions(proposal: BucketSuggestions): Promise<void> {
    return requestEmpty(
      this.url(`/${encodeURIComponent(proposal.connection.id)}/bucket-suggestions`),
      "POST",
      proposal,
    );
  }

  getModelSettings(connectionId: string, signal?: AbortSignal): Promise<readonly ModelSettings[]> {
    return requestJson(
      this.url(`/${encodeURIComponent(connectionId)}/model-settings`),
      "GET",
      undefined,
      signal,
    );
  }

  saveModelSettings(settings: ModelSettings): Promise<ModelSettings> {
    return requestJson(
      this.url(`/${encodeURIComponent(settings.connectionId)}/model-settings`),
      "POST",
      settings,
    );
  }

  private url(path: string): URL {
    return new URL(`/api/providers${path}`, this.origin);
  }
}
