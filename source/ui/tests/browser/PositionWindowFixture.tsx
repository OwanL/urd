import { render } from "preact";
import { useCallback, useState } from "preact/hooks";
import { usePositionWindow } from "../../chat/transcript/reading/usePositionWindow.ts";
import type { TranscriptNavigationStore } from "../../chat/transcript/navigation/useTranscriptNavigation.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptPositionWindow } from "../../sessions/transcript/Messages.ts";

interface Request {
  fraction: number;
  aborted: boolean;
  resolve: () => void;
}

const requests: Request[] = [];
const published: number[] = [];
const client = {
  locatePosition: (_session: string, _revision: number, fraction: number, signal: AbortSignal) =>
    new Promise<TranscriptPositionWindow>((resolve) => {
      const request: Request = {
        fraction,
        aborted: false,
        resolve: () =>
          resolve({
            state: { totalWeight: 1000 },
            target: { rank: fraction },
            entries: [{ position: { prefixWeight: fraction * 1000 - 10, weight: 20 } }],
            hasBefore: true,
            hasAfter: true,
          } as unknown as TranscriptPositionWindow),
      };
      signal.addEventListener("abort", () => (request.aborted = true));
      requests.push(request);
    }),
} as unknown as SessionClient;
const store = { load: () => ({ value: { state: null } }) } as unknown as TranscriptNavigationStore;

function Fixture() {
  const [root, setRoot] = useState<HTMLDivElement | null>(null);
  const [hasWindow, setHasWindow] = useState(false);
  const setWindow = useCallback(
    (
      next: TranscriptPositionWindow,
      _fraction: number,
      _initial: boolean,
      finish: (accepted: boolean) => void,
    ) => {
      published.push(next.target!.rank);
      setHasWindow(true);
      finish(true);
    },
    [],
  );
  const getReadFraction = useCallback(() => 1, []);
  const onSuspended = useCallback(() => {}, []);
  const reading = usePositionWindow({
    getRefreshAnchor: () => null,
    client,
    sessionId: "session",
    historyRevision: 1,
    notice: null,
    transcriptRemoval: null,
    visible: true,
    documentInactive: false,
    root,
    hasWindow,
    store,
    getReadFraction,
    setWindow,
    onSuspended,
  });
  Object.assign(window, { positionFixture: { requests, published, seek: reading.updateSeek } });
  return <div ref={setRoot} style={{ width: "400px", height: "300px" }} />;
}

render(<Fixture />, document.body);
