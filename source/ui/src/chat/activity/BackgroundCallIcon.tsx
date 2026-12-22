import { Icon } from "../../controls/Icon.tsx";

export function BackgroundCallIcon({ className }: { className: string }) {
  return (
    <span class={className} role="img" aria-label="Background call" title="Background call">
      <Icon name="background" />
    </span>
  );
}
