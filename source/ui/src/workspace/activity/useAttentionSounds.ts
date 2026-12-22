import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { AttentionKind } from "../../sessions/SessionEvents.ts";
import { AttentionChimes } from "./AttentionChimes.ts";

export function useAttentionSounds(enabled: boolean) {
  const current = useRef(enabled);
  const [chimes] = useState(() => new AttentionChimes());
  useLayoutEffect(() => {
    current.current = enabled;
    if (!enabled) chimes.dispose();
    else if (navigator.userActivation?.isActive) chimes.unlock();
  }, [chimes, enabled]);
  useEffect(() => {
    function unlock(event: Event) {
      if (event.isTrusted && current.current) chimes.unlock();
    }
    window.addEventListener("pointerup", unlock, true);
    window.addEventListener("keydown", unlock, true);
    return () => {
      window.removeEventListener("pointerup", unlock, true);
      window.removeEventListener("keydown", unlock, true);
      chimes.dispose();
    };
  }, [chimes]);

  return useCallback(
    (kind: AttentionKind) => {
      if (current.current) chimes.play(kind);
    },
    [chimes],
  );
}
