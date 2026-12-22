import { createPortal } from "preact/compat";
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../src/controls/Icon.tsx";
import type { WorkDesignProps } from "./WorkDesign.ts";
import "./sidecar.css";

export function Sidecar({ turn, sessionId, paused, open, onToggle }: WorkDesignProps) {
  const trigger = useRef<HTMLButtonElement>(null);
  const closeButton = useRef<HTMLButtonElement>(null);
  const moveFocus = useRef(false);
  const [selected, setSelected] = useState(0);
  const visible = open && !paused;
  const panelId = `sidecar-${sessionId}-${turn.id}`;
  const work = turn.work[selected] ?? turn.work[0];

  useLayoutEffect(() => {
    if (visible && moveFocus.current) closeButton.current?.focus({ preventScroll: true });
    moveFocus.current = false;
  }, [visible]);

  const close = useCallback(() => {
    const button = trigger.current;
    if (!button) return;
    onToggle(button);
    if (button.isConnected) button.focus({ preventScroll: true });
  }, [onToggle]);

  useEffect(() => {
    if (!visible) return;
    function onKeyDown(event: KeyboardEvent) {
      if (event.defaultPrevented || event.key !== "Escape") return;
      event.preventDefault();
      close();
    }
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [visible, close]);

  return (
    <div data-work-design="sidecar">
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
      <button
        ref={trigger}
        type="button"
        class="sidecar-trigger"
        data-work-toggle
        aria-expanded={visible}
        aria-controls={visible ? panelId : undefined}
        onClick={(event) => {
          moveFocus.current = !open;
          onToggle(event.currentTarget);
        }}
      >
        <Icon name="layers" />
        <span>Inspect work</span>
        <span class="sidecar-trigger-count">{turn.work.length}</span>
      </button>
      {visible &&
        createPortal(
          <aside class="sidecar-panel" id={panelId} aria-label="Turn work inspector">
            <header class="sidecar-header">
              <div>
                <h2>Work inspector</h2>
                <div class="sidecar-meta">
                  {turn.work.length} tool calls <span aria-hidden="true">·</span> {turn.duration}
                </div>
              </div>
              <button
                ref={closeButton}
                class="sidecar-close"
                type="button"
                aria-label="Close work inspector"
                onClick={close}
              >
                <Icon name="close" />
              </button>
            </header>
            <div class="sidecar-body">
              <section class="sidecar-calls" aria-label="Tool calls">
                <div class="sidecar-list">
                  {turn.work.map((item, index) => (
                    <button
                      type="button"
                      class={`sidecar-call${item === work ? " is-selected" : ""}`}
                      aria-pressed={item === work}
                      aria-label={`${index + 1}. ${item.label.title}, ${item.tool.name}`}
                      onClick={() => setSelected(index)}
                      key={item.tool.callId}
                    >
                      <span class="sidecar-call-icon">
                        <Icon
                          name={
                            item.label.icon === "terminal"
                              ? "terminal"
                              : item.label.icon === "read"
                                ? "file-read"
                                : "tool"
                          }
                        />
                      </span>
                      <span class="sidecar-call-copy">
                        <span class="sidecar-call-title">{item.label.title}</span>
                      </span>
                      <span class="sidecar-call-number">{String(index + 1).padStart(2, "0")}</span>
                    </button>
                  ))}
                </div>
              </section>
              {work && (
                <section class="sidecar-detail" aria-label="Selected tool call details">
                  <div class="sidecar-detail-heading">
                    <span>Call {String(selected + 1).padStart(2, "0")}</span>
                    <span>{work.tool.name}</span>
                  </div>
                  <h3>{work.label.title}</h3>
                  <div class="sidecar-field">
                    <div class="sidecar-field-label">INPUT</div>
                    <pre>{work.payload.input}</pre>
                  </div>
                  <div class="sidecar-field">
                    <div class="sidecar-field-label">RESULT</div>
                    <pre>{work.payload.output ?? "No result"}</pre>
                  </div>
                </section>
              )}
            </div>
          </aside>,
          document.body,
        )}
    </div>
  );
}
