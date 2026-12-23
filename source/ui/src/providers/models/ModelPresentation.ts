// The catalog cache supplies friendly names; uncached historical IDs stay opaque, never guessed.
export function uniqueModelNames(
  options: readonly { modelId: string; modelLabel: string }[],
): ReadonlyMap<string, string> {
  const names = new Map<string, string>();
  const ambiguous = new Set<string>();
  for (const option of options) {
    if (ambiguous.has(option.modelId)) continue;
    const known = names.get(option.modelId);
    if (known === undefined) names.set(option.modelId, option.modelLabel);
    else if (known !== option.modelLabel) {
      names.delete(option.modelId);
      ambiguous.add(option.modelId);
    }
    // An ambiguous name is removed and stays removed; the raw model ID is used instead.
  }
  return names;
}

export function modelDisplayName(
  modelId: string | null | undefined,
  names: ReadonlyMap<string, string> | null,
): string | null {
  if (!modelId) return null;
  return names?.get(modelId) ?? modelId;
}
