import type { RefObject } from "preact";
import { useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover } from "../../controls/Popover.tsx";
import { SnoozePicker } from "../snooze/SnoozePicker.tsx";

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
  const pinItem = useRef<HTMLButtonElement>(null);
  const agentsItem = useRef<HTMLButtonElement>(null);
  const snoozeItem = useRef<HTMLButtonElement>(null);
  const closeItem = useRef<HTMLButtonElement>(null);
  const initialFocus =
    (canPin && pinItem) ||
    (showAgents && agentsItem) ||
    (canSnooze && snoozeItem) ||
    (canClose && closeItem);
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
      {...(initialFocus && { initialFocus })}
      onClose={dismiss}
    >
      <div
        role="presentation"
        onKeyDown={(event) => {
          const enabled = [
            pinItem.current,
            agentsItem.current,
            snoozeItem.current,
            closeItem.current,
          ].filter((item) => item && !item.disabled);
          if (!enabled.length || !["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key))
            return;
          event.preventDefault();
          const index = enabled.findIndex((item) => item === document.activeElement);
          const step = event.key === "ArrowDown" ? 1 : -1;
          const next =
            event.key === "Home"
              ? 0
              : event.key === "End"
                ? enabled.length - 1
                : (index + step + enabled.length) % enabled.length;
          enabled[next]?.focus();
        }}
      >
        <button type="button" role="menuitem" ref={pinItem} disabled={!canPin} onClick={togglePin}>
          <Icon name="pin" /> {pinned ? "Unpin tab" : "Pin tab"}
        </button>
        {showAgents && (
          <button type="button" role="menuitem" ref={agentsItem} onClick={showAgents}>
            <Icon name="subagents" /> Live agents
          </button>
        )}
        <button
          type="button"
          role="menuitem"
          ref={snoozeItem}
          disabled={!canSnooze}
          onClick={() => setPickingDuration(true)}
        >
          <Icon name="moon" /> Snooze…
        </button>
        <button type="button" role="menuitem" ref={closeItem} disabled={!canClose} onClick={close}>
          <Icon name="close" /> Close chat
        </button>
      </div>
    </Popover>
  );
}
