import { useCallback, useMemo, useState } from "preact/hooks";

export interface PreparationDisclosure {
  readonly choices: ReadonlyMap<string, boolean>;
  readonly remember: (key: string, open: boolean) => void;
}

const maxRememberedDisclosures = 64;

// Lives above the transient tail and the virtualized transcript rows of one chat.
export function usePreparationDisclosure(): PreparationDisclosure {
  const [choices, setChoices] = useState<ReadonlyMap<string, boolean>>(() => new Map());
  const remember = useCallback((key: string, open: boolean) => {
    setChoices((previous) => {
      if (previous.get(key) === open) return previous;
      const next = new Map(previous);
      next.delete(key);
      next.set(key, open);
      if (next.size > maxRememberedDisclosures) next.delete(next.keys().next().value!);
      return next;
    });
  }, []);
  return useMemo(() => ({ choices, remember }), [choices, remember]);
}
