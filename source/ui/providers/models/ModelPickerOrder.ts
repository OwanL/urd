import type { ModelPickerOption } from "./ModelOptions.ts";

const identityOrder = new Intl.Collator("en");

export function sortModelPickerOptions<T extends ModelPickerOption>(models: readonly T[]): T[] {
  return models
    .map((model) => ({ model, date: releaseDay(model.releaseDate) ?? "" }))
    .sort(
      (left, right) =>
        (left.date < right.date ? 1 : left.date > right.date ? -1 : 0) ||
        outputPrice(right.model) - outputPrice(left.model) ||
        compareIdentity(left.model, right.model),
    )
    .map(({ model }) => model);
}

interface LineageReleases {
  newestDay: string;
  endByVersion: Map<string, string>;
}

// Only visible models can displace an older option; user-hidden rows are handled separately.
export function olderModelKeys(
  models: readonly ModelPickerOption[],
  selectedKey: string | null,
): Set<string> {
  const lineages = new Map<string, LineageReleases>();
  const candidates: { key: string; lineage: LineageReleases; version: string }[] = [];
  for (const model of models) {
    const identity = lineageIdentity(model);
    const day = releaseDay(model.releaseDate);
    if (!identity || !day) continue;
    let lineage = lineages.get(identity.lineage);
    if (!lineage) {
      lineage = { newestDay: day, endByVersion: new Map() };
      lineages.set(identity.lineage, lineage);
    }
    if (day > lineage.newestDay) lineage.newestDay = day;
    // A release may have multiple provider rows or overlap another within the same month.
    const end = model.releaseDate?.length === 7 ? `${model.releaseDate}-31` : day;
    if (end > (lineage.endByVersion.get(identity.version) ?? ""))
      lineage.endByVersion.set(identity.version, end);
    candidates.push({ key: model.key, lineage, version: identity.version });
  }
  const older = new Set<string>();
  for (const { key, lineage, version } of candidates) {
    if (key !== selectedKey && lineage.newestDay > lineage.endByVersion.get(version)!)
      older.add(key);
  }
  return older;
}

function lineageIdentity(model: ModelPickerOption) {
  const id = model.canonicalModelId?.toLowerCase();
  const series = model.modelSeries?.trim().toLowerCase();
  if (!id || !series) return null;
  const [maker, slug, extra] = id.split("/");
  if (!maker || !slug || extra !== undefined) return null;

  const normalize = (value: string) =>
    maker === "anthropic"
      ? value.replace(/^(claude(?:-[a-z]+)*-\d{1,2})-(\d{1,2})(?=-|$)/, "$1.$2")
      : value;
  const canonicalSlug = normalize(slug);
  const rawId = model.modelId.toLowerCase();
  const rowSlug = normalize(rawId.startsWith(`${maker}/`) ? rawId.slice(maker.length + 1) : rawId);
  // Never strip a size, snapshot or variant. Ollama's cloud transport suffix is not a variant.
  if (rowSlug !== canonicalSlug && rowSlug.replace(/[:-]cloud$/, "") !== canonicalSlug) return null;

  const match = /^([a-z]+(?:-[a-z]+)*-?)([1-9]\d?(?:\.\d{1,2}){0,2})(-[a-z]+(?:-[a-z]+)*)?$/.exec(
    canonicalSlug,
  );
  if (!match) return null;
  const [, prefix, version, suffix = ""] = match;
  return {
    lineage: JSON.stringify([maker, series, prefix, suffix]),
    version: version!.replace(/(?:\.0)+$/, ""),
  };
}

function releaseDay(date: string | null | undefined): string | null {
  if (!date || date.startsWith("0000-") || !/^\d{4}-\d{2}(?:-\d{2})?$/.test(date)) return null;
  const day = date.length === 7 ? `${date}-01` : date;
  const parsed = new Date(`${day}T00:00:00Z`);
  return Number.isFinite(parsed.getTime()) && parsed.toISOString().startsWith(day) ? day : null;
}

function outputPrice(model: ModelPickerOption): number {
  const price = model.outputPrice;
  return price !== null && Number.isFinite(price) && price >= 0 ? price : -1;
}

function compareIdentity(left: ModelPickerOption, right: ModelPickerOption): number {
  return (
    compareText(left.providerLabel, right.providerLabel) ||
    compareText(left.modelLabel, right.modelLabel) ||
    compareText(left.modelId, right.modelId) ||
    compareText(left.connectionId, right.connectionId)
  );
}

function compareText(left: string, right: string): number {
  if (left === right) return 0;
  return identityOrder.compare(left, right) || (left < right ? -1 : 1);
}
