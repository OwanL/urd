const blobByteLimit = 12 * 1024 * 1024;
const blobEntryLimit = 8;

// Keep validated, encoded bytes for the active surface, not its decoded pixels or object URLs.
export class TranscriptImageBlobs {
  private entries = new Map<string, Blob>();
  private bytes = 0;
  private closed = false;

  read(key: string): Blob | undefined {
    const blob = this.entries.get(key);
    if (!blob) return;
    this.entries.delete(key);
    this.entries.set(key, blob);
    return blob;
  }

  remember(key: string, blob: Blob): void {
    if (this.closed || blob.size > blobByteLimit || this.read(key)) return;
    for (const [oldest, retained] of this.entries) {
      if (this.entries.size < blobEntryLimit && this.bytes + blob.size <= blobByteLimit) break;
      this.entries.delete(oldest);
      this.bytes -= retained.size;
    }
    this.entries.set(key, blob);
    this.bytes += blob.size;
  }

  close(): void {
    this.closed = true;
    this.entries.clear();
    this.bytes = 0;
  }
}
