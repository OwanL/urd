import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { TabActivity } from "../WorkspaceTabProjection.ts";

interface ChatActivity extends TabActivity {
  unread: ReadonlySet<string>;
}

function chatStatus(id: string, activity: ChatActivity) {
  if (activity.questionStatuses[id] === "pending") return "Answer needed";
  const status = activity.statuses[id];
  if (status === "idle") return activity.unread.has(id) ? "Completed" : null;
  return status && sessionStatusLabels[status];
}

export function ChatSwitcher({
  tabs,
  activeId,
  pinned,
  title,
  activity,
  onOpen,
}: {
  tabs: readonly string[];
  activeId: string | null;
  pinned: ReadonlySet<string>;
  title(id: string): string;
  activity: ChatActivity;
  onOpen(id: string): void;
}) {
  const anchor = useRef<HTMLButtonElement>(null);
  const current = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const menuId = useId();
  useLayoutEffect(() => {
    if (open) current.current?.scrollIntoView({ block: "nearest" });
  }, [open]);
  return (
    <div class="chat-switcher">
      <Tooltip content="Open chats" placement="below" disabled={open}>
        <button
          type="button"
          ref={anchor}
          class="icon-button"
          aria-label={`Open chats: ${tabs.length}`}
          aria-haspopup="menu"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          onClick={() => setOpen(!open)}
        >
          <span>{tabs.length}</span>
        </button>
      </Tooltip>
      {open && (
        <Popover
          anchor={anchor}
          id={menuId}
          class="open-chats"
          role="menu"
          label="Open chats"
          initialFocus={current}
          onClose={() => setOpen(false)}
        >
          {tabs.map((id) => {
            const status = chatStatus(id, activity);
            return (
              <button
                key={id}
                ref={id === activeId ? current : null}
                type="button"
                role="menuitem"
                aria-current={id === activeId ? "true" : undefined}
                onClick={() => {
                  setOpen(false);
                  anchor.current?.focus({ preventScroll: true });
                  onOpen(id);
                }}
              >
                {pinned.has(id) && (
                  <span role="img" aria-label="Pinned">
                    <Icon name="pin" />
                  </span>
                )}
                <span class="open-chat-title">{title(id)}</span>
                {status && <small>{status}</small>}
                {id === activeId && <Icon name="check" />}
              </button>
            );
          })}
        </Popover>
      )}
    </div>
  );
}
