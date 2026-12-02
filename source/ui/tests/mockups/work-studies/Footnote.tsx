import { useId } from "preact/hooks";
import { ToolRow } from "../../../chat/transcript/tool-calls/ToolRow.tsx";
import type { WorkDesignProps } from "./WorkDesign.ts";
import "./footnote.css";

export function Footnote({ turn, root, paused, open, onToggle }: WorkDesignProps) {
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
              {turn.work.map(({ tool, label }, index) => (
                <li class="footnote-entry" key={tool.callId}>
                  <span class="footnote-number" aria-hidden="true">
                    {String(index + 1).padStart(2, "0")}
                  </span>
                  <ToolRow tool={tool} label={label} root={root} paused={paused} />
                </li>
              ))}
            </ol>
          )}
        </div>
      </div>
    </div>
  );
}
