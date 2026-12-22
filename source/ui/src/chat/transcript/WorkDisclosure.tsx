import { Icon } from "../../controls/Icon.tsx";
import { workDisclosureLabel } from "./WorkDisclosurePresentation.ts";
import "./work-disclosure.css";

export function WorkDisclosure({
  executionId,
  workingMs,
  open,
  placeholder = false,
  onToggle,
}: {
  executionId: string;
  workingMs: number | null;
  open: boolean;
  placeholder?: boolean | undefined;
  onToggle: (trigger: HTMLButtonElement) => void;
}) {
  return (
    <button
      class="work-disclosure"
      type="button"
      aria-expanded={open}
      data-work-trigger={placeholder ? undefined : executionId}
      data-work-placeholder={placeholder ? executionId : undefined}
      onClick={(event) => onToggle(event.currentTarget)}
    >
      <Icon name="chevron" />
      <span>{workDisclosureLabel(workingMs)}</span>
    </button>
  );
}
