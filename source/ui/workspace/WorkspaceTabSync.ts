import {
  changeTabLayout,
  type WorkspaceTabChange,
  type WorkspaceTabLayout,
} from "./WorkspaceTabs.ts";
import type { WorkspaceTabsClient } from "./WorkspaceTabsClient.ts";

export interface WorkspaceTabView {
  layout: WorkspaceTabLayout | null;
  canArrange: boolean;
  error: string | null;
  readFailed: boolean;
}

const maxPendingChanges = 32;

// One optimistic writer per client. An invalidation schedules a read, never a replay.
export class WorkspaceTabSync {
  private confirmed: WorkspaceTabLayout | null = null;
  private readonly pending: WorkspaceTabChange[] = [];
  private readonly returns = new Map<string, number>();
  private reading: AbortController | null = null;
  private refreshPending = false;
  private writing = false;
  private closed = false;
  private needsRead = true;
  private readFailed = false;
  private changeError: string | null = null;

  private readonly client: Pick<WorkspaceTabsClient, "read" | "change">;
  private readonly publish: (view: WorkspaceTabView) => void;

  constructor(
    client: Pick<WorkspaceTabsClient, "read" | "change">,
    publish: (view: WorkspaceTabView) => void,
  ) {
    this.client = client;
    this.publish = publish;
  }

  get view(): WorkspaceTabView {
    let layout = this.confirmed;
    if (layout) {
      for (const [id] of this.orderedReturns()) layout = returnRegularTab(layout, id);
      layout = this.pending.reduce(changeTabLayout, layout);
    }
    return {
      layout,
      canArrange:
        layout !== null &&
        !this.needsRead &&
        !this.returns.size &&
        this.pending.length < maxPendingChanges,
      error: this.readFailed ? "Tab layout could not be loaded." : this.changeError,
      readFailed: this.readFailed,
    };
  }

  returnTab = (id: string, revision: number): void => {
    if (this.closed || revision <= (this.returns.get(id) ?? this.confirmed?.revision ?? 0)) return;
    this.returns.set(id, revision);
    if (this.confirmed) this.acceptLayout(this.confirmed);
    this.publish(this.view);
    if (this.returns.size) this.refresh();
  };

  private orderedReturns() {
    return [...this.returns].sort((a, b) => a[1] - b[1]);
  }

  private acceptLayout(layout: WorkspaceTabLayout) {
    // A read or edit response may have been sent just before a newer streamed return.
    if (this.confirmed && layout.revision < this.confirmed.revision) return;
    for (const [id, revision] of this.orderedReturns()) {
      if (revision > layout.revision) {
        if (revision !== layout.revision + 1 || !layout.tabs.includes(id)) break;
        layout = { ...returnRegularTab(layout, id), revision };
      }
      this.returns.delete(id);
    }
    this.confirmed = layout;
  }

  retry = (): void => {
    // A reconnect may already have queued another read on the broken connection.
    this.reading?.abort();
    this.reading = null;
    this.refresh();
  };

  refresh = (): void => {
    if (this.closed) return;
    if (this.writing || this.reading) {
      this.refreshPending = true;
      return;
    }
    this.refreshPending = false;
    const read = new AbortController();
    this.reading = read;
    void this.read(read);
  };

  private async read(read: AbortController): Promise<void> {
    try {
      const layout = await this.client.read(read.signal);
      if (read.signal.aborted) return;
      this.acceptLayout(layout);
      this.needsRead = false;
      this.readFailed = false;
    } catch {
      if (read.signal.aborted) return;
      this.needsRead = true;
      this.readFailed = true;
    } finally {
      if (this.reading === read) {
        this.reading = null;
        this.publish(this.view);
        if (this.refreshPending) this.refresh();
      }
    }
  }

  arrange(change: WorkspaceTabChange): boolean {
    const { layout, canArrange } = this.view;
    if (this.closed || !canArrange || !layout || changeTabLayout(layout, change) === layout)
      return false;
    if (this.reading) {
      // A read racing this write must not replace its acknowledgement or rebase the user's edit.
      this.reading.abort();
      this.reading = null;
      this.refreshPending = true;
    }
    this.changeError = null;
    this.pending.push(change);
    this.publish(this.view);
    if (!this.writing) void this.write();
    return true;
  }

  private async write(): Promise<void> {
    this.writing = true;
    try {
      for (let change = this.pending[0]; change && !this.closed; change = this.pending[0]) {
        const { layout, conflict } = await this.client.change(this.confirmed!.revision, change);
        if (this.closed) return;
        this.acceptLayout(layout);
        if (conflict) {
          this.pending.length = 0;
          this.changeError = "Tab layout changed. Try again.";
        } else this.pending.shift();
        this.publish(this.view);
      }
    } catch {
      if (this.closed) return;
      this.pending.length = 0;
      this.needsRead = true;
      this.changeError = "Tab layout change could not be confirmed.";
      this.refreshPending = true;
      this.publish(this.view);
    } finally {
      this.writing = false;
      if (this.refreshPending) this.refresh();
    }
  }

  close(): void {
    this.closed = true;
    this.reading?.abort();
    this.reading = null;
    this.pending.length = 0;
  }
}

function returnRegularTab(layout: WorkspaceTabLayout, sessionId: string) {
  return layout.tabs.indexOf(sessionId) >= layout.pinnedCount
    ? changeTabLayout(layout, { sessionId, beforeId: null })
    : layout;
}
