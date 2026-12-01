import type { ModelIdentity } from "./PreferencesClient.ts";

const storageKey = "urd.hidden-models";

function isModelIdentity(entry: unknown): entry is ModelIdentity {
  return (
    typeof entry === "object" &&
    entry !== null &&
    "connectionId" in entry &&
    typeof entry.connectionId === "string" &&
    "modelId" in entry &&
    typeof entry.modelId === "string"
  );
}

export function readLegacyHiddenModels(): {
  models: readonly ModelIdentity[];
  clear(): void;
} | null {
  try {
    const storage = window.localStorage;
    const saved = storage.getItem(storageKey);
    if (saved === null) return null;
    const value: unknown = JSON.parse(saved);
    if (
      typeof value !== "object" ||
      value === null ||
      !("version" in value) ||
      value.version !== 1 ||
      !("models" in value) ||
      !Array.isArray(value.models) ||
      !value.models.every(isModelIdentity)
    )
      return null;
    return {
      models: value.models,
      clear() {
        try {
          if (storage.getItem(storageKey) === saved) storage.removeItem(storageKey);
        } catch {
          // The profile already holds these entries. A later import is idempotent.
        }
      },
    };
  } catch {
    return null;
  }
}
