import assert from "node:assert/strict";
import test from "node:test";
import { ModelOptions, selectModelOption } from "../../../src/providers/models/ModelOptions.ts";
import { replaceProviderOptions } from "../../../src/providers/models/useModelOptions.ts";
import type { ProviderConnection } from "../../../src/providers/ProviderConnection.ts";
import { openCodeGoPreset } from "../../../src/providers/OpenCodeGo.ts";
import type { ProviderModelCatalog } from "../../../src/providers/ProviderModels.ts";
import type { ModelSettings } from "../../../src/providers/ModelSettings.ts";

const firstConnection: ProviderConnection = {
  id: "10000000-0000-0000-0000-000000000001",
  name: "First provider",
  route: "custom",
  api: "openAIResponses",
  endpoint: "http://127.0.0.1:1234/v1/",
  authentication: "none",
};
const secondConnection: ProviderConnection = {
  ...firstConnection,
  id: "10000000-0000-0000-0000-000000000002",
  name: "Second provider",
};

function catalog(
  connectionId: string,
  id: string,
  name: string,
  refreshedAt: string | null = null,
): ProviderModelCatalog {
  return { connectionId, refreshedAt, models: [{ id, name }] };
}

void test("picker labels both OpenAI routes without using their saved hostname", async () => {
  const chatGpt: ProviderConnection = {
    ...secondConnection,
    name: "api.openai.com",
    route: "chatGpt",
    endpoint: "https://api.openai.com/v1/",
    authentication: "oAuth",
  };
  const openAI: ProviderConnection = {
    ...chatGpt,
    id: "10000000-0000-0000-0000-000000000003",
    route: "openAI",
    authentication: "apiKey",
  };
  const models = new ModelOptions({
    listAvailable: async () => [firstConnection, chatGpt, openAI],
    getModels: async (id) => catalog(id, "model", "Model"),
    getModelSettings: async () => [],
  });
  const result = await models.readCached(new AbortController().signal);
  assert.deepEqual(
    result.options?.map(({ providerLabel, selection }) => [providerLabel, selection.connection]),
    [
      [firstConnection.name, firstConnection],
      ["OpenAI", chatGpt],
      ["OpenAI", openAI],
    ],
  );
});

void test("catalog reference pricing remains nullable in picker options", async () => {
  const models = new ModelOptions({
    listAvailable: async () => [firstConnection],
    getModels: async (connectionId) => ({
      connectionId,
      refreshedAt: "2026-11-28T00:00:00Z",
      models: [
        {
          id: "priced",
          name: "Priced model",
          price: {
            inputPerMillion: 1.25,
            outputPerMillion: null,
            cachedInputPerMillion: 0.125,
            source: "Reference rates",
            capturedAt: "2026-11-28T00:00:00Z",
          },
        },
        { id: "unknown", name: "Unknown price" },
      ],
    }),
    getModelSettings: async () => [],
  });

  const options = (await models.readCached(new AbortController().signal)).options;
  const option = options?.[0];
  assert.equal(option?.connectionId, firstConnection.id);
  assert.equal(option?.inputPrice, 1.25);
  assert.equal(option?.outputPrice, null);
  assert.equal(option?.cachePrice, 0.125);
  assert.equal(options?.[1]?.inputPrice, null);
  assert.equal(options?.[1]?.outputPrice, null);
  assert.equal(options?.[1]?.cachePrice, null);
});

void test("reference capture stamp requires exact unanimous successful catalog reads", async () => {
  const providers = [firstConnection, secondConnection];
  const scenarios: readonly {
    name: string;
    timestamps: readonly (string | null | undefined)[];
    failedProviderId?: string;
    failedSettingsProviderId?: string;
    expected: string | null;
  }[] = [
    {
      name: "identical non-null timestamp",
      timestamps: ["2026-11-28T00:00:00Z", "2026-11-28T00:00:00Z"],
      expected: "2026-11-28T00:00:00Z",
    },
    {
      name: "mixed timestamps",
      timestamps: ["2026-11-28T00:00:00Z", "2026-11-29T00:00:00Z"],
      expected: null,
    },
    { name: "null timestamp", timestamps: [null, null], expected: null },
    {
      name: "a catalog read preceded the first metadata publication",
      timestamps: [undefined, "2026-11-28T00:00:00Z"],
      expected: null,
    },
    {
      name: "failed provider is excluded from unanimity",
      timestamps: ["2026-11-28T00:00:00Z", "2026-11-29T00:00:00Z"],
      failedProviderId: secondConnection.id,
      expected: "2026-11-28T00:00:00Z",
    },
    {
      name: "settings read failure is excluded from successful catalogs",
      timestamps: ["2026-11-28T00:00:00Z", "2026-11-29T00:00:00Z"],
      failedSettingsProviderId: secondConnection.id,
      expected: "2026-11-28T00:00:00Z",
    },
  ];

  for (const scenario of scenarios) {
    const result = await new ModelOptions({
      listAvailable: async () => providers,
      getModels: async (id) => {
        if (id === scenario.failedProviderId) throw new Error("catalog unavailable");
        const timestamp =
          scenario.timestamps[providers.findIndex((provider) => provider.id === id)];
        return {
          connectionId: id,
          refreshedAt: null,
          ...(timestamp === undefined ? {} : { referenceCapturedAt: timestamp }),
          models: [],
        };
      },
      getModelSettings: async (id) => {
        if (id === scenario.failedSettingsProviderId) throw new Error("settings unavailable");
        return [];
      },
    }).readCached(new AbortController().signal);

    assert.equal(result.referenceCapturedAt, scenario.expected, scenario.name);
  }

  const noSuccessfulProviders = await new ModelOptions({
    listAvailable: async () => [firstConnection],
    getModels: async () => {
      throw new Error("catalog unavailable");
    },
    getModelSettings: async () => [],
  }).readCached(new AbortController().signal);
  assert.equal(noSuccessfulProviders.referenceCapturedAt, null);
  assert.deepEqual(noSuccessfulProviders.successfulProviderIds, []);
});

void test("cached read failures preserve options loaded earlier for only the failed provider", async () => {
  const models = new ModelOptions({
    listAvailable: async () => [firstConnection, secondConnection],
    getModels: async (connectionId) => {
      if (connectionId === secondConnection.id) throw new Error("cached read failed");
      return catalog(connectionId, "cached", "Cached model", "refreshed");
    },
    getModelSettings: async () => [],
  });

  const previous = (
    await new ModelOptions({
      listAvailable: async () => [
        firstConnection,
        secondConnection,
        { ...firstConnection, id: "removed" },
      ],
      getModels: async (id) => catalog(id, "previous", "Previous model"),
      getModelSettings: async () => [],
    }).readCached(new AbortController().signal)
  ).options!;
  const cached = await models.readCached(new AbortController().signal);
  assert.equal(cached.error instanceof Error, true);
  assert.deepEqual(
    cached.options?.map(({ key }) => key),
    [`${firstConnection.id}/cached`],
  );
  assert.deepEqual(cached.successfulProviderIds, [firstConnection.id]);
  const merged = replaceProviderOptions(previous, cached);
  assert.deepEqual(
    merged.map(({ key }) => key),
    [`${firstConnection.id}/cached`, `${secondConnection.id}/previous`],
  );
});

void test("empty provider lists are known and do not attempt discovery", async () => {
  const models = new ModelOptions({
    listAvailable: async () => [],
    getModels: async () => {
      throw new Error("unexpected cache read");
    },
    getModelSettings: async () => [],
  });

  const cached = await models.readCached(new AbortController().signal);
  assert.deepEqual(cached.providers, []);
  assert.deepEqual(cached.options, []);
});

void test("catalog identity defaults and explicit settings are matched without mutation", async () => {
  const connection = Object.freeze({ ...firstConnection });
  const settings: readonly ModelSettings[] = Object.freeze([
    Object.freeze({
      connectionId: connection.id,
      modelId: "gpt-configured",
      family: "anthropic" as const,
      supportsImages: true,
      contextWindow: 16_384,
    }),
    Object.freeze({
      connectionId: connection.id,
      modelId: "claude-default",
      family: "other" as const,
      familyExplicit: false,
      supportsImages: false,
      contextWindow: null,
    }),
    Object.freeze({
      connectionId: "another-connection",
      modelId: "gpt-unconfigured",
      family: "google" as const,
      supportsImages: true,
      contextWindow: null,
    }),
  ]);
  let records = settings;
  const models = new ModelOptions({
    listAvailable: async () => [connection],
    getModels: async () => ({
      connectionId: connection.id,
      refreshedAt: null,
      models: Object.freeze([
        Object.freeze({
          id: "gpt-configured",
          name: "GPT configured",
          contextWindow: 32_768,
          family: "openAI" as const,
          supportsImages: false,
          releaseDate: "2026-09",
        }),
        Object.freeze({
          id: "claude-default",
          name: "Claude default",
          contextWindow: 64_000,
          family: "anthropic" as const,
          supportsImages: true,
        }),
        Object.freeze({
          id: "gpt-unconfigured",
          name: "GPT unmatched",
          contextWindow: null,
          family: "openAI" as const,
        }),
        { id: "text-only", name: "Text only", supportsImages: false },
        { id: "vision", name: "Vision", supportsImages: true },
      ]),
    }),
    getModelSettings: async () => records,
  });

  const result = await models.readCached(new AbortController().signal);
  assert.deepEqual(
    result.options?.map(({ supportsImages, selection }) => [
      selection.family,
      supportsImages,
      selection.supportsImages,
      selection.contextWindow,
    ]),
    [
      ["anthropic", true, true, 16_384],
      ["anthropic", false, false, 64_000],
      ["openAI", null, true, null],
      ["other", false, false, null],
      ["other", true, true, null],
    ],
  );
  assert.equal(result.options?.[0]?.releaseDate, "2026-09");
  assert.equal(result.options?.[0]?.selection.connection, connection);
  assert.equal(Object.isFrozen(connection), true);
  assert.equal(Object.isFrozen(settings[0]), true);
  const chosen = result.options![0]!.selection;
  records = [{ ...settings[0]!, family: "google", supportsImages: false, contextWindow: null }];
  const updated = await models.readCached(new AbortController().signal);
  assert.equal(updated.options?.[0]?.selection.family, "google");
  assert.equal(updated.options?.[0]?.selection.supportsImages, false);
  assert.equal(chosen.family, "anthropic");
  assert.equal(chosen.supportsImages, true);
  assert.equal(chosen.contextWindow, 16_384);
  assert.equal(updated.options?.[0]?.selection.contextWindow, 32_768);
});

void test("authoritative image prohibitions override saved preferences without changing them", async () => {
  const settings: readonly ModelSettings[] = [
    {
      connectionId: firstConnection.id,
      modelId: "prohibited",
      family: "other",
      supportsImages: true,
      contextWindow: null,
    },
    {
      connectionId: firstConnection.id,
      modelId: "advisory",
      family: "other",
      supportsImages: true,
      contextWindow: null,
    },
    {
      connectionId: firstConnection.id,
      modelId: "user-disabled",
      family: "other",
      supportsImages: false,
      contextWindow: null,
    },
  ];
  const models = new ModelOptions({
    listAvailable: async () => [firstConnection],
    getModels: async (connectionId) => ({
      connectionId,
      refreshedAt: null,
      models: [
        {
          id: "prohibited",
          name: "Prohibited",
          supportsImages: true,
          imagesProhibited: true,
        },
        { id: "advisory", name: "Advisory", supportsImages: false },
        { id: "user-disabled", name: "User disabled" },
        { id: "default", name: "Default" },
      ],
    }),
    getModelSettings: async () => settings,
  });

  const options = (await models.readCached(new AbortController().signal)).options!;
  assert.deepEqual(
    options.map(({ supportsImages, selection }) => [supportsImages, selection.supportsImages]),
    [
      [false, false],
      [true, true],
      [false, false],
      [null, true],
    ],
  );
  assert.equal(settings[0]?.supportsImages, true);
  assert.equal(settings[1]?.supportsImages, true);
  assert.equal(settings[2]?.supportsImages, false);
});

void test("catalog reasoning capabilities distinguish missing, empty and provider-specific efforts", async () => {
  const chatGpt = { ...firstConnection, route: "chatGpt" } as const;
  const copilot = { ...secondConnection, route: "gitHubCopilot" } as const;
  const custom = { ...firstConnection, id: "custom" };
  const go = { ...firstConnection, ...openCodeGoPreset, id: "go", name: "Renamed" };
  const openCodeOAuth = {
    ...go,
    id: "go-oauth",
    route: "openCodeGo",
    authentication: "oAuth",
  } as const;
  const openAI = { ...firstConnection, id: "openai", route: "openAI" } as const;
  const models = new ModelOptions({
    listAvailable: async () => [chatGpt, copilot, custom, openAI, go, openCodeOAuth],
    getModels: async (connectionId) => ({
      connectionId,
      refreshedAt: null,
      models:
        connectionId === chatGpt.id
          ? [
              {
                id: "advertised",
                name: "Advertised",
                reasoningEfforts: ["max", "xhigh", "minimal", "unknown"],
              },
              { id: "empty", name: "Empty", reasoningEfforts: [] },
              { id: "missing", name: "Missing" },
              { id: "null", name: "Null", reasoningEfforts: null },
            ]
          : connectionId !== copilot.id
            ? [{ id: "untrusted", name: "Untrusted", reasoningEfforts: ["minimal", "max"] }]
            : [
                {
                  id: "adaptive",
                  name: "Adaptive",
                  api: "anthropicMessages",
                  supportsAdaptiveThinking: true,
                  reasoningEfforts: ["none", "minimal", "low", "xhigh", "max"],
                },
                {
                  id: "not-adaptive",
                  name: "Not adaptive",
                  api: "anthropicMessages",
                  supportsAdaptiveThinking: false,
                  reasoningEfforts: ["high"],
                },
                {
                  id: "unknown",
                  name: "Unknown",
                  api: "anthropicMessages",
                  reasoningEfforts: ["high"],
                },
              ],
    }),
    getModelSettings: async () => [],
  });
  const options = (await models.readCached(new AbortController().signal)).options!;
  assert.deepEqual(
    options.map(({ reasoningEfforts }) => reasoningEfforts),
    [
      ["minimal", "extraHigh", "max"],
      [],
      undefined,
      undefined,
      ["low", "extraHigh", "max"],
      [],
      [],
      undefined,
      undefined,
      ["minimal", "max"],
      ["minimal", "max"],
    ],
  );
  const empty = options.find(({ modelId }) => modelId === "empty")!;
  const missing = options.find(({ modelId }) => modelId === "missing")!;
  assert.equal(selectModelOption(empty, "max").reasoningEffort, "max");
  assert.equal(selectModelOption(empty, "minimal").reasoningEffort, "minimal");
  assert.equal(selectModelOption(missing, "max").reasoningEffort, "high");
});
