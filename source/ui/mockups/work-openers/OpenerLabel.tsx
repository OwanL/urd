import { Icon } from "../../src/controls/Icon.tsx";
import { WorkedForLabel, type FoldLabelProps } from "../session-fold/FoldedBody.tsx";
import "./labels.css";

export type OpenerStyle = "original" | "link" | "plus" | "count";

type OpenerLabelProps = FoldLabelProps & { style: OpenerStyle };

export function OpenerLabel({ style, ...props }: OpenerLabelProps) {
  if (style === "original") return <WorkedForLabel {...props} />;
  const { open, duration, work } = props;
  const calls = work.length;

  if (style === "link") {
    return (
      <>
        <span class="opener-label-link-text">{open ? "Hide work" : "Show work"}</span>
        <span class="opener-label-link-duration">{duration}</span>
      </>
    );
  }

  if (style === "plus") {
    return (
      <>
        <span>
          <strong class="opener-label-time">{duration}</strong> of work
        </span>
        <svg
          class="icon opener-label-plus-icon"
          width="14"
          height="14"
          viewBox="0 0 24 24"
          fill="none"
          stroke="currentColor"
          stroke-width="1.7"
          stroke-linecap="round"
          aria-hidden="true"
          focusable="false"
        >
          <path d={open ? "M5 12h14" : "M12 5v14M5 12h14"} />
        </svg>
      </>
    );
  }

  return (
    <>
      <Icon name="layers" />
      <span class="opener-label-count">
        {calls} tool {calls === 1 ? "call" : "calls"}
      </span>
      <span class="opener-label-count-duration">· {duration}</span>
    </>
  );
}
