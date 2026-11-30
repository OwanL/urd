import type { ModelPickerOption } from "./ModelPicker.tsx";

interface ModelGeneration {
  readonly family: string;
  readonly major: number;
  readonly minor: number;
  readonly patch: number;
}

interface RankedGeneration {
  readonly rank: number;
  readonly generation: ModelGeneration;
}

const identityOrder = new Intl.Collator("en");

export function sortModelPickerOptions(models: readonly ModelPickerOption[]): ModelPickerOption[] {
  const baseline = [...models].sort(
    (left, right) => outputPrice(right) - outputPrice(left) || compareIdentity(left, right),
  );
  const families = new Map<string, RankedGeneration[]>();
  const independent: number[] = [];
  for (const [rank, model] of baseline.entries()) {
    const generation = modelGeneration(model);
    if (!generation) {
      independent.push(rank);
      continue;
    }
    const family = families.get(generation.family);
    if (family) family.push({ rank, generation });
    else families.set(generation.family, [{ rank, generation }]);
  }

  // Each family is a chain, so every option at a newer generation must be emitted
  // before any older one becomes eligible. Equal generations retain baseline order.
  const nextRanks: number[] = [];
  const eligible: number[] = [];
  addChain(independent, nextRanks, eligible);
  for (const family of families.values()) {
    family.sort(
      (left, right) =>
        compareGeneration(right.generation, left.generation) || left.rank - right.rank,
    );
    addChain(
      family.map(({ rank }) => rank),
      nextRanks,
      eligible,
    );
  }

  // The heap contains only chain heads. Always emit the best baseline rank that
  // is eligible now; even an unpriced newer model can hold back a priced sibling.
  eligible.sort((left, right) => left - right);
  const ordered: ModelPickerOption[] = [];
  while (eligible.length) {
    const rank = eligible[0]!;
    ordered.push(baseline[rank]!);
    const next = nextRanks[rank];
    if (next !== undefined) replaceHeapHead(eligible, next);
    else if (eligible.length > 1) replaceHeapHead(eligible, eligible.pop()!);
    else eligible.pop();
  }
  return ordered;
}

function addChain(ranks: number[], nextRanks: number[], eligible: number[]) {
  const head = ranks[0];
  if (head === undefined) return;
  eligible.push(head);
  for (let index = 1; index < ranks.length; index++) {
    nextRanks[ranks[index - 1]!] = ranks[index]!;
  }
}

function replaceHeapHead(heap: number[], rank: number) {
  let parent = 0;
  for (let child = 1; child < heap.length; child = parent * 2 + 1) {
    const sibling = child + 1;
    if (sibling < heap.length && heap[sibling]! < heap[child]!) child = sibling;
    if (rank <= heap[child]!) break;
    heap[parent] = heap[child]!;
    parent = child;
  }
  heap[parent] = rank;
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

function modelGeneration(model: ModelPickerOption): ModelGeneration | null {
  const id = parseGeneration(model.modelId.replace(/^[\w-]+\//, ""));
  const label = parseGeneration(model.modelLabel);
  if (
    id &&
    label &&
    ((!id.family.endsWith(` ${label.family}`) && id.family !== label.family) ||
      compareGeneration(id, label) !== 0)
  )
    return null;
  return id ?? label;
}

function parseGeneration(name: string): ModelGeneration | null {
  const normalized = name
    .trim()
    .toLowerCase()
    .replace(/[ -](?:20\d{6}|20\d{2}-\d{2}-\d{2})$/, "")
    // Anthropic IDs also spell a dotted minor with a hyphen: claude-sonnet-4-6.
    .replace(/^(claude(?:[ -]+[a-z]+)*[ -]*\d{1,2})-(\d{1,2})(?=[ -]|$)/, "$1.$2");
  const match =
    /^([a-z]+(?:[ -]+[a-z]+)*)[ -]*([1-9]\d?)(?:\.(\d{1,2}))?(?:\.(\d{1,2}))?(?:[ -]*([a-z]{2,}(?:[ -]+[a-z]+)*))?$/.exec(
      normalized,
    );
  if (!match) return null;
  const [, prefix, major, minor = "0", patch = "0", suffix = ""] = match;
  const family = `${prefix} ${suffix}`.trim().replace(/[ -]+/g, " ");
  return {
    family,
    major: Number(major),
    minor: Number(minor),
    patch: Number(patch),
  };
}

function compareGeneration(left: ModelGeneration, right: ModelGeneration): number {
  return left.major - right.major || left.minor - right.minor || left.patch - right.patch;
}
