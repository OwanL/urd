import type { ComponentChildren } from "preact";

export function DetailSkeleton({
  label,
  class: className,
  children = (
    <>
      <span />
      <span />
    </>
  ),
}: {
  label: string;
  class: string;
  children?: ComponentChildren;
}) {
  return (
    <div class={`detail-skeleton ${className}`} role="status" aria-label={label}>
      {children}
    </div>
  );
}
