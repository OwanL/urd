import {
  isCounter,
  type ProjectedTranscriptSupportManifest,
} from "./ProjectedTranscriptProtocol.ts";
import type { ProjectedTranscriptLayout } from "./ProjectedTranscriptFrames.ts";
import { TranscriptSupportDigest } from "./TranscriptSupportDigest.ts";

const maxValueBytes = 2 * 1024 * 1024;
const maxValueUnits = 1_310_720;
const maxValues = 256;
const headerBytes = 68;
const wireBudget = maxValueBytes + maxValues * headerBytes;
const streamSlice = 32 * 1024;
const digestPattern = /^[0-9A-F]{64}$/u;
const idPattern = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/iu;

export class InvalidTranscriptSupport extends Error {
  constructor() {
    super("Transcript metadata is missing or invalid.");
  }
}

export class TranscriptSupportBudgetExceeded extends Error {
  constructor() {
    super("Transcript metadata exceeds the viewport memory limit.");
  }
}

export class TranscriptSupportUnavailable extends Error {
  constructor() {
    super("Transcript metadata is unavailable.");
  }
}

export interface VerifiedTranscriptSupport {
  readonly values: ReadonlyMap<string, string>;
  readonly byteLengths: ReadonlyMap<string, number>;
  readonly stringBytes: number;
  readonly nativeBytes: number;
  readonly urlScratch: number;
}

interface SupportUse {
  count: number;
  destination: boolean;
}

export type TranscriptSupportRequirements = ReadonlyMap<string, SupportUse>;

const valueKinds = new Set([
  "destination",
  "title",
  "language",
  "fenceInfo",
  "orderedStart",
  "imageKey",
]);

export const emptyTranscriptSupport: VerifiedTranscriptSupport = {
  values: new Map(),
  byteLengths: new Map(),
  stringBytes: 0,
  nativeBytes: 0,
  urlScratch: 0,
};

export type FetchTranscriptSupport = (
  stream: string,
  requestId: string,
  supportId: string,
  signal: AbortSignal,
) => Promise<Response>;

export function fetchTranscriptSupport(origin: URL, fetcher = fetch): FetchTranscriptSupport {
  return (stream, requestId, supportId, signal) => {
    const path = `/api/events/${encodeURIComponent(stream)}/transcript/${encodeURIComponent(requestId)}/support/${encodeURIComponent(supportId)}`;
    return fetcher(new URL(path, origin), {
      method: "GET",
      headers: { "X-Urd-Client": "browser", Accept: "application/octet-stream" },
      cache: "no-store",
      credentials: "omit",
      redirect: "error",
      signal,
    });
  };
}

// Kept out of the session event's shallow type guard so an invalid manifest reaches the
// matching watch as an explicit failure, rather than silently losing a sequence.
export function validateSupportManifest(value: ProjectedTranscriptSupportManifest): void {
  if (
    typeof value?.id !== "string" ||
    !idPattern.test(value.id) ||
    value.id === "00000000-0000-0000-0000-000000000000" ||
    !isCounter(value.byteLength) ||
    value.byteLength < headerBytes
  )
    throw new InvalidTranscriptSupport();
  if (value.byteLength > wireBudget) throw new TranscriptSupportBudgetExceeded();
}

export function requiredTranscriptSupport(
  window: ProjectedTranscriptLayout,
): TranscriptSupportRequirements {
  const required = new Map<string, SupportUse>();
  for (const block of window.blocks) {
    if (!block.markdown) continue;
    for (const value of block.markdown.values) {
      const key = value?.key;
      if (key == null) continue;
      if (
        typeof key !== "string" ||
        !digestPattern.test(key) ||
        value.text !== "" ||
        !valueKinds.has(value.kind) ||
        !isCounter(value.context) ||
        value.context === 0 ||
        value.context > block.markdown.contexts.length ||
        !isCounter(value.source?.start) ||
        !isCounter(value.source.end) ||
        value.source.end < value.source.start
      )
        throw new InvalidTranscriptSupport();
      const use = required.get(key) ?? { count: 0, destination: false };
      use.count++;
      use.destination ||= value.kind === "destination";
      required.set(key, use);
      if (required.size > maxValues) throw new TranscriptSupportBudgetExceeded();
    }
  }
  return required;
}

export function reuseTranscriptSupport(
  manifest: ProjectedTranscriptSupportManifest | undefined,
  required: TranscriptSupportRequirements,
  prior: VerifiedTranscriptSupport | undefined,
  applied: VerifiedTranscriptSupport | undefined,
): VerifiedTranscriptSupport | null {
  if (!required.size) {
    if (manifest !== undefined) throw new InvalidTranscriptSupport();
    return emptyTranscriptSupport;
  }
  const headers = required.size * headerBytes;
  if (!manifest || manifest.byteLength < headers) throw new InvalidTranscriptSupport();
  if (manifest.byteLength - headers > maxValueBytes) throw new TranscriptSupportBudgetExceeded();

  const result = new SupportValues(required);
  for (const key of required.keys()) {
    const source = prior?.values.has(key) ? prior : applied;
    const value = source?.values.get(key);
    const bytes = source?.byteLengths.get(key);
    if (value === undefined || bytes === undefined) return null;
    result.add(key, bytes, value);
  }
  if (result.wireBytes !== manifest.byteLength) throw new InvalidTranscriptSupport();
  const verified = result.complete();
  // New use counts are always charged. Keep renderer inputs stable when only the
  // board's layout changed and the exact same digest-to-value map still applies.
  const existing = [prior, applied].find((candidate) => {
    if (candidate?.values.size !== required.size) return false;
    for (const key of required.keys()) if (!candidate.values.has(key)) return false;
    return true;
  });
  return existing
    ? { ...verified, values: existing.values, byteLengths: existing.byteLengths }
    : verified;
}

class SupportValues implements VerifiedTranscriptSupport {
  readonly values = new Map<string, string>();
  readonly byteLengths = new Map<string, number>();
  private utf8Bytes = 0;
  private units = 0;
  stringBytes = 0;
  nativeBytes = 0;
  urlScratch = 0;

  private readonly required: TranscriptSupportRequirements;

  constructor(required: TranscriptSupportRequirements) {
    this.required = required;
  }

  get wireBytes(): number {
    return this.utf8Bytes + this.values.size * headerBytes;
  }

  validateRecord(key: string, length: number): void {
    if (!this.required.has(key) || this.values.has(key)) throw new InvalidTranscriptSupport();
    if (this.utf8Bytes + length > maxValueBytes) throw new TranscriptSupportBudgetExceeded();
  }

  validateUnits(key: string, units: number): void {
    if (this.units + units * this.required.get(key)!.count > maxValueUnits)
      throw new TranscriptSupportBudgetExceeded();
  }

  add(key: string, length: number, value: string): void {
    this.validateRecord(key, length);
    this.validateUnits(key, value.length);
    const use = this.required.get(key)!;
    this.units += value.length * use.count;
    this.utf8Bytes += length;
    this.stringBytes += 2 * value.length + 256; // JS UTF-16 plus digest and the two map entries.
    this.nativeBytes = 2 * this.units;
    if (use.destination) {
      const colon = value.indexOf(":");
      const separator = value.search(/[/?#]/u);
      if (colon >= 0 && (separator < 0 || separator > colon))
        this.urlScratch = Math.max(this.urlScratch, 3 * length);
    }
    this.values.set(key, value);
    this.byteLengths.set(key, length);
  }

  complete(): VerifiedTranscriptSupport {
    return {
      values: this.values,
      byteLengths: this.byteLengths,
      stringBytes: this.stringBytes,
      nativeBytes: this.nativeBytes,
      urlScratch: this.urlScratch,
    };
  }
}

export async function readTranscriptSupport(
  response: Response,
  manifest: ProjectedTranscriptSupportManifest,
  required: TranscriptSupportRequirements,
  signal: AbortSignal,
  charge: (bytes: number) => void,
): Promise<VerifiedTranscriptSupport> {
  const reader = response.body?.getReader();
  let cancellation: Promise<void> | undefined;
  const cancel = () => {
    cancellation ??= reader?.cancel().catch(() => {});
  };
  signal.addEventListener("abort", cancel, { once: true });
  try {
    signal.throwIfAborted();
    // The vault can expire independently of durable history. Only the watch's
    // scoped invalidate/historyChanged control retracts an already applied board.
    if (response.status === 404 || response.status === 409)
      throw new TranscriptSupportUnavailable();
    if (
      response.status !== 200 ||
      response.headers.get("content-type") !== "application/octet-stream" ||
      response.headers.get("content-length") !== String(manifest.byteLength) ||
      !reader
    )
      throw new InvalidTranscriptSupport();

    // No whole-response buffering. At most one exact-sized record beside the active fetch chunk.
    const header = new Uint8Array(headerBytes);
    const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });
    const result = new SupportValues(required);
    let totalBytes = 0;
    let headerRead = 0;
    let previousKey = "";
    let record: Uint8Array | null = null;
    let recordRead = 0;
    let recordUnits = 0;
    let digest = new TranscriptSupportDigest();
    let workStarted = performance.now();
    while (true) {
      signal.throwIfAborted();
      const next = await reader.read();
      signal.throwIfAborted();
      if (next.done) break;
      const chunk = next.value;
      totalBytes += chunk.byteLength;
      if (totalBytes > manifest.byteLength) throw new InvalidTranscriptSupport();
      charge(result.stringBytes + (record?.byteLength ?? 0) + chunk.byteLength);
      let offset = 0;
      while (offset < chunk.byteLength) {
        if (performance.now() - workStarted >= 6) {
          await new Promise<void>((resolve) => setTimeout(resolve, 0));
          signal.throwIfAborted();
          workStarted = performance.now();
        }
        if (record === null) {
          const take = Math.min(headerBytes - headerRead, chunk.byteLength - offset);
          header.set(chunk.subarray(offset, offset + take), headerRead);
          headerRead += take;
          offset += take;
          if (headerRead < headerBytes) continue;
          const key = String.fromCharCode(...header.subarray(0, 64));
          if (!digestPattern.test(key) || key <= previousKey) throw new InvalidTranscriptSupport();
          previousKey = key;
          const length = new DataView(header.buffer).getUint32(64);
          if (length > manifest.byteLength - (totalBytes - chunk.byteLength + offset))
            throw new InvalidTranscriptSupport();
          result.validateRecord(key, length);
          charge(result.stringBytes + length + chunk.byteLength);
          record = new Uint8Array(length);
          digest = new TranscriptSupportDigest();
        }
        const take = Math.min(
          record.byteLength - recordRead,
          chunk.byteLength - offset,
          streamSlice,
        );
        const bytes = chunk.subarray(offset, offset + take);
        record.set(bytes, recordRead);
        digest.update(bytes);
        // The strict decoder below validates the sequence; count UTF-16 units first
        // to bound allocations before decoding even a record right at the byte limit.
        for (const byte of bytes) {
          if (byte < 0x80 || byte >= 0xc0) recordUnits += byte >= 0xf0 ? 2 : 1;
        }
        result.validateUnits(previousKey, recordUnits);
        recordRead += take;
        offset += take;
        if (recordRead < record.byteLength) continue;
        if (digest.finish() !== previousKey) throw new InvalidTranscriptSupport();
        charge(result.stringBytes + record.byteLength + chunk.byteLength + 2 * recordUnits + 256);
        let value: string;
        try {
          value = decoder.decode(record);
        } catch {
          throw new InvalidTranscriptSupport();
        }
        result.add(previousKey, record.byteLength, value);
        record = null;
        recordUnits = recordRead = headerRead = 0;
        charge(result.stringBytes + chunk.byteLength);
      }
      charge(result.stringBytes + (record?.byteLength ?? 0));
    }
    if (
      record ||
      headerRead ||
      totalBytes !== manifest.byteLength ||
      result.values.size !== required.size
    )
      throw new InvalidTranscriptSupport();
    return result.complete();
  } finally {
    signal.removeEventListener("abort", cancel);
    // Do not retain an error body or leave its independent read draining in parallel.
    cancel();
    await cancellation;
    reader?.releaseLock();
  }
}
