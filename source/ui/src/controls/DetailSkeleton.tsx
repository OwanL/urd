import type { ComponentChildren } from "preact";
import { useEffect, useState } from "preact/hooks";

// Reserve the space on open. Only paint placeholders if the read is still pending.
export function DetailSkeleton({
  label,
  class: className,
  fallback,
  children = (
    <>
      <span />
      <span />
    </>
  ),
}: {
  label: string;
  class: string;
  fallback?: string;
  children?: ComponentChildren;
}) {
  const [visible, setVisible] = useState(false);
  useEffect(() => {
    const timer = window.setTimeout(() => setVisible(true), 600);
    return () => window.clearTimeout(timer);
  }, []);

  return (
    <div class={`detail-skeleton ${className}`} role="status" aria-label={label}>
      {visible ? children : fallback}
    </div>
  );
}
