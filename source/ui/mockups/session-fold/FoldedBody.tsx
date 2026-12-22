import { createContext } from "preact";
import { useContext, useState } from "preact/hooks";
import { Icon } from "../../src/controls/Icon.tsx";
import type { Turn } from "./Scenario.ts";
import "./fold.css";

export type FoldLabelProps = { open: boolean; duration: string; work: Turn["work"] };

export function WorkedForLabel({ duration }: FoldLabelProps) {
  return (
    <>
      <Icon name="chevron" />
      <span>Worked for {duration}</span>
    </>
  );
}

export const FoldLabelContext = createContext(WorkedForLabel);

export function FoldedBody({ turn }: { turn: Turn; sessionId: string }) {
  const Label = useContext(FoldLabelContext);
  const [open, setOpen] = useState(false);
  return (
    <div class="folded-body">
      <div class="message message-user">
        <div class="message-text">{turn.prompt}</div>
      </div>
      <div class="folded-work">
        <div class="folded-work-heading">
          <button
            class="folded-work-trigger"
            type="button"
            aria-expanded={open}
            onClick={() => setOpen(!open)}
          >
            <Label open={open} duration={turn.duration} work={turn.work} />
          </button>
        </div>
        {open && (
          <div class="folded-work-list">
            {turn.work.map(({ tool, label, payload }) => (
              <details class="tool-row is-call-row" key={tool.callId}>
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
            ))}
          </div>
        )}
      </div>
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
    </div>
  );
}
