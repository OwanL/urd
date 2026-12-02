import { useState } from "preact/hooks";
import type { WorkDesignProps } from "./WorkDesign.ts";
import "./peek.css";

export function Peek({ turn, sessionId, open, onToggle }: WorkDesignProps) {
  const [position, setPosition] = useState(0);
  const index = Math.min(position, Math.max(0, turn.work.length - 1));
  const current = turn.work[index];
  const reads = turn.work.filter(({ tool }) => tool.name === "read").length;
  const commands = turn.work.filter(({ tool }) => tool.name === "bash").length;
  const other = turn.work.length - reads - commands;
  const panelId = `peek-${sessionId}-${turn.id}`;

  return (
    <div class="peek" data-work-design="peek">
      <div class="peek-index">
        <button
          class="peek-toggle"
          type="button"
          data-work-toggle
          aria-expanded={open}
          aria-controls={panelId}
          onClick={(event) => onToggle(event.currentTarget)}
        >
          <span class="peek-toggle-label">Work trace</span>
          <span class="peek-summary">
            {reads} {reads === 1 ? "read" : "reads"} · {commands}{" "}
            {commands === 1 ? "command" : "commands"}
            {other > 0 ? ` · ${other} other` : ""}
          </span>
          <span class="peek-chevron" aria-hidden="true">
            {open ? "−" : "+"}
          </span>
        </button>
        <div class="peek-marks" aria-hidden="true">
          {turn.work.map(({ tool }, markIndex) => (
            <span
              key={tool.callId}
              class={`peek-mark${tool.name === "bash" ? " command" : ""}${open && markIndex === index ? " selected" : ""}`}
            />
          ))}
        </div>
      </div>
      <div id={panelId} class="peek-viewer" hidden={!open}>
        {open && current ? (
          <>
            <div class="peek-viewer-heading">
              <div class="peek-step-info" aria-live="polite" aria-atomic="true">
                <span class="peek-step-number">
                  {index + 1} / {turn.work.length}
                </span>
                <span class="peek-step-title" title={current.label.title}>
                  {current.label.title}
                </span>
              </div>
              <div class="peek-navigation" aria-label="Navigate work calls">
                <button
                  type="button"
                  aria-label="Previous work call"
                  aria-disabled={index === 0}
                  onClick={() => setPosition(Math.max(0, index - 1))}
                >
                  ←
                </button>
                <button
                  type="button"
                  aria-label="Next work call"
                  aria-disabled={index === turn.work.length - 1}
                  onClick={() => setPosition(Math.min(turn.work.length - 1, index + 1))}
                >
                  →
                </button>
              </div>
            </div>
            <div class="peek-payload">
              {(["input", "output"] as const).map((field) => (
                <div class="peek-payload-row" key={field}>
                  <span class="peek-payload-label">
                    {field === "output"
                      ? "Result"
                      : current.tool.name === "bash"
                        ? "Command"
                        : "Input"}
                  </span>
                  <div class="peek-values">
                    {turn.work.map((step, i) => (
                      <code key={step.tool.callId} aria-hidden={i !== index}>
                        {step.payload[field] || `No ${field}`}
                      </code>
                    ))}
                  </div>
                </div>
              ))}
            </div>
          </>
        ) : (
          <p class="peek-empty">No work calls in this turn.</p>
        )}
      </div>
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
    </div>
  );
}
