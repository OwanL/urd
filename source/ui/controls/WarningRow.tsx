import type { ComponentChildren } from "preact";
import { Icon } from "./Icon.tsx";
import "./WarningRow.css";

export function WarningRow({ children }: { children: ComponentChildren }) {
  return (
    <div class="warning-row">
      <Icon name="warning" />
      <span>{children}</span>
    </div>
  );
}
