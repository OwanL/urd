import type { FoldLabelProps } from "../session-fold/FoldedBody.tsx";
import "./first-step.css";

export function FirstStep({ open, duration, work }: FoldLabelProps) {
  const first = work[0];
  return (
    <span class="first-step-copy">
      <span class="first-step-caption">
        <span>{open ? "Hide work" : "Show work"}</span>
        <span class="first-step-duration">{duration}</span>
      </span>
      <span class="first-step-excerpt">
        <span class="first-step-line" aria-hidden={open}>
          <span class="first-step-title">
            {first?.label.title || first?.tool.name || "No steps"}
          </span>
          {work.length > 1 && <span class="first-step-more">and {work.length - 1} more</span>}
        </span>
        <span class="first-step-line" aria-hidden={!open}>
          {work.length} {work.length === 1 ? "step" : "steps"}
        </span>
      </span>
    </span>
  );
}
