import type { ComponentChildren } from "preact";
import { Icon } from "../../controls/Icon.tsx";
import "./response-status.css";

// Transcript warnings reuse the response status row without the prepass tooltip target.
export function ResponseWarningRow({ children }: { children: ComponentChildren }) {
  return (
    <div class="response-status-row response-warning-row is-warned">
      <Icon name="warning" />
      <span>{children}</span>
    </div>
  );
}
