import type { RefObject } from "preact";
import { useLayoutEffect, useRef, useState } from "preact/hooks";

export interface CompactTabs {
  header: RefObject<HTMLElement | null>;
  title: string;
  open: boolean;
  setOpen(open: boolean): void;
}

// A narrow desktop window also needs phone proportions. On touch phones allow
// rotation and keyboard resizes without replacing the tab bar under the user.
const compactTabs = `
  (max-width: 600px) and (max-aspect-ratio: 2/3),
  (pointer: coarse) and (hover: none) and (max-width: 960px)
    and ((max-width: 600px) or (min-aspect-ratio: 16/9))
`;

export function useCompactTabs(title: string): CompactTabs | null {
  const header = useRef<HTMLElement>(null);
  const [open, setOpen] = useState(false);
  const [query] = useState(() => window.matchMedia(compactTabs));
  const [compact, setCompact] = useState(query.matches);
  useLayoutEffect(() => {
    const update = () => {
      setCompact(query.matches);
      if (!query.matches) setOpen(false);
    };
    query.addEventListener("change", update);
    update();
    return () => query.removeEventListener("change", update);
  }, [query]);
  return compact ? { header, title, open, setOpen } : null;
}
