import { useLayoutEffect, useState } from "preact/hooks";

export function useCompactTabs() {
  const [query] = useState(() => window.matchMedia("(max-width: 600px)"));
  const [compact, setCompact] = useState(query.matches);
  useLayoutEffect(() => {
    const update = () => setCompact(query.matches);
    query.addEventListener("change", update);
    update();
    return () => query.removeEventListener("change", update);
  }, [query]);
  return compact;
}
