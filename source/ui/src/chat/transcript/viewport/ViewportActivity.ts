import { createContext } from "preact";
import { useEffect, useState } from "preact/hooks";
import { TranscriptImageBlobs } from "../images/TranscriptImageBlobs.ts";

// Rows can outlive the connection or execution that reported them as running.
export const LiveExecutionContext = createContext<string | null>(null);

// The staged subtree keeps its host and props when revealed. Only leaves that
// need external resources subscribe to activation; static markup stays mounted.
export class ViewportActivity {
  node: HTMLDivElement | null = null;
  root: HTMLElement | null = null;
  attach = (node: HTMLDivElement | null) => {
    this.node = node;
  };
  private listeners = new Set<(root: HTMLElement | null) => void>();
  private blobs: TranscriptImageBlobs | null = null;

  get imageBlobs(): TranscriptImageBlobs | null {
    return this.blobs;
  }

  setRoot(root: HTMLElement | null) {
    if (this.root === root) return;
    this.blobs?.close();
    this.blobs = root ? new TranscriptImageBlobs() : null;
    this.root = root;
    for (const listener of this.listeners) listener(root);
  }

  subscribe(listener: (root: HTMLElement | null) => void): () => void {
    this.listeners.add(listener);
    listener(this.root);
    return () => this.listeners.delete(listener);
  }
}

export function useViewport(viewport: ViewportActivity, enabled = true): HTMLElement | null {
  const [root, setRoot] = useState(() => (enabled ? viewport.root : null));
  useEffect(() => {
    if (enabled) return viewport.subscribe(setRoot);
  }, [viewport, enabled]);
  return enabled ? root : null;
}
