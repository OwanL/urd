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
