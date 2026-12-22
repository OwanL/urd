import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionIdPage } from "../sessions/SessionIdPage.ts";
import { enumerateSessionPages } from "../sessions/SessionPages.ts";

interface DiscoverySnapshot {
  readonly knownAtStart: readonly string[];
  readonly listed: ReadonlySet<string>;
  readonly latestSelection: LlmSelection | null;
}

interface DiscoveryCallbacks {
  knownIds(): readonly string[];
  reconciled(snapshot: DiscoverySnapshot): void;
  failed(cause: unknown): void;
}

const initialRetryDelay = 500;
const maxRetryDelay = 5_000;

// One complete membership read at a time. Invalidation during a read requires a newer read.
export class WorkspaceDiscovery {
  private reading: AbortController | null = null;
  private refreshPending = false;
  private retry: ReturnType<typeof setTimeout> | null = null;
  private retryDelay = initialRetryDelay;
  private readonly client: Pick<SessionClient, "list">;
  private readonly callbacks: DiscoveryCallbacks;

  constructor(client: Pick<SessionClient, "list">, callbacks: DiscoveryCallbacks) {
    this.client = client;
    this.callbacks = callbacks;
  }

  refresh(): void {
    this.cancelRetry();
    if (this.reading) {
      this.refreshPending = true;
      return;
    }
    const read = new AbortController();
    this.reading = read;
    this.refreshPending = false;
    void this.read(read);
  }

  pause(): void {
    this.reading?.abort();
    this.reading = null;
    this.cancelRetry();
    this.retryDelay = initialRetryDelay;
  }

  private async read(read: AbortController): Promise<void> {
    const knownAtStart = this.callbacks.knownIds();
    const listed = new Set<string>();
    let initialPage: SessionIdPage | undefined;
    let failed = false;
    try {
      for await (const page of enumerateSessionPages(this.client, read.signal)) {
        if (this.refreshPending) return;
        initialPage ??= page;
        for (const id of page.sessionIds) listed.add(id);
      }
      if (read.signal.aborted || this.refreshPending) return;
      if (!initialPage) throw new Error("The server did not return a chat list.");
      this.callbacks.reconciled({
        knownAtStart,
        listed,
        latestSelection: initialPage.latestLlmSelection ?? null,
      });
      this.retryDelay = initialRetryDelay;
    } catch (cause) {
      if (!read.signal.aborted && !this.refreshPending) {
        failed = true;
        this.callbacks.failed(cause);
      }
    } finally {
      if (this.reading === read) {
        this.reading = null;
        if (this.refreshPending) this.refresh();
        else if (failed) {
          this.retry = setTimeout(() => this.refresh(), this.retryDelay);
          this.retryDelay = Math.min(this.retryDelay * 2, maxRetryDelay);
        }
      }
    }
  }

  private cancelRetry(): void {
    if (this.retry === null) return;
    clearTimeout(this.retry);
    this.retry = null;
  }
}
