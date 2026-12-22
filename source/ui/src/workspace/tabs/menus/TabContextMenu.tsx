import type { RefObject } from "preact";
import { useState } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import { Popover } from "../../../controls/Popover.tsx";
import { SnoozePicker } from "../../snooze/SnoozePicker.tsx";

export function TabContextMenu({
  anchor,
  title,
  pinned,
  canPin,
  togglePin,
  showAgents,
  canSnooze,
  canClose,
  close,
  snooze,
  dismiss,
  onSnoozed,
}: {
  anchor: RefObject<HTMLElement | null>;
  title: string;
  pinned: boolean;
  canPin: boolean;
  togglePin: () => void;
  showAgents?: (() => void) | undefined;
  canSnooze: boolean;
  canClose: boolean;
  close: () => void;
  snooze: (until: string) => Promise<string | null>;
  dismiss: () => void;
  onSnoozed: () => void;
}) {
  const [pickingDuration, setPickingDuration] = useState(false);
  if (pickingDuration) {
    return (
      <SnoozePicker
        anchor={anchor}
        title={title}
        available={canSnooze}
        snooze={snooze}
        onClose={dismiss}
        onSnoozed={onSnoozed}
      />
    );
  }

  return (
    <Popover
      anchor={anchor}
      label={`${title} actions`}
      role="menu"
      class="chat-tab-menu"
      onClose={dismiss}
    >
      <button type="button" role="menuitem" disabled={!canPin} onClick={togglePin}>
        <Icon name="pin" /> {pinned ? "Unpin tab" : "Pin tab"}
      </button>
      {showAgents && (
        <button type="button" role="menuitem" onClick={showAgents}>
          <Icon name="subagents" /> Live agents
        </button>
      )}
      <button
        type="button"
        role="menuitem"
        disabled={!canSnooze}
        onClick={() => setPickingDuration(true)}
      >
        <Icon name="moon" /> Snooze…
      </button>
      <button type="button" role="menuitem" disabled={!canClose} onClick={close}>
        <Icon name="close" /> Close chat
      </button>
    </Popover>
  );
}
