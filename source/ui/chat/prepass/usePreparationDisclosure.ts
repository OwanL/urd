import { useCallback, useMemo, useState } from "preact/hooks";

interface DisclosureChoice {
  readonly open: boolean;
  readonly settled: boolean;
}

export interface PreparationDisclosure {
  readonly choices: ReadonlyMap<string, DisclosureChoice>;
  readonly remember: (key: string, open: boolean, settled: boolean) => void;
  readonly settle: (key: string) => void;
}

const maxRememberedDisclosures = 64;

// Lives above the transient tail and the virtualized transcript rows of one chat.
export function usePreparationDisclosure(): PreparationDisclosure {
  const [choices, setChoices] = useState<ReadonlyMap<string, DisclosureChoice>>(() => new Map());
  const remember = useCallback((key: string, open: boolean, settled: boolean) => {
    setChoices((previous) => {
      const choice = previous.get(key);
      if (choice?.open === open && choice.settled === settled) return previous;
      const next = new Map(previous);
      next.delete(key);
      next.set(key, { open, settled });
      if (next.size > maxRememberedDisclosures) next.delete(next.keys().next().value!);
      return next;
    });
  }, []);
  const settle = useCallback((key: string) => {
    setChoices((previous) => {
      const choice = previous.get(key);
      if (!choice || choice.settled) return previous;
      const next = new Map(previous);
      next.set(key, { open: false, settled: true });
      return next;
    });
  }, []);
  return useMemo(() => ({ choices, remember, settle }), [choices, remember, settle]);
}
