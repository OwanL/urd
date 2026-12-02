import { Icon } from "../../controls/Icon.tsx";
import type { TranscriptWork } from "../../sessions/transcript/Messages.ts";
import { workDisclosureLabel } from "./WorkDisclosurePresentation.ts";
import "./work-disclosure.css";

export function WorkDisclosure({
  work,
  open,
  pending = false,
  placeholder = false,
  onToggle,
}: {
  work: TranscriptWork;
  open: boolean;
  pending?: boolean | undefined;
  placeholder?: boolean | undefined;
  onToggle?: ((executionId: string, trigger: HTMLButtonElement) => void) | undefined;
}) {
  return (
    <button
      class="work-disclosure"
      type="button"
      aria-expanded={open}
      aria-busy={pending || undefined}
      data-chevron-open={open !== pending ? "" : undefined}
      data-work-trigger={placeholder ? undefined : work.executionId}
      data-work-placeholder={placeholder ? work.executionId : undefined}
      onClick={(event) => onToggle?.(work.executionId, event.currentTarget)}
    >
      <Icon name="chevron" />
      <span>{workDisclosureLabel(work.workingMs)}</span>
    </button>
  );
}
