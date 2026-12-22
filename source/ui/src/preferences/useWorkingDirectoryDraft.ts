import { useRef } from "preact/hooks";

export function useWorkingDirectoryDraft() {
  const expected = useRef<string | null>(null);
  return {
    expected: () => expected.current,
    setExpected: (saved: string | null) => {
      expected.current = saved;
    },
  };
}
