import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import type { TranscriptWindow } from "../../../sessions/transcript/TranscriptProtocol.ts";
import { LiveTranscriptHeight, type LiveHeightTarget } from "./LiveTranscriptHeight.ts";
import { ToolHandoff } from "../tool-calls/ToolHandoff.ts";
import {
  StreamingTextReveal,
  supportsStreamingReveal,
  type StreamingTextTarget,
} from "../streaming/StreamingTextReveal.ts";
import type { TranscriptItem } from "./TranscriptLayout.ts";
import type { RenderPrepass } from "./RenderPrepass.ts";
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
  readonly items: readonly TranscriptItem[];
  readonly window: TranscriptWindow;
  readonly lastOrder: number;
  readonly drafts: ReadonlySet<string>;
}

// Only recent tool rows matter to a follower. Older mounted rows and historical
// disclosures do not need text scanning. A provider can issue up to 16 calls per request.
const recentToolRows = 16;

export function useLiveTranscriptMotion(
  surface: RevealSurface | null,
  scrollport: HTMLElement | null,
  applied: TranscriptWindow | null | undefined,
  epoch: string | undefined,
  drafts: readonly ToolDraft[] | undefined,
  editedEntry: string | undefined,
  renderPrepass: RenderPrepass | undefined,
  questionTray: RefObject<HTMLElement | null>,
) {
  const reveal = useRef<StreamingTextReveal | null>(null);
  const height = useRef<LiveTranscriptHeight | null>(null);
  const handoff = useRef<ToolHandoff | null>(null);
  const baseline = useRef<LiveTail | null>(null);

  useLayoutEffect(() => {
    const root = surface?.viewport.node;
    if (!surface || !root || !scrollport || !epoch) {
      reveal.current?.reset();
      height.current?.reset();
      handoff.current?.reset();
      baseline.current = null;
      return;
    }
    const { window, items } = surface.segment;
    // A measured candidate may be visible before publication. Only the visual
    // handoff can run there; text and height baselines wait for application.
    if (window !== applied) {
      height.current?.suspend();
      const prior = baseline.current;
      const eligible =
        prior?.epoch === epoch &&
        prior.window.state.historyRevision === window.state.historyRevision &&
        prior.window.formatterVersion === window.formatterVersion &&
        prior.window.openWork === window.openWork
          ? prior.drafts
          : null;
      (handoff.current ??= new ToolHandoff()).update(root, scrollport, eligible);
      return;
    }
    const prior = baseline.current;
    const previous =
      prior?.epoch === epoch &&
      prior.window.state.historyRevision === window.state.historyRevision &&
      prior.window.formatterVersion === window.formatterVersion &&
      prior.window.openWork === window.openWork
        ? prior
        : null;
    (handoff.current ??= new ToolHandoff()).update(root, scrollport, previous?.drafts ?? null);
    const draftIds = new Set(drafts?.map(({ entryId }) => entryId));
    baseline.current = {
      epoch,
      items,
      window,
      lastOrder: Math.max(previous?.lastOrder ?? -1, window.rows.at(-1)?.entryOrder ?? -1),
      drafts: draftIds,
    };
    // First paint, reconnect, and manual history changes seed the motion state.
    (height.current ??= new LiveTranscriptHeight()).update(
      scrollport,
      heightTargets(root, items, previous, editedEntry, !!questionTray.current?.hidden),
      previous !== null,
    );
    if (!supportsStreamingReveal()) return;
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
    (reveal.current ??= new StreamingTextReveal()).update(scrollport, targets, previous !== null);
  }, [surface, scrollport, applied, epoch, drafts, editedEntry, renderPrepass, questionTray]);

  useLayoutEffect(
    () => () => {
      height.current?.reset();
      reveal.current?.reset();
      handoff.current?.reset();
    },
    [],
  );
  return useCallback(() => height.current?.releaseQuestionPreview(), []);
}

function heightKey({ block, row }: TranscriptItem) {
  return block.kind === "tool" || block.kind === "toolCompletion"
    ? `tool/${row.entry.entry.entryId}`
    : `block/${block.id}`;
}

function heightTargets(
  root: HTMLElement,
  items: readonly TranscriptItem[],
  previous: LiveTail | null,
  editedEntry: string | undefined,
  trayHidden: boolean,
): LiveHeightTarget[] {
  const targets: LiveHeightTarget[] = [];
  const add = (
    row: HTMLElement,
    key: string,
    enter: boolean,
    options?: Pick<LiveHeightTarget, "continuationOf" | "awaitingQuestion" | "foldedKeys">,
  ) => {
    const content = row.firstElementChild;
    if (!(content instanceof HTMLElement) || !content.hasAttribute("data-live-height-content"))
      return;
    const header = content.firstElementChild;
    const entryFloor =
      header instanceof HTMLElement && header.hasAttribute("data-live-height-floor");
    const preview = entryFloor
      ? content.querySelector<HTMLElement>(":scope > [data-live-height-preview]")
      : null;
    targets.push({
      key,
      row,
      content,
      enter,
      ...options,
      ...(entryFloor && { entryFloor: header }),
      ...(preview && { preview }),
    });
  };
  const mounted = root.querySelectorAll<HTMLElement>("[data-transcript-index]");
  const previousTail = previous?.window.rows.at(-1);
  const openProse =
    previousTail?.entry.text?.from.message.role === "assistant" && !previousTail.entry.text.isClosed
      ? previousTail.entryOrder
      : undefined;
  const previousProse =
    openProse === undefined
      ? null
      : new Set(
          previous?.window.blocks
            .filter(({ entryOrder }) => entryOrder === openProse)
            .map(({ id }) => id),
        );
  // The viewport already bounds mounted rows. An older background tool or
  // preparation block can still change height as newer rows arrive below it.
  for (const row of mounted) {
    const item = items[Number(row.dataset.transcriptIndex)];
    if (!item) continue;
    const { entryOrder, entry } = item.row;
    if (entry.entry.entryId === editedEntry) continue;
    const { block } = item;
    const key = heightKey(item);
    if (block.kind === "workedFor") {
      // The answer may arrive with the disclosure or already be streaming.
      // Manual toggles and history loads have no matching live baseline.
      const { fold } = item.row;
      if (
        previous &&
        fold &&
        previousTail &&
        !previousTail.fold &&
        previousTail.entryOrder >= fold.firstOrder &&
        previousTail.entryOrder <= fold.answerOrder &&
        previousTail.entry.entry.executionId === entry.entry.executionId &&
        !previous.window.openWork?.has(entry.entry.executionId)
      ) {
        const foldedKeys = previous.items
          .filter(
            ({ row }) =>
              row.entryOrder >= fold.firstOrder &&
              row.entryOrder < fold.answerOrder &&
              row.entry.entry.executionId === entry.entry.executionId,
          )
          .map(heightKey);
        add(row, key, false, { foldedKeys });
      } else add(row, key, false);
      continue;
    }
    const enter =
      previous !== null &&
      (entryOrder > previous.lastOrder ||
        (entryOrder === openProse && previousProse?.has(block.id) === false));
    if (entry.entry.kind === "user") {
      const pending = `tail/user/${entry.entry.entryId}`;
      if (item.first) add(row, pending, enter);
      else add(row, key, enter, { continuationOf: pending });
    } else if (trayHidden && entry.tool?.name === "ask_user" && !entry.tool.isClosed) {
      add(row, key, enter, { awaitingQuestion: true });
    } else add(row, key, enter);
  }
  for (const row of root.querySelectorAll<HTMLElement>("[data-streaming-draft]"))
    add(row, `tool/${row.dataset.streamingDraft!}`, true);
  for (const tail of root.querySelectorAll<HTMLElement>("[data-live-height-tail]"))
    add(
      tail,
      `tail/${tail.dataset.liveHeightTail}`,
      tail.dataset.liveHeightTail!.startsWith("user/"),
    );
  return targets;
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
    // A live draft's identity is usable immediately; only its argument preview is paced.
    if (element.closest("[data-live-height-floor]")) continue;
    targets.push({
      key: `${entryId}/${element.dataset.streamingField!}`,
      element,
      kind: "plain",
      animateNew,
    });
  }
}
