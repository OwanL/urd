import { render } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import "../../../base.css";
import "../../../chat/transcript/tool-calls/tool-row.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { ENTRY_COUNT, entryAt } from "../turn-review/Trace.ts";
import "./style.css";

const rowHeight = 46;
const overscan = 5;
const opening = [
  { kind: "note", title: "I’ll check how the reading position is saved and restored." },
  { kind: "read", title: "TranscriptNavigationStorage.ts" },
  { kind: "search", title: "Find saved anchor writes" },
  { kind: "read", title: "useTranscriptNavigation.ts" },
  { kind: "note", title: "The saved anchor includes the message and offset within it." },
  { kind: "command", title: "Test reopening a cached tab" },
  { kind: "command", title: "Test reopening a tab from disk" },
  {
    kind: "note",
    title: "Both tabs land on the saved paragraph at first. I’ll check again after history loads.",
  },
] as const;

function WorkList({
  position,
  onPosition,
}: {
  position: number;
  onPosition: (value: number) => void;
}) {
  const list = useRef<HTMLDivElement>(null);
  const [scrollTop, setScrollTop] = useState(position);
  const [height, setHeight] = useState(400);
  useLayoutEffect(() => {
    const node = list.current;
    if (!node) return;
    node.scrollTop = position;
    const observer = new ResizeObserver(() => setHeight(node.clientHeight));
    observer.observe(node);
    return () => observer.disconnect();
  }, [position]);
  const start = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan);
  const end = Math.min(ENTRY_COUNT, Math.ceil((scrollTop + height) / rowHeight) + overscan);

  return (
    <div
      class="work-list"
      role="region"
      aria-label="Work"
      tabIndex={0}
      ref={list}
      onScroll={({ currentTarget }) => {
        setScrollTop(currentTarget.scrollTop);
        onPosition(currentTarget.scrollTop);
      }}
    >
      <div style={{ height: `${ENTRY_COUNT * rowHeight}px`, position: "relative" }}>
        {Array.from({ length: end - start }, (_, offset) => {
          const index = start + offset;
          const entry = opening[index] ?? entryAt(index);
          const note = entry.kind === "note";
          return (
            <div
              class={`work-entry${note ? " work-note" : ""}`}
              style={{ top: `${index * rowHeight}px`, height: `${rowHeight}px` }}
              key={index}
            >
              {note ? (
                <span>{entry.title}</span>
              ) : (
                <>
                  <span class="tool-row-icon" aria-hidden="true">
                    <Icon
                      name={
                        entry.kind === "read"
                          ? "file-read"
                          : entry.kind === "search"
                            ? "search"
                            : "terminal"
                      }
                    />
                  </span>
                  <span class="work-entry-content">
                    <span class="work-kind">
                      {entry.kind === "read"
                        ? "Read"
                        : entry.kind === "search"
                          ? "Search"
                          : "Command"}
                    </span>
                    <span class="work-title">{entry.title}</span>
                    {"failed" in entry && entry.failed && <span class="work-failed">Failed</span>}
                  </span>
                </>
              )}
            </div>
          );
        })}
      </div>
    </div>
  );
}

function Preview() {
  const [row, setRow] = useState(location.hash === "#row");
  const [open, setOpen] = useState(false);
  const position = useRef(0);
  useEffect(() => {
    const change = () => setRow(location.hash === "#row");
    window.addEventListener("hashchange", change);
    return () => window.removeEventListener("hashchange", change);
  }, []);

  return (
    <div class={`dropdown-preview${row ? " row-design" : ""}`}>
      <ChatFrame busy={false} waiting={false} followTail={false}>
        <div class="dropdown-turn">
          <div class="message message-user">
            <div class="message-text">What does Urd save when I scroll up?</div>
          </div>
          <div class="message message-assistant">
            <div class="message-text">
              The message you were reading and your place inside it. New replies shouldn’t pull you
              to the bottom unless you’re following the conversation.
            </div>
          </div>
        </div>
        <div class="dropdown-turn">
          <div class="message message-user">
            <div class="message-text">Does that position survive closing and reopening a tab?</div>
          </div>
          <button
            class="work-trigger"
            type="button"
            aria-expanded={open}
            aria-controls="turn-work"
            onClick={() => setOpen(!open)}
          >
            <Icon name="chevron" />
            <span>Worked for 2m 18s</span>
          </button>
          <div id="turn-work" hidden={!open}>
            {open && (
              <WorkList
                position={position.current}
                onPosition={(value) => {
                  position.current = value;
                }}
              />
            )}
          </div>
          <div class="message message-assistant">
            <div class="message-text">
              Only if the tab is still in memory. After a cold reopen, it lands on your saved
              paragraph, then jumps to the latest reply when older messages finish loading.
            </div>
          </div>
        </div>
      </ChatFrame>
    </div>
  );
}

render(<Preview />, document.getElementById("app")!);
