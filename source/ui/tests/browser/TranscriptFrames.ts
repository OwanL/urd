import assert from "node:assert/strict";
import { errors, type Page } from "playwright";

export const transcriptPort = "[data-transcript]";

export async function afterPaint(page: Page) {
  await page.evaluate(
    () =>
      new Promise<void>((done) => requestAnimationFrame(() => requestAnimationFrame(() => done()))),
  );
}

// Locator visibility alone includes elements that are clipped by the scrollport.
export async function visibleTranscriptText(page: Page, marker: string) {
  const visible = page.waitForFunction(
    ({ port, marker }) => {
      const viewport = document.querySelector(port);
      if (!viewport?.textContent?.includes(marker)) return false;
      const bounds = viewport.getBoundingClientRect();
      const walker = document.createTreeWalker(viewport, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        const index = node.textContent?.indexOf(marker) ?? -1;
        if (
          index < 0 ||
          !node.parentElement?.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })
        )
          continue;
        const range = new Range();
        range.setStart(node, index);
        range.setEnd(node, index + marker.length);
        const rect = range.getBoundingClientRect();
        if (rect.top >= bounds.top - 1 && rect.bottom <= bounds.bottom + 1 && rect.width > 0)
          return true;
      }
      return false;
    },
    { port: transcriptPort, marker },
  );
  try {
    await visible;
  } catch (cause) {
    if (!(cause instanceof errors.TimeoutError)) throw cause;
    const state = await page.evaluate((port) => {
      const viewport = document.querySelector<HTMLElement>(port);
      return {
        transcript: viewport?.innerText.slice(0, 500) ?? "missing scrollport",
        alerts: Array.from(document.querySelectorAll<HTMLElement>('[role="alert"]'), (node) =>
          node.innerText.slice(0, 200),
        ),
      };
    }, transcriptPort);
    throw new Error(
      `No visible transcript text ${JSON.stringify(marker)}: ${JSON.stringify(state)}`,
      {
        cause,
      },
    );
  }
}

type VisibleRow = {
  id: string;
  block: string;
  text: string;
  top: number;
  height: number;
  titles: string[];
};
type FrameRecord = {
  positionVersion: string | null;
  viewport: { top: number; bottom: number } | null;
  rows: VisibleRow[];
};

// Sample the rows that actually intersect the live viewport, not staged candidates or overscan.
export async function recordTranscriptFrames(page: Page, options?: { recordMissing?: true }) {
  const sampleOptions = { port: transcriptPort, ...options };
  await page.evaluate(({ port, recordMissing }) => {
    const state = { frames: [] as FrameRecord[], handle: 0 };
    (window as Window & { transcriptTestFrames?: typeof state }).transcriptTestFrames = state;
    const sample = () => {
      const viewport = document.querySelector(port);
      if (viewport?.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })) {
        const bounds = viewport.getBoundingClientRect();
        const rows = Array.from(viewport.querySelectorAll<HTMLElement>("[data-transcript-row]"));
        state.frames.push({
          positionVersion: viewport.getAttribute("data-transcript-position-version"),
          viewport: { top: bounds.top, bottom: bounds.bottom },
          rows: rows.flatMap((row) => {
            const rect = row.getBoundingClientRect();
            if (
              !row.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) ||
              rect.bottom <= bounds.top
            )
              return [];
            if (rect.top >= bounds.bottom) return [];
            // Appending can disable edit actions without changing the transcript content.
            const text = row.querySelector(".message-edit-action")
              ? row.innerText.replace(/\n{2}Edit message(?=\n|$)/, "")
              : row.innerText;
            return [
              {
                id: row.dataset.transcriptRow!,
                block: row.dataset.transcriptBlock!,
                text,
                top: rect.top - bounds.top,
                height: rect.height,
                titles: Array.from(row.querySelectorAll<HTMLElement>(".subagent-title"), (title) =>
                  title.innerText.trim(),
                ),
              },
            ];
          }),
        });
      } else if (recordMissing) {
        state.frames.push({ positionVersion: null, viewport: null, rows: [] });
      }
      if (state.frames.length < 1_200) state.handle = requestAnimationFrame(sample);
    };
    sample();
  }, sampleOptions);
  return async () =>
    page.evaluate(() => {
      const scope = window as Window & {
        transcriptTestFrames?: { frames: FrameRecord[]; handle: number };
      };
      const state = scope.transcriptTestFrames!;
      cancelAnimationFrame(state.handle);
      delete scope.transcriptTestFrames;
      return state.frames;
    });
}

export function assertStableRows(frames: FrameRecord[], committedVersion: number) {
  const baseline = frames[0]?.rows;
  assert.ok(baseline?.length && frames.length > 2, "expected readable rows across several frames");
  assert.notEqual(
    frames[0]?.positionVersion,
    String(committedVersion),
    "must sample before the commit",
  );
  assert.equal(
    frames.at(-1)?.positionVersion,
    String(committedVersion),
    "must sample the applied commit",
  );
  // A notice can move the port while the content stays fixed on screen. Compare
  // each overlap with both the first and previous frame, so clipping is not a
  // pop-in but newly exposed areas and cumulative shifts are still checked.
  assert.ok(
    frames.every(({ viewport }) => viewport),
    "transcript disappeared",
  );
  const compare = (before: FrameRecord, after: FrameRecord) => {
    const top = Math.max(before.viewport!.top, after.viewport!.top);
    const bottom = Math.min(before.viewport!.bottom, after.viewport!.bottom);
    assert.ok(bottom > top, "expected overlapping viewports");
    const visible = ({ rows, viewport }: FrameRecord) =>
      rows.filter((row) => {
        const screenTop = viewport!.top + row.top;
        return screenTop + row.height > top && screenTop < bottom;
      });
    const expected = visible(before);
    const rows = visible(after);
    assert.ok(expected.length, "expected readable rows in the overlapping viewport");
    assert.deepEqual(
      rows.map(({ block, text }) => [block, text]),
      expected.map(({ block, text }) => [block, text]),
      `visible blocks changed at position version ${after.positionVersion}`,
    );
    for (const [index, row] of rows.entries()) {
      const prior = expected[index]!;
      const shift = after.viewport!.top + row.top - (before.viewport!.top + prior.top);
      const resize = row.height - prior.height;
      assert.ok(
        Math.abs(shift) <= 1 && Math.abs(resize) <= 1,
        `${row.block} shifted ${shift}px and resized ${resize}px at position version ${after.positionVersion}`,
      );
    }
  };
  for (let index = 1; index < frames.length; index++) {
    compare(frames[0]!, frames[index]!);
    if (index > 1) compare(frames[index - 1]!, frames[index]!);
  }
}

export function assertStableAnchor(frames: FrameRecord[], marker: string) {
  const first = frames[0]?.rows.find((row) => row.text.includes(marker));
  assert.ok(first, `Initial frame does not show ${marker}`);
  assert.ok(frames.length > 2, "expected several frames while the stream advances");
  for (const { rows } of frames) {
    const current = rows.find((row) => row.id === first.id);
    assert.ok(current, `Reading anchor disappeared: ${marker}`);
    assert.ok(current.text.includes(marker), `Anchor text changed: ${marker}`);
    assert.ok(
      Math.abs(current.top - first.top) <= 1,
      `Reading anchor shifted: ${current.top - first.top}px`,
    );
  }
}
