import { Icon } from "../../controls/Icon.tsx";
import { workDisclosureLabel } from "./WorkDisclosurePresentation.ts";
import "./work-disclosure.css";

export function WorkDisclosure({
  workingMs,
  open,
  onToggle,
}: {
  workingMs: number | null;
  open: boolean;
  onToggle: (trigger: HTMLButtonElement) => void;
}) {
  return (
    <button
      class="work-disclosure"
      type="button"
      aria-expanded={open}
      onClick={(event) => onToggle(event.currentTarget)}
    >
      <Icon name="chevron" />
      <span>{workDisclosureLabel(workingMs)}</span>
    </button>
  );
}
