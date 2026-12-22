import type { ComponentChildren } from "preact";
import { Icon } from "./Icon.tsx";
import "./ErrorRow.css";

export function ErrorRow({
  children,
  class: className,
}: {
  children: ComponentChildren;
  class?: string;
}) {
  return (
    <div class={`error-row${className ? ` ${className}` : ""}`} role="alert">
      <Icon name="close" />
      <span>{children}</span>
    </div>
  );
}
