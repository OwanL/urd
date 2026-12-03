import type { SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type {
  TranscriptClear,
  TranscriptFrame,
  TranscriptWatch,
} from "../../sessions/transcript/TranscriptProtocol.ts";

// Workspace-only browser fixtures have no history; send their controls on an empty board.
export class FixtureTranscript {
  private watch: TranscriptWatch | null = null;
  private sequence = 0;
  private readonly send: (event: string, frame: TranscriptFrame) => void;
  private readonly readSnapshot: (session: string) => Promise<SessionSnapshot | null>;

  constructor(
    send: (event: string, frame: TranscriptFrame) => void,
    readSnapshot: (session: string) => Promise<SessionSnapshot | null>,
  ) {
    this.send = send;
    this.readSnapshot = readSnapshot;
  }

  async register(body: unknown): Promise<Response> {
    const request = JSON.parse(String(body)) as TranscriptWatch | TranscriptClear;
    this.watch = "session" in request ? request : null;
    this.sequence = 0;
    if (this.watch) await this.publish(this.watch);
    return new Response(null, { status: 204 });
  }

  async change(session: string): Promise<void> {
    if (this.watch?.session === session && this.sequence > 0) await this.publish(this.watch);
  }

  private async publish(watch: TranscriptWatch): Promise<void> {
    const snapshot = await this.readSnapshot(watch.session);
    if (!snapshot || this.watch !== watch) return;
    const previous = this.sequence++;
    const frame: TranscriptFrame = {
      session: watch.session,
      requestId: watch.requestId,
      epoch: watch.requestId,
      historyRevision: snapshot.historyRevision,
      formatterVersion: 10,
      sequence: this.sequence,
      watermark: String(this.sequence),
      snapshot,
      snapshotVersion: this.sequence,
      questionsVersion: 0,
    };
    if (previous) {
      this.send("transcriptDelta", { ...frame, baseSequence: previous });
      return;
    }
    this.send("transcriptSnapshot", {
      ...frame,
      target: watch.target,
      window: {
        state: {
          sessionId: watch.session,
          historyRevision: snapshot.historyRevision,
          positionVersion: 0,
          entryCount: 0,
          totalWeight: 0,
        },
        formatterVersion: frame.formatterVersion,
        blockCount: 0,
        blocks: [],
        rows: [],
        hasBefore: false,
        hasAfter: false,
      },
    });
  }
}

export async function fetchFixtureSnapshot(fetchFromServer: typeof fetch, session: string) {
  const response = await fetchFromServer(`/api/sessions/${session}/snapshot`);
  return response.ok ? ((await response.json()) as SessionSnapshot) : null;
}
