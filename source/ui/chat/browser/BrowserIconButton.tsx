import type { ButtonHTMLAttributes } from "preact";
import { IconButton } from "../../controls/IconButton.tsx";
import { BrowserIcon } from "./BrowserIcon.tsx";
import type { BrowserIconName } from "./BrowserIcon.tsx";

interface BrowserIconButtonProps extends Omit<
  ButtonHTMLAttributes<HTMLButtonElement>,
  "title" | "children" | "aria-label"
> {
  icon: BrowserIconName;
  label: string;
}

export function BrowserIconButton({
  icon,
  label,
  class: className,
  ...props
}: BrowserIconButtonProps) {
  return (
    <IconButton {...props} glyph={<BrowserIcon name={icon} />} label={label} class={className} />
  );
}
