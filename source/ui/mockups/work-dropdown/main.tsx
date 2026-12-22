import { render } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../src/controls/Icon.tsx";
import "../../src/base.css";
import "../../src/chat/transcript/tool-calls/tool-row.css";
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

function WorkList() {
  const list = useRef<HTMLDivElement>(null);
  const [range, setRange] = useState({ start: 0, end: 20 });
  useLayoutEffect(() => {
    const node = list.current;
    const transcript = node?.closest<HTMLElement>(".transcript");
    if (!node || !transcript) return;
    const update = () => {
      const top = transcript.getBoundingClientRect().top - node.getBoundingClientRect().top;
      const start = Math.max(0, Math.min(ENTRY_COUNT, Math.floor(top / rowHeight) - overscan));
      const end = Math.max(
        start,
        Math.min(ENTRY_COUNT, Math.ceil((top + transcript.clientHeight) / rowHeight) + overscan),
      );
      setRange((previous) =>
        previous.start === start && previous.end === end ? previous : { start, end },
      );
    };
    const observer = new ResizeObserver(update);
    observer.observe(transcript);
    transcript.addEventListener("scroll", update, { passive: true });
    update();
    return () => {
      transcript.removeEventListener("scroll", update);
      observer.disconnect();
    };
  }, []);
  const { start, end } = range;

  return (
    <div class="work-list" id="turn-work" ref={list}>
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
  const trigger = useRef<HTMLButtonElement>(null);
  const anchor = useRef<number | null>(null);
  useLayoutEffect(() => {
    const button = trigger.current;
    const transcript = button?.closest<HTMLElement>(".transcript");
    if (!button || !transcript || anchor.current === null) return;
    transcript.scrollTop += button.getBoundingClientRect().top - anchor.current;
    anchor.current = null;
    button.focus({ preventScroll: true });
  }, [open]);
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
          <div class="work-group">
            <div class="work-heading">
              <button
                ref={trigger}
                class="work-trigger"
                type="button"
                aria-expanded={open}
                aria-controls="turn-work"
                onClick={(event) => {
                  anchor.current = event.currentTarget.getBoundingClientRect().top;
                  setOpen(!open);
                }}
              >
                <Icon name="chevron" />
                <span>Worked for 2m 18s</span>
              </button>
            </div>
            {open ? <WorkList /> : <div id="turn-work" hidden />}
          </div>
          <div class="message message-assistant">
            <div class="message-text">
              Only if the tab is still in memory. After a cold reopen, it lands on your saved
              paragraph, then jumps to the latest reply when older messages finish loading.
            </div>
          </div>
        </div>
        <div class="dropdown-turn">
          <div class="message message-user">
            <div class="message-text">Does it happen every time?</div>
          </div>
          <div class="message message-assistant">
            <div class="message-text">
              Only on a cold reopen after older history loads. A tab that stays in memory keeps its
              place when you return to it.
            </div>
          </div>
        </div>
      </ChatFrame>
    </div>
  );
}

render(<Preview />, document.getElementById("app")!);
