import { Component, type ComponentChildren } from "preact";
import type { TranscriptItem } from "../viewport/TranscriptLayout.ts";
import type { ViewportActivity } from "../viewport/ViewportActivity.ts";

interface Props {
  readonly viewport: ViewportActivity;
  readonly drafts: readonly string[];
  readonly items: readonly TranscriptItem[];
  readonly children: ComponentChildren;
}

// Snapshot before either sibling list mutates: the durable row may be inserted
// before Preact unmounts the draft, changing the draft's position.
export class ToolHandoffBoundary extends Component<Props> {
  getSnapshotBeforeUpdate(previous: Props): null {
    if (!previous.drafts.length || previous.viewport !== this.props.viewport) return null;
    const durable = new Set(
      this.props.items
        // The question preview stays with its row until the answer tray arrives.
        // A separate fading snapshot would paint the same text twice.
        .filter(
          ({ block, row }) =>
            (block.kind === "tool" || block.kind === "toolCompletion") &&
            row.entry.tool?.name !== "ask_user",
        )
        .map(({ row }) => row.entry.entry.entryId),
    );
    const promoted = previous.drafts.filter((id) => durable.has(id));
    if (promoted.length) {
      this.props.viewport.node?.dispatchEvent(
        new CustomEvent("tool-handoff-snapshot", { detail: promoted }),
      );
    }
    return null;
  }

  render() {
    return this.props.children;
  }
}
