import { useId } from "preact/hooks";
import { Icon } from "../../src/controls/Icon.tsx";
import type { WorkDesignProps } from "./WorkDesign.ts";
import "./footnote.css";

export function Footnote({ turn, open, onToggle }: WorkDesignProps) {
  const panelId = useId();

  return (
    <div class="footnote-design" data-work-design="footnote">
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
      <div class="footnote-work">
        <button
          class="footnote-toggle"
          type="button"
          data-work-toggle=""
          aria-expanded={open}
          aria-controls={panelId}
          onClick={(event) => onToggle(event.currentTarget)}
        >
          <span class="footnote-mark" aria-hidden="true">
            ✳
          </span>
          <span class="footnote-toggle-label">Work notes</span>
          <span class="footnote-duration">{turn.duration}</span>
          <span class="footnote-toggle-sign" aria-hidden="true">
            {open ? "−" : "+"}
          </span>
        </button>
        <div id={panelId} class="footnote-notebook" hidden={!open}>
          {open && (
            <ol class="footnote-list" aria-label="Work calls">
              {turn.work.map(({ tool, label, payload }, index) => (
                <li class="footnote-entry" key={tool.callId}>
                  <span class="footnote-number" aria-hidden="true">
                    {String(index + 1).padStart(2, "0")}
                  </span>
                  <details class="tool-row is-call-row">
                    <summary>
                      <span class="tool-row-icon" aria-hidden="true">
                        <Icon name={label.icon === "terminal" ? "terminal" : "file-read"} />
                      </span>
                      <span class="tool-row-title">{label.title}</span>
                      <Icon name="chevron" />
                    </summary>
                    <div class="reference-tool-detail">
                      <pre>{payload.input}</pre>
                      <pre>{payload.output}</pre>
                    </div>
                  </details>
                </li>
              ))}
            </ol>
          )}
        </div>
      </div>
    </div>
  );
}
