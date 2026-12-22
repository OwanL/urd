// Each journal can have one request in flight. Only receipt reads are cancellable:
// hiding a tab must never withdraw a submission or make it safe to post again.
type Journal = "message" | "continuation" | "prompt" | "edit";
export type ReceiptOperation = "submit" | "check" | "retry";

interface Request {
  operationId: string;
  controller: AbortController | null;
}

export class ReceiptRequests {
  private readonly active = new Map<string, Request>();
  private readonly changed: () => void;

  constructor(changed: () => void) {
    this.changed = changed;
  }

  busy(id: string, journal: Journal): boolean {
    return this.active.has(`${journal}/${id}`);
  }

  begin(id: string, journal: Journal, operationId: string, operation: ReceiptOperation) {
    const reading = operation === "check";
    const key = `${journal}/${id}`;
    if (this.active.has(key) || (reading && document.hidden)) return null;
    const controller = reading ? new AbortController() : null;
    const request = { operationId, controller };
    this.active.set(key, request);
    if (reading) this.changed();
    return {
      signal: controller?.signal,
      finish: () => {
        // A quick return to the tab may have started another read of the very same receipt.
        if (this.active.get(key) !== request) return;
        this.active.delete(key);
        if (reading) this.changed();
      },
    };
  }

  retireContinuation(id: string, operationId: string) {
    const key = `continuation/${id}`;
    const request = this.active.get(key);
    if (request?.operationId !== operationId) return;
    this.active.delete(key);
    request.controller?.abort();
    if (request.controller) this.changed();
  }

  abortReads() {
    let changed = false;
    for (const [key, request] of this.active) {
      if (!request.controller) continue;
      this.active.delete(key);
      request.controller.abort();
      changed = true;
    }
    if (changed) this.changed();
  }
}
