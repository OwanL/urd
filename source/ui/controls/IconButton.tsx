import type { ButtonHTMLAttributes, ComponentChildren, Ref } from "preact";
import { Icon } from "./Icon.tsx";
import type { IconName } from "./Icon.tsx";
import { Tooltip } from "./Tooltip.tsx";
import "./icon-button.css";
import type { PopoverPlacement } from "./PopoverGeometry.ts";

type IconButtonProps = Omit<
  ButtonHTMLAttributes<HTMLButtonElement>,
  "title" | "children" | "aria-label"
> & {
  label: string;
  hint?: ComponentChildren;
  placement?: PopoverPlacement;
  buttonRef?: Ref<HTMLButtonElement>;
} & ({ icon: IconName; glyph?: never } | { icon?: never; glyph: ComponentChildren });

export function IconButton({
  icon,
  glyph,
  label,
  hint,
  placement = "above",
  buttonRef,
  class: className,
  ...props
}: IconButtonProps) {
  return (
    <Tooltip content={hint ?? label} placement={placement}>
      <button
        type="button"
        {...props}
        ref={buttonRef ?? null}
        class={`icon-button ${className ?? ""}`}
        aria-label={label}
      >
        {icon !== undefined ? <Icon name={icon} /> : glyph}
      </button>
    </Tooltip>
  );
}
