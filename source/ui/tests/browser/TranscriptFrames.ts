import assert from "node:assert/strict";
import { errors, type Page } from "playwright";

export const transcriptPort = "[data-projected-transcript]";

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
type FrameRecord = { positionVersion: string | null; rows: VisibleRow[] };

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
        const rows = Array.from(viewport.querySelectorAll<HTMLElement>("[data-projected-row]"));
        state.frames.push({
          positionVersion: viewport.getAttribute("data-projected-position-version"),
          rows: rows.flatMap((row) => {
            const rect = row.getBoundingClientRect();
            if (
              !row.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) ||
              rect.bottom <= bounds.top
            )
              return [];
            if (rect.top >= bounds.bottom) return [];
            return [
              {
                id: row.dataset.projectedRow!,
                block: row.dataset.projectedBlock!,
                text: row.innerText,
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
        state.frames.push({ positionVersion: null, rows: [] });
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
  const expectedRows = baseline.map(({ block, text }) => [block, text]);
  for (const { rows, positionVersion } of frames.slice(1)) {
    assert.deepEqual(
      rows.map(({ block, text }) => [block, text]),
      expectedRows,
      `visible blocks changed at position version ${positionVersion}`,
    );
    for (const [index, row] of rows.entries()) {
      const prior = baseline[index]!;
      assert.ok(
        Math.abs(row.top - prior.top) <= 1 && Math.abs(row.height - prior.height) <= 1,
        `${row.block} shifted or resized at position version ${positionVersion}`,
      );
    }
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
