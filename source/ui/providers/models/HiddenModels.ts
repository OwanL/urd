import { useEffect, useState } from "preact/hooks";

interface ModelIdentity {
  connectionId: string;
  modelId: string;
}

const storageKey = "urd.hidden-models";
const changes = new EventTarget();

export function hiddenModelKey({ connectionId, modelId }: ModelIdentity): string {
  return JSON.stringify([connectionId, modelId]);
}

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

function readModels(storage: Storage): ModelIdentity[] {
  const saved = storage.getItem(storageKey);
  if (saved === null) return [];
  try {
    const value: unknown = JSON.parse(saved);
    if (
      typeof value === "object" &&
      value !== null &&
      "version" in value &&
      value.version === 1 &&
      "models" in value &&
      Array.isArray(value.models) &&
      value.models.every(isModelIdentity)
    )
      return value.models;
  } catch {
    // Corrupt browser preferences are treated like an incompatible version.
  }
  return [];
}

function readHiddenModelKeys(): ReadonlySet<string> {
  try {
    return new Set(readModels(window.localStorage).map(hiddenModelKey));
  } catch {
    return new Set();
  }
}

export function useHiddenModelKeys(): ReadonlySet<string> {
  const [keys, setKeys] = useState(readHiddenModelKeys);
  useEffect(() => {
    const sync = () => setKeys(readHiddenModelKeys());
    const syncStorage = (event: StorageEvent) => {
      if (event.key === null || event.key === storageKey) sync();
    };
    changes.addEventListener("change", sync);
    window.addEventListener("storage", syncStorage);
    sync();
    return () => {
      changes.removeEventListener("change", sync);
      window.removeEventListener("storage", syncStorage);
    };
  }, []);
  return keys;
}

export function setModelHidden({ connectionId, modelId }: ModelIdentity, hidden: boolean): boolean {
  try {
    const storage = window.localStorage;
    const models = readModels(storage).filter(
      (model) => model.connectionId !== connectionId || model.modelId !== modelId,
    );
    if (hidden) models.push({ connectionId, modelId });
    storage.setItem(storageKey, JSON.stringify({ version: 1, models }));
  } catch {
    return false;
  }
  changes.dispatchEvent(new Event("change"));
  return true;
}
