import type { SessionSnapshot } from "../../../src/sessions/SessionSnapshot.ts";
import type {
  TranscriptClear,
  TranscriptFrame,
  TranscriptWatch,
  TranscriptWindow,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";

type FixtureHistory = Pick<TranscriptWindow, "blocks" | "rows">;

export class FixtureTranscript {
  private watch: TranscriptWatch | null = null;
  private sequence = 0;
  private readonly send: (event: string, frame: TranscriptFrame) => void;
  private readonly readSnapshot: (session: string) => Promise<SessionSnapshot | null>;
  private readonly history: (session: string) => FixtureHistory;

  constructor(
    send: (event: string, frame: TranscriptFrame) => void,
    readSnapshot: (session: string) => Promise<SessionSnapshot | null>,
    history = (_session: string): FixtureHistory => ({ blocks: [], rows: [] }),
  ) {
    this.send = send;
    this.readSnapshot = readSnapshot;
    this.history = history;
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
    const { blocks, rows } = this.history(watch.session);
    this.send("transcriptSnapshot", {
      ...frame,
      target: watch.target,
      window: {
        state: {
          sessionId: watch.session,
          historyRevision: snapshot.historyRevision,
          positionVersion: 0,
          entryCount: rows.length,
          totalWeight: rows.length,
        },
        formatterVersion: frame.formatterVersion,
        blockCount: blocks.length,
        blocks,
        rows,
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
