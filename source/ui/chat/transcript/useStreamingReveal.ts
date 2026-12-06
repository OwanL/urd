import { useEffect, useLayoutEffect, useRef } from "preact/hooks";
import { StreamingTextReveal, supportsStreamingReveal } from "./StreamingTextReveal.ts";
import type { TranscriptItem } from "./TranscriptLayout.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

export function useStreamingReveal(
  viewport: ViewportActivity | undefined,
  scrollport: HTMLElement | null,
  tail: TranscriptItem | undefined,
) {
  const reveal = useRef<StreamingTextReveal | null>(null);
  const text = tail?.row.entry.text;
  const live = text?.from.message.role === "assistant" && !text.isClosed;
  const entryId = live ? (tail?.row.entry.entry.entryId ?? null) : null;
  const block = live ? tail?.block : undefined;

  // Observe only committed, tail-following updates. Hidden measurement, jumps and
  // work already present when a view opens should never start a text animation.
  useLayoutEffect(() => {
    const root = viewport?.node;
    if (!root) {
      reveal.current?.reset();
      return;
    }
    if (!supportsStreamingReveal()) return;
    (reveal.current ??= new StreamingTextReveal()).update(root, entryId, block?.id ?? null);
  }, [viewport, entryId, block]);

  useLayoutEffect(() => () => reveal.current?.reset(), []);

  const enabled = viewport !== undefined;
  useEffect(() => {
    if (!enabled || !scrollport) return;
    const finish = () => reveal.current?.finish();
    const find = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "f") finish();
    };
    scrollport.addEventListener("pointerdown", finish, { capture: true, passive: true });
    scrollport.ownerDocument.addEventListener("keydown", find, true);
    return () => {
      scrollport.removeEventListener("pointerdown", finish, true);
      scrollport.ownerDocument.removeEventListener("keydown", find, true);
    };
  }, [scrollport, enabled]);
}
