import { useLayoutEffect, useRef } from "preact/hooks";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import {
  StreamingTextReveal,
  supportsStreamingReveal,
  type StreamingTextTarget,
} from "./StreamingTextReveal.ts";
import type { TranscriptItem } from "./TranscriptLayout.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

interface RevealSurface {
  readonly viewport: ViewportActivity;
  readonly segment: {
    readonly window: TranscriptWindow;
    readonly items: readonly TranscriptItem[];
  };
}

interface LiveTail {
  readonly epoch: string;
  readonly lastOrder: number;
  readonly drafts: ReadonlySet<string>;
}

// Only recent tool rows matter to a follower. Older mounted rows and historical
// disclosures do not need text scanning. A provider can issue up to 16 calls per request.
const recentToolRows = 16;

export function useStreamingReveal(
  surface: RevealSurface | null,
  scrollport: HTMLElement | null,
  applied: TranscriptWindow | null | undefined,
  epoch: string | undefined,
  drafts: readonly ToolDraft[] | undefined,
) {
  const reveal = useRef<StreamingTextReveal | null>(null);
  const baseline = useRef<LiveTail | null>(null);

  useLayoutEffect(() => {
    const root = surface?.viewport.node;
    if (!surface || !root || !scrollport || !epoch) {
      reveal.current?.reset();
      baseline.current = null;
      return;
    }
    const { window, items } = surface.segment;
    // A measured candidate may be visible for a commit before its ordered
    // publication is applied. Read both the row and draft text only once applied.
    if (window !== applied || !supportsStreamingReveal()) return;
    const previous = baseline.current?.epoch === epoch ? baseline.current : null;
    const draftIds = new Set(drafts?.map(({ entryId }) => entryId));
    const targets = toolTextTargets(root, items, previous);
    const tail = items.at(-1);
    const text = tail?.row.entry.text;
    if (text?.from.message.role === "assistant" && !text.isClosed && tail) {
      const element = root.querySelector<HTMLElement>(
        `[data-transcript-block="${CSS.escape(tail.block.id)}"] .message-assistant`,
      );
      if (element) {
        // Keep live prose eligible even when the mounted tool fields fill the budget.
        targets.push({
          key: `${tail.row.entry.entry.entryId}/prose`,
          element,
          kind: "prose",
          animateNew: true,
        });
      }
    }
    baseline.current = {
      epoch,
      lastOrder: Math.max(previous?.lastOrder ?? -1, window.rows.at(-1)?.entryOrder ?? -1),
      drafts: draftIds,
    };
    // A new epoch is a snapshot (initial view, reconnect or a new reading
    // target), not a batch of new text. Seed it without replaying the rows.
    (reveal.current ??= new StreamingTextReveal()).update(scrollport, targets, previous !== null);
  }, [surface, scrollport, applied, epoch, drafts]);

  useLayoutEffect(() => () => reveal.current?.reset(), []);
}

function toolTextTargets(
  root: HTMLElement,
  items: readonly TranscriptItem[],
  previous: LiveTail | null,
): StreamingTextTarget[] {
  const targets: StreamingTextTarget[] = [];
  const durable = root.querySelectorAll<HTMLElement>(
    '[data-transcript-kind="tool"], [data-transcript-kind="toolCompletion"]',
  );
  for (let index = Math.max(0, durable.length - recentToolRows); index < durable.length; index++) {
    const element = durable[index]!;
    const item = items[Number(element.dataset.transcriptIndex)];
    if (!item) continue;
    const { row } = item;
    const { entryId } = row.entry.entry;
    const animateNew =
      previous !== null && row.entryOrder > previous.lastOrder && !previous.drafts.has(entryId);
    addToolFields(targets, element, entryId, animateNew);
  }
  for (const element of root.querySelectorAll<HTMLElement>("[data-streaming-draft]")) {
    const entryId = element.dataset.streamingDraft!;
    // A preview can first appear a few deltas after its row label. Each field
    // has its own baseline and a draft-to-durable handoff keeps the same keys.
    addToolFields(targets, element, entryId, true);
  }
  return targets;
}

function addToolFields(
  targets: StreamingTextTarget[],
  row: HTMLElement,
  entryId: string,
  animateNew: boolean,
) {
  for (const element of row.querySelectorAll<HTMLElement>("[data-streaming-field]")) {
    targets.push({
      key: `${entryId}/${element.dataset.streamingField!}`,
      element,
      kind: "plain",
      animateNew,
    });
  }
}
