import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { chromium, type Page, type Request } from "playwright";
import type { UserMessageReceipt } from "../../sessions/inputs/UserMessageSubmission.ts";
import type {
  TranscriptTarget,
  TranscriptWatch,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import { readTranscript } from "../support/ReadTranscript.ts";
import { installHeldTranscriptSnapshot } from "./HeldTranscriptSnapshot.ts";
import {
  afterPaint,
  assertStableAnchor,
  assertStableRows,
  transcriptPort,
  recordTranscriptFrames,
  visibleTranscriptText,
} from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

// Run explicitly with a Release Server containing the built production UI.
const options = { timeout: 120_000 };
const tab = (page: Page, id: string) => page.locator(`#tab-${id}`);
const jump = (page: Page) => page.getByRole("button", { name: "Jump to latest" });
const watchPath = /\/api\/events\/[^/]+\/transcript$/;

function transcriptWatch(request: Request): TranscriptWatch | null {
  if (request.method() !== "POST" || !watchPath.test(new URL(request.url()).pathname)) return null;
  const body = request.postDataJSON() as Partial<TranscriptWatch> | null;
  return body?.session && body.target ? (body as TranscriptWatch) : null;
}

async function waitForWatch(page: Page, session: string, kind: TranscriptTarget["kind"]) {
  const request = await page.waitForRequest((request) => {
    const watch = transcriptWatch(request);
    return watch?.session === session && watch.target.kind === kind;
  });
  return transcriptWatch(request)!;
}

async function waitForParsedSnapshot(page: Page, requestId: string, parts: number) {
  await page.waitForFunction(
    ({ requestId, parts }) =>
      performance.getEntriesByName("urd:transcript:frame-parsed").filter((entry) => {
        const detail = (entry as PerformanceMark).detail;
        return detail.requestId === requestId && detail.name === "transcriptSnapshot";
      }).length === parts,
    { requestId, parts },
  );
}

async function openOlderHistory(page: Page, marker: string) {
  const port = page.getByRole("region", { name: "Conversation" });
  // Stay in the scrollport padding, outside nested scrollable work disclosures.
  await port.hover({ position: { x: 5, y: 5 } });
  for (let step = 0; step < 120; step++) {
    const visible = await port.getByText(marker, { exact: true }).evaluateAll((nodes) =>
      nodes.some((node) => {
        const bounds = node.closest("[data-transcript]")?.getBoundingClientRect();
        const rect = node.getBoundingClientRect();
        return (
          bounds &&
          node.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) &&
          rect.top >= bounds.top - 1 &&
          rect.bottom <= bounds.bottom + 1 &&
          rect.width > 0
        );
      }),
    );
    if (visible) {
      await visibleTranscriptText(page, marker);
      await jump(page).waitFor();
      return;
    }
    // A wheel can move within the loaded window without causing a commit. Keep
    // scrolling through native edges instead of treating each input as a seek.
    await page.mouse.wheel(0, -900);
    await page.waitForTimeout(100);
  }
  assert.fail(`Could not reach older history: ${marker}`);
}

async function waitForHeldSnapshot(page: Page) {
  await page.waitForFunction(() => {
    const gate = window.transcriptSnapshotGate;
    return gate.parts > 0 && gate.parts === gate.received;
  });
}

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((complete) => {
    resolve = complete;
  });
  return { promise, resolve };
}

async function sendFromComposer(page: Page, id: string, text: string) {
  const message = page.getByRole("textbox", { name: "Message" });
  await message.fill(text);
  const send = page.getByRole("button", { name: "Send", exact: true });
  await page.waitForFunction(() => {
    const button = document.querySelector('button[aria-label="Send"]');
    return button && !button.matches(':disabled, [aria-disabled="true"]');
  });
  const [response] = await Promise.all([
    page.waitForResponse(
      (response) =>
        response.request().method() === "POST" &&
        new URL(response.url()).pathname === `/api/sessions/${id}/message-submissions`,
    ),
    send.click(),
  ]);
  assert.equal(response.ok(), true, `Send returned HTTP ${response.status()}`);
  const receipt = (await response.json()) as UserMessageReceipt;
  assert.equal(receipt.acceptance, "accepted");
  assert.ok(receipt.executionId);
  return receipt.executionId;
}

void test(
  "Workspaces keep independent reading positions through seeks, commits and Send",
  options,
  workspaceReading(),
);

function workspaceReading() {
  return async (t: TestContext) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const rootMarker = "Archived opening prompt";
    const tailLead = "Last archived paragraph before the answer";
    const tailMarker = "Archived answer completed";
    const historicalBody = Array.from(
      { length: 180 },
      (_, index) =>
        `Archive paragraph ${index + 1}: ${"An ordinary synthetic sentence. ".repeat(6)}`,
    )
      .concat(tailLead, tailMarker)
      .join("\n\n");
    await waitForRun(host.client, id, await host.run(id, rootMarker, { text: historicalBody }));
    const neighbors = [];
    for (let number = 0; number < 5; number++) {
      const neighbor = await host.create();
      neighbors.push(neighbor);
      await waitForRun(
        host.client,
        neighbor,
        await host.run(neighbor, `Open neighboring session ${number}`, {
          text: `Neighbor ready ${number}`,
        }),
      );
    }

    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({
        viewport: { width: 1_280, height: 800 },
        reducedMotion: "reduce",
      }),
      neighbors[0]!,
      installHeldTranscriptSnapshot,
    );
    const pageErrors: string[] = [];
    page.on("pageerror", (error) => pageErrors.push(error.message));
    await visibleTranscriptText(page, "Neighbor ready 0");
    const legacyReads: string[] = [];
    page.on("request", (request) => {
      const path = new URL(request.url()).pathname;
      if (path.includes("/markdown/") || path.includes("/support/")) legacyReads.push(path);
    });
    const endCold = await recordTranscriptFrames(page);
    const [watch] = await Promise.all([waitForWatch(page, id, "tail"), tab(page, id).click()]);
    assert.equal(watch.version, 4);
    const height = watch.viewportHeight;
    assert.ok(
      height > 0 && height < page.viewportSize()!.height,
      "watch geometry should exclude the workspace strip and composer",
    );
    await visibleTranscriptText(page, tailMarker);
    const firstArchive = (await endCold()).find(({ rows }) =>
      rows.some((row) => /Archive(?:d| paragraph)/.test(row.text)),
    );
    for (const paragraph of [tailLead, tailMarker])
      assert.ok(
        firstArchive?.rows.some((row) => row.text.includes(paragraph)),
        `${paragraph} is present on the archive's first visible frame`,
      );
    assert.deepEqual(
      legacyReads,
      [],
      "open must not fetch Markdown bodies or separate support data",
    );
    assert.equal(
      await page.locator(transcriptPort).getByText(rootMarker, { exact: true }).count(),
      0,
    );

    await verifySustainedScrolling(page, "wheel");
    const mobileContext = await browser.newContext({
      viewport: { width: 390, height: 700 },
      isMobile: true,
      hasTouch: true,
      reducedMotion: "reduce",
    });
    const mobile = await host.browserPage(mobileContext, id);
    await visibleTranscriptText(mobile, tailMarker);
    await verifySustainedScrolling(mobile, "touch");
    await mobileContext.close();

    await openOlderHistory(page, rootMarker);
    for (const [index, neighbor] of neighbors.entries()) {
      await tab(page, neighbor).click();
      await visibleTranscriptText(page, `Neighbor ready ${index}`);
    }
    assert.equal(
      await page.getByText(rootMarker, { exact: true }).count(),
      0,
      "old transcript DOM is evicted",
    );
    const previous = neighbors.at(-1)!;
    const previousComposer = page.getByRole("textbox", { name: "Message" });
    await previousComposer.fill("Draft for the previous chat");
    await page.evaluate(() => window.transcriptSnapshotGate.arm("anchor"));
    await tab(page, id).click();
    await waitForHeldSnapshot(page);
    await visibleTranscriptText(page, `Neighbor ready ${neighbors.length - 1}`);
    assert.equal(await tab(page, previous).getAttribute("aria-selected"), "true");
    assert.equal(await tab(page, id).getAttribute("aria-selected"), "false");
    assert.equal(await previousComposer.inputValue(), "Draft for the previous chat");
    assert.equal(
      await page.getByText(rootMarker, { exact: true }).count(),
      0,
      "evicted return must fetch the saved anchor, not reuse the old viewport",
    );
    await page.evaluate(() => window.transcriptSnapshotGate.release());
    await visibleTranscriptText(page, rootMarker);
    assert.equal(await tab(page, id).getAttribute("aria-selected"), "true");
    assert.equal(await previousComposer.inputValue(), "");
    await jump(page).waitFor();

    const observer = await host.browserPage(
      await browser.newContext({ viewport: { width: 900, height: 680 }, reducedMotion: "reduce" }),
      id,
    );
    await visibleTranscriptText(observer, tailMarker);
    for (const client of [page, observer])
      assert.equal(await client.evaluate(() => document.visibilityState), "visible");
    await verifyIndependentAnchors(host, id, page, observer, rootMarker);

    const streamEnd = "Streaming section 019";
    const sections = Array.from(
      { length: 20 },
      (_, index) => `Streaming section ${String(index).padStart(3, "0")}: ${"word ".repeat(8)}\n\n`,
    );
    host.model.enqueue({ text: sections.join(""), chunkSize: sections[0]!.length, delayMs: 150 });
    const endDetached = await recordTranscriptFrames(page);
    const remoteRun = await sendFromComposer(
      observer,
      id,
      "Send while the other client is reading history",
    );
    await visibleTranscriptText(observer, streamEnd);
    await waitForRun(host.client, id, remoteRun);
    assertStableAnchor(await endDetached(), rootMarker);

    // Hold the actual Jump result, then let another client advance the transcript before it arrives.
    await page.evaluate(() => window.transcriptSnapshotGate.arm("tail"));
    const conversation = page.getByRole("region", { name: "Conversation" });
    await jump(page).focus();
    const [heldJump] = await Promise.all([
      waitForWatch(page, id, "tail"),
      jump(page).press("Enter"),
    ]);
    await waitForHeldSnapshot(page);
    assert.ok(await conversation.evaluate((port) => port === document.activeElement));
    assert.equal(heldJump.version, 4);
    await visibleTranscriptText(page, rootMarker);
    assert.equal(
      await jump(page).isVisible(),
      true,
      "Jump remains visible until a tail is verified",
    );
    const endJump = await recordTranscriptFrames(page);
    const newReply = "The second client moved the latest message";
    host.model.enqueue({ text: newReply });
    const newerRun = await sendFromComposer(observer, id, "Advance beyond the held Jump result");
    await visibleTranscriptText(observer, newReply);
    await waitForRun(host.client, id, newerRun);
    const { heldVersion, parts } = await page.evaluate(() => {
      const gate = window.transcriptSnapshotGate;
      gate.release();
      return { heldVersion: gate.positionVersion, parts: gate.parts };
    });
    await waitForParsedSnapshot(page, heldJump.requestId, parts);
    await afterPaint(page);
    assert.equal(typeof heldVersion, "number", "held tail has a real durable source version");
    await visibleTranscriptText(page, newReply);
    await jump(page).waitFor({ state: "hidden" });
    assert.ok(await conversation.evaluate((port) => port === document.activeElement));
    const jumpFrames = await endJump();
    assert.ok(
      jumpFrames.at(-1)?.positionVersion,
      "production view exposes its applied position version",
    );
    const reverted = jumpFrames.some(
      ({ positionVersion, rows }) =>
        positionVersion === String(heldVersion) && rows.some((row) => row.text.includes(streamEnd)),
    );
    assert.equal(
      reverted,
      false,
      `the superseded tail never becomes the visible Jump destination\n${(await page.evaluate(() => window.transcriptSnapshotGate.trace)).join("\n")}`,
    );

    await openOlderHistory(page, rootMarker);
    const localInput = "My local Send must restore follow";
    const localReply = "Local send reached the shared tail";
    host.model.enqueue({ text: localReply });
    const submitHeld = deferred();
    const releaseSubmit = deferred();
    await page.route(
      `**/api/sessions/${id}/message-submissions`,
      async (route) => {
        submitHeld.resolve();
        await releaseSubmit.promise;
        await route.continue();
      },
      { times: 1 },
    );
    await page.evaluate(() => {
      // The button becomes Send when the helper fills the composer.
      function recordNextFrame(event: MouseEvent) {
        const button =
          event.target instanceof Element
            ? event.target.closest<HTMLButtonElement>('button[aria-label="Send"]')
            : null;
        if (!button) return;
        document.removeEventListener("click", recordNextFrame, true);
        const form = button.form;
        requestAnimationFrame(() => {
          const notice = form?.querySelector("[data-transcript-send-ack]");
          document.documentElement.dataset.sendAckNextFrame = notice?.textContent?.trim() ?? "";
        });
      }
      document.addEventListener("click", recordNextFrame, true);
    });
    const tailWatch = waitForWatch(page, id, "tail");
    const sending = sendFromComposer(page, id, localInput);
    try {
      await Promise.race([
        submitHeld.promise,
        sending.then(() => assert.fail("Send bypassed the network hold")),
      ]);
      await page.waitForFunction(
        () => document.documentElement.dataset.sendAckNextFrame !== undefined,
      );
      assert.equal(await page.locator("html").getAttribute("data-send-ack-next-frame"), "Sending…");
      assert.equal((await tailWatch).version, 4);
    } finally {
      releaseSubmit.resolve();
    }
    const localRun = await sending;
    await visibleTranscriptText(page, localInput);
    await visibleTranscriptText(page, localReply);
    await visibleTranscriptText(observer, localReply);
    await jump(page).waitFor({ state: "hidden" });
    assert.equal(
      await page.locator(transcriptPort).getByText(localInput, { exact: true }).count(),
      1,
    );
    await waitForRun(host.client, id, localRun);

    await page.setViewportSize({ width: 920, height: 700 });
    await afterPaint(page);
    assert.equal(await jump(page).isVisible(), false, "viewport resize must not detach follow");
    const resizeReply = "Following survives a programmatic viewport resize";
    host.model.enqueue({ text: resizeReply });
    await sendFromComposer(observer, id, "Send after another client's layout changes");
    await visibleTranscriptText(page, resizeReply);
    await jump(page).waitFor({ state: "hidden" });
    assert.deepEqual(pageErrors, []);
    assert.deepEqual(
      legacyReads,
      [],
      "The transcript must not fetch legacy Markdown or support data",
    );
  };
}

async function verifySustainedScrolling(page: Page, input: "wheel" | "touch") {
  const port = page.getByRole("region", { name: "Conversation" });
  const box = await port.boundingBox();
  assert.ok(box);
  const cdp = input === "touch" ? await page.context().newCDPSession(page) : null;
  const visibleParagraph = () =>
    port.evaluate((node) => {
      const bounds = node.getBoundingClientRect();
      return [...node.querySelectorAll("p")].flatMap((paragraph) => {
        const rect = paragraph.getBoundingClientRect();
        const number = /Archive paragraph (\d+):/.exec(paragraph.textContent ?? "")?.[1];
        return number && rect.bottom > bounds.top && rect.top < bounds.bottom ? [+number] : [];
      });
    });
  const initial = await visibleParagraph();
  assert.ok(initial.length, `${input}: expected archive paragraphs at the tail`);
  const commits = await page.evaluate(
    () => performance.getEntriesByName("urd:transcript:viewport-commit").length,
  );
  const seen = [...initial];
  await port.hover();
  for (let step = 0; step < 24; step++) {
    if (cdp) {
      const x = box.x + box.width / 2;
      await cdp.send("Input.dispatchTouchEvent", {
        type: "touchStart",
        touchPoints: [{ x, y: box.y + box.height * 0.3 }],
      });
      await cdp.send("Input.dispatchTouchEvent", {
        type: "touchMove",
        touchPoints: [{ x, y: box.y + box.height * 0.7 }],
      });
      await cdp.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    } else {
      await page.mouse.wheel(0, -240);
    }
    await page.waitForTimeout(60);
    seen.push(...(await visibleParagraph()));
  }
  await jump(page).waitFor();
  const replacements = await page.evaluate(
    (before) => performance.getEntriesByName("urd:transcript:viewport-commit").length - before,
    commits,
  );
  assert.ok(replacements >= 1, `${input}: expected a bounded window commit`);
  assert.ok(
    Math.min(...seen) <= Math.min(...initial) - 20,
    `${input}: sustained upward input must reach substantially older paragraphs: ${seen.join(", ")}`,
  );
  await cdp?.detach();
}

void test("Transcript selection drag keeps paging into older history", options, async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  const marker = "Selection paragraph 1599:";
  const history = Array.from(
    { length: 1600 },
    (_, i) =>
      `Selection paragraph ${i}: Alpha bravo charlie delta echo foxtrot. Select this paragraph to test scrolling.`,
  ).join("\n\n");
  await waitForRun(
    host.client,
    session,
    await host.run(session, "Selection drag archive", { text: history }),
  );

  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
    session,
  );
  await visibleTranscriptText(page, marker);
  const port = page.getByRole("region", { name: "Conversation" });
  // Finish the normal follow-to-reading update before isolating adjacent paging.
  const commitMark = "urd:transcript:viewport-commit";
  const commits = await page.evaluate(
    (mark) => performance.getEntriesByName(mark).length,
    commitMark,
  );
  await port.hover();
  await Promise.all([waitForWatch(page, session, "anchor"), page.mouse.wheel(0, -120)]);
  await page.waitForFunction(
    ({ mark, before }) => performance.getEntriesByName(mark).length > before,
    { mark: commitMark, before: commits },
  );
  const oldest = await port.evaluate((node) => {
    const paragraphs = [...node.querySelectorAll("p")].filter((row) => row.checkVisibility());
    return Math.min(
      ...paragraphs.flatMap((row) => {
        const number = /Selection paragraph (\d+):/.exec(row.textContent ?? "")?.[1];
        return number === undefined ? [] : [Number(number)];
      }),
    );
  });
  assert.ok(Number.isFinite(oldest) && oldest > 0, "the tail must omit older history");

  const isOlderWatch = (request: Request) => {
    const watch = transcriptWatch(request);
    // Detaching follow alone can issue an anchor watch without asking for more rows.
    return (
      watch?.session === session &&
      (watch.target.kind === "before" || (watch.target.kind === "anchor" && !!watch.coverage))
    );
  };
  const held = deferred();
  const release = deferred();
  await page.route(new URL("/api/events/*/transcript", host.origin).href, async (route) => {
    if (isOlderWatch(route.request())) {
      held.resolve();
      await release.promise;
    }
    await route.continue();
  });

  const point = await port.evaluate((node) => {
    const { top, bottom } = node.getBoundingClientRect();
    for (const paragraph of node.querySelectorAll("p")) {
      if (!paragraph.textContent?.startsWith("Selection paragraph ")) continue;
      const box = paragraph.getBoundingClientRect();
      const y = box.top + box.height / 2;
      if (y < top + (bottom - top) / 3 || y > bottom - (bottom - top) / 3) continue;
      const x = box.left + 48;
      if (paragraph.contains(document.elementFromPoint(x, y))) return { x, y, top };
    }
    return null;
  });
  assert.ok(point && point.top > 24, "expected selectable text and room above the scrollport");
  const { x, y, top } = point;
  await page.mouse.move(x, y);
  await page.mouse.down();
  try {
    await page.mouse.move(x + 64, y, { steps: 4 });
    await page.waitForFunction(() => !!document.getSelection()?.toString());
    const anchor = await page.evaluateHandle(() => {
      const selection = document.getSelection()!;
      return { node: selection.anchorNode!, offset: selection.anchorOffset };
    });
    const selectedFromAnchor = () =>
      anchor.evaluate(({ node, offset }) => {
        const selection = document.getSelection();
        return (
          node.isConnected &&
          selection?.anchorNode === node &&
          selection.anchorOffset === offset &&
          !selection.isCollapsed
        );
      });
    const request = page.waitForRequest(isOlderWatch, { timeout: 6_000 }).catch(() => null);
    await page.mouse.move(x, top - 24, { steps: 16 });
    const older = await request;
    if (!older) {
      const scrollTop = await port.evaluate((node) => node.scrollTop);
      assert.fail(
        `No adjacent history watch during native selection drag (scrollTop=${scrollTop}, selection retained=${await selectedFromAnchor()})`,
      );
    }
    await held.promise;
    assert.ok(
      await selectedFromAnchor(),
      "the paging request must leave the native selection intact",
    );

    // Stop autoscrolling, without releasing the button, to isolate layout movement from input.
    await page.mouse.move(x, top + 24);
    await afterPaint(page);
    const end = await recordTranscriptFrames(page);
    release.resolve();
    const watch = transcriptWatch(older)!;
    assert.equal(watch.version, 4);
    await page.waitForFunction(
      ({ port, oldest }) =>
        [...(document.querySelector(port)?.querySelectorAll("p") ?? [])].some((row) => {
          const number = /Selection paragraph (\d+):/.exec(row.textContent ?? "")?.[1];
          return (
            number !== undefined &&
            +number < oldest &&
            row.checkVisibility({ checkVisibilityCSS: true })
          );
        }),
      { port: transcriptPort, oldest },
    );
    await afterPaint(page);
    assert.ok(
      await selectedFromAnchor(),
      "new rows must preserve the original native selection anchor",
    );
    const frames = await end();
    const reading = frames[0]?.rows[0];
    assert.ok(reading, "expected a visible reading anchor before history arrives");
    for (const frame of frames) {
      const row = frame.rows.find(({ block }) => block === reading.block);
      assert.ok(
        row && Math.abs(row.top - reading.top) <= 2,
        "loading older rows moved the reading anchor",
      );
    }

    // Continue the same drag until newly fetched text enters the port, then move the
    // endpoint back onto that text to extend the browser's native range.
    await page.mouse.move(x, top - 24);
    const insideY = top + 100;
    await page.waitForFunction(
      ({ x, insideY, oldest }) => {
        const hit = document.elementFromPoint(x, insideY)?.closest("p");
        const number = /Selection paragraph (\d+):/.exec(hit?.textContent ?? "")?.[1];
        return number !== undefined && +number < oldest - 1;
      },
      { x, insideY, oldest },
    );
    await page.mouse.move(x, insideY);
    await page.waitForFunction(
      (oldest) =>
        [
          ...(document.getSelection()?.toString() ?? "").matchAll(/Selection paragraph (\d+):/g),
        ].some(([, number]) => Number(number) < oldest),
      oldest,
    );
    assert.ok(await selectedFromAnchor(), "the extended range must keep its original anchor");
  } finally {
    release.resolve();
    await page.mouse.up();
  }
});

async function verifyIndependentAnchors(
  host: Awaited<ReturnType<typeof startTranscriptHost>>,
  session: string,
  first: Page,
  second: Page,
  opening: string,
) {
  const head = first.locator(transcriptPort).getByText(opening, { exact: true });
  const firstEntry = await head.evaluate(
    (node) => node.closest<HTMLElement>("[data-transcript-row]")?.dataset.transcriptRow,
  );
  assert.ok(firstEntry);
  const port = second.getByRole("region", { name: "Conversation" });
  // Wait for real scroll room, then detach by wheel rather than setting browser state.
  await second.waitForFunction(
    (selector) => (document.querySelector(selector)?.scrollTop ?? 0) > 80,
    transcriptPort,
  );
  await port.hover();
  await second.mouse.wheel(0, -300);
  await afterPaint(second);
  await jump(second).waitFor();
  const visibleEntry = await port.evaluate((node) => {
    const bounds = node.getBoundingClientRect();
    return [...node.querySelectorAll<HTMLElement>("[data-transcript-row]")].find((row) => {
      const rect = row.getBoundingClientRect();
      return rect.bottom > bounds.top && rect.top < bounds.bottom;
    })?.dataset.transcriptRow;
  });
  assert.ok(visibleEntry);
  assert.notEqual(visibleEntry, firstEntry, "the second client reads a different entry");

  const [stopHead, stopArchive] = await Promise.all([
    recordTranscriptFrames(first, { recordMissing: true }),
    recordTranscriptFrames(second, { recordMissing: true }),
  ]);
  const execution = await host.run(session, "Append while both clients are detached", {
    text: "Committed beyond both readers",
  });
  await waitForRun(host.client, session, execution);
  const {
    state: { positionVersion },
  } = await readTranscript(host.origin, session, AbortSignal.timeout(10_000));
  await Promise.all(
    [first, second].map(async (page) => {
      try {
        await page.waitForFunction(
          ({ selector, version }) =>
            document.querySelector(selector)?.getAttribute("data-transcript-position-version") ===
            version,
          { selector: transcriptPort, version: String(positionVersion) },
        );
      } catch (cause) {
        const alerts = await page.getByRole("alert").allTextContents();
        const current = await page
          .locator(transcriptPort)
          .getAttribute("data-transcript-position-version");
        throw new Error(
          `Expected position version ${positionVersion}, got ${current}. ${alerts.join(" ")}`,
          { cause },
        );
      }
      await afterPaint(page);
      assert.equal(await jump(page).isVisible(), true);
    }),
  );
  const [headFrames, archiveFrames] = await Promise.all([stopHead(), stopArchive()]);
  assert.ok(headFrames[0]?.rows.some(({ text }) => text.includes(opening)));
  const archive = archiveFrames[0];
  assert.ok(archive?.viewport);
  const viewportHeight = archive.viewport.bottom - archive.viewport.top;
  assert.ok(
    archive.rows.some(
      ({ text, top, height }) =>
        /Archive paragraph \d+:/.test(text) && top + height > viewportHeight + 10,
    ),
    "the archived content must extend below the viewport before the append",
  );
  assertStableRows(headFrames, positionVersion);
  assertStableRows(archiveFrames, positionVersion);
}

void test(
  "Transcript paints the resolved subagent title on the first visible row",
  options,
  firstPaintedTitle(),
);

function firstPaintedTitle() {
  return async (t: TestContext) => {
    const host = await startTranscriptHost(t);
    const parent = await host.create();
    const callId = "child-title";
    const final = "Delegation completed in the fixture";
    host.model.enqueue({
      text: "",
      toolCall: {
        id: callId,
        name: "subagent",
        arguments: {
          bucket: "small",
          includeUserInput: false,
          task: "Produce the fixture report.",
        },
      },
    });
    host.model.enqueue({ text: final });
    host.child.enqueue(
      { text: "The child report is ready." },
      (request) => request.tools?.some((tool) => tool.function?.name === "write") === true,
    );
    await waitForRun(host.client, parent, await host.run(parent, "Delegate a child report"));
    const signal = AbortSignal.timeout(10_000);
    const transcript = await readTranscript(host.origin, parent, signal);
    const tool = transcript.rows.find(({ entry }) => entry.tool?.callId === callId)?.entry.tool;
    assert.ok(tool);
    const child = await host.client.getSubagentForCall(parent, tool.requestId, callId, signal);
    assert.ok(
      child?.title && !child.titlePending && !/^subagent$/i.test(child.title),
      "fixture must have a resolved descriptive title",
    );

    const neighbor = await host.create();
    await waitForRun(
      host.client,
      neighbor,
      await host.run(neighbor, "Open another chat", { text: "Neighbor ready" }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ reducedMotion: "reduce" }),
      neighbor,
    );
    await visibleTranscriptText(page, "Neighbor ready");
    const end = await recordTranscriptFrames(page);
    const [watch] = await Promise.all([
      waitForWatch(page, parent, "tail"),
      tab(page, parent).click(),
    ]);
    assert.equal(watch.version, 4);
    await visibleTranscriptText(page, final);
    await page.locator('[data-work-trigger][aria-expanded="false"]').click();
    await visibleTranscriptText(page, child.title);
    const rows = (await end()).flatMap((frame) => frame.rows);
    const titled = rows.find((row) => row.titles.includes(child.title!));
    assert.ok(titled);
    assert.ok(
      rows.find((row) => row.block === titled.block)?.titles.includes(child.title),
      "resolved title must be present on first row paint",
    );
    assert.ok(
      !rows.flatMap((row) => row.titles).some((title) => /^subagent(?:\s|$)/i.test(title)),
      "no generic subagent placeholder was painted",
    );
  };
}

void test("retained return waits for current control facts", options, async (t) => {
  const host = await startTranscriptHost(t);
  const target = await host.create();
  const other = await host.create();
  await waitForRun(
    host.client,
    target,
    await host.run(target, "Target prompt", { text: "Target answer" }),
  );
  await waitForRun(
    host.client,
    other,
    await host.run(other, "Other prompt", { text: "Other answer" }),
  );

  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ reducedMotion: "reduce" }),
    target,
    installHeldTranscriptSnapshot,
  );
  await visibleTranscriptText(page, "Target answer");
  await tab(page, other).click();
  await visibleTranscriptText(page, "Other answer");
  await page.evaluate(() => window.transcriptSnapshotGate.arm("tail"));
  try {
    await tab(page, target).click();
    await waitForHeldSnapshot(page);
    await visibleTranscriptText(page, "Target answer");
    assert.equal(await tab(page, target).getAttribute("aria-selected"), "true");
    const composer = page.getByRole("textbox", { name: "Message" });
    await composer.fill("Keep this draft while reconciling");
    const send = page.getByRole("button", { name: "Send", exact: true });
    assert.equal(await send.isDisabled(), true);
    await page.evaluate(() => window.transcriptSnapshotGate.release());
    await page.waitForFunction(() => {
      const button = document.querySelector('button[aria-label="Send"]');
      return button && !button.matches(':disabled, [aria-disabled="true"]');
    });
    assert.equal(await composer.inputValue(), "Keep this draft while reconciling");
  } finally {
    await page.evaluate(() => window.transcriptSnapshotGate.release());
  }
});

void test(
  "Work disclosure leaves native scrolling usable after a held seek",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    const opening = "Opening before the work disclosure";
    const latest = "Reply after the work disclosure";
    const history = Array.from(
      { length: 170 },
      (_, i) => `Earlier paragraph ${i}: ${"synthetic history ".repeat(14)}`,
    ).join("\n\n");
    await waitForRun(host.client, session, await host.run(session, opening, { text: history }));
    for (let i = 0; i < 7; i++)
      host.model.enqueue({
        text: "",
        toolCall: { id: `held-seek-${i}`, name: "read", arguments: { path: "missing-fixture" } },
      });
    await waitForRun(
      host.client,
      session,
      await host.run(session, "Work prompt", { text: latest }),
    );

    const browser = await chromium.launch();
    t.after(() => browser.close());
    for (const pending of ["none", "Jump to latest"] as const) {
      await t.test(pending, async () => {
        const context = await browser.newContext({
          viewport: { width: 1000, height: 650 },
          reducedMotion: "reduce",
        });
        try {
          const page = await host.browserPage(context, session, installHeldTranscriptSnapshot);
          await visibleTranscriptText(page, latest);
          const port = page.getByRole("region", { name: "Conversation" });
          const work = port.locator("[data-work-trigger]").first();
          await work.waitFor();
          if (pending === "Jump to latest") {
            await port.evaluate((node) => (node.scrollTop -= 48));
            await jump(page).waitFor();
          }
          let held: TranscriptWatch | undefined;
          if (pending !== "none") {
            const kind = "tail";
            await page.evaluate<void, typeof kind>(
              (target) => window.transcriptSnapshotGate.arm(target),
              kind,
            );
            [held] = await Promise.all([waitForWatch(page, session, kind), jump(page).click()]);
            await waitForHeldSnapshot(page);
          }

          await work.click();
          await port.locator('[data-transcript-kind="tool"]').first().waitFor();
          assert.equal(await work.getAttribute("aria-expanded"), "true");
          await afterPaint(page);
          await openOlderHistory(page, opening);

          if (held) {
            const parts = await page.evaluate(() => {
              window.transcriptSnapshotGate.release();
              return window.transcriptSnapshotGate.parts;
            });
            await waitForParsedSnapshot(page, held.requestId, parts);
            await afterPaint(page);
            await visibleTranscriptText(page, opening);
          }
          await jump(page).click();
          await visibleTranscriptText(page, latest);
          await jump(page).waitFor({ state: "hidden" });
        } finally {
          await context.close();
        }
      });
    }
  },
);

void test("Jump to latest during handoff navigates the displayed chat", options, async (t) => {
  const host = await startTranscriptHost(t);
  const displayed = await host.create();
  const destination = await host.create();
  const opening = "Displayed chat opening";
  const latest = "Displayed paragraph 179";
  const destinationText = "Held destination reply";
  const history = Array.from(
    { length: 180 },
    (_, i) => `Displayed paragraph ${i}: ${"synthetic history ".repeat(12)}`,
  ).join("\n\n");
  await waitForRun(host.client, displayed, await host.run(displayed, opening, { text: history }));
  await waitForRun(
    host.client,
    destination,
    await host.run(destination, "Destination chat", { text: destinationText }),
  );

  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
    displayed,
    installHeldTranscriptSnapshot,
  );
  await visibleTranscriptText(page, latest);
  await openOlderHistory(page, opening);
  await page.evaluate(() => window.transcriptSnapshotGate.arm("tail"));
  const [held] = await Promise.all([
    waitForWatch(page, destination, "tail"),
    tab(page, destination).click(),
  ]);
  await waitForHeldSnapshot(page);
  assert.equal(await tab(page, displayed).getAttribute("aria-selected"), "true");
  const displayedWatches: TranscriptTarget[] = [];
  page.on("request", (request) => {
    const watch = transcriptWatch(request);
    if (watch?.session === displayed) displayedWatches.push(watch.target);
  });
  try {
    await jump(page).click();
    await visibleTranscriptText(page, latest);
    await jump(page).waitFor({ state: "hidden" });
  } finally {
    const parts = await page.evaluate(() => {
      window.transcriptSnapshotGate.release();
      return window.transcriptSnapshotGate.parts;
    });
    await waitForParsedSnapshot(page, held.requestId, parts);
  }
  await afterPaint(page);
  assert.equal(await tab(page, displayed).getAttribute("aria-selected"), "true");
  assert.equal(await tab(page, destination).getAttribute("aria-selected"), "false");
  await visibleTranscriptText(page, latest);
  assert.deepEqual(displayedWatches, [{ kind: "tail" }]);
});

void test(
  "switch superseded by Send keeps the displayed chat and follows its tail",
  options,
  async (t) => {
    const host = await startTranscriptHost(t);
    const displayed = await host.create();
    const target = await host.create();
    const old = "Displayed chat opening";
    const targetText = "Superseded target answer";
    const history = Array.from(
      { length: 180 },
      (_, i) => `Displayed paragraph ${i}: ${"synthetic history ".repeat(12)}`,
    ).join("\n\n");
    await waitForRun(host.client, displayed, await host.run(displayed, old, { text: history }));
    await waitForRun(
      host.client,
      target,
      await host.run(target, "Target chat", { text: targetText }),
    );

    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
      displayed,
      installHeldTranscriptSnapshot,
    );
    await visibleTranscriptText(page, "Displayed paragraph 179");
    try {
      await openOlderHistory(page, old);
    } catch (cause) {
      const marks = await page.evaluate(() =>
        performance
          .getEntriesByType("mark")
          .filter(({ name }) => name.startsWith("urd:transcript:"))
          .map((entry) => ({ name: entry.name, detail: (entry as PerformanceMark).detail })),
      );
      throw new Error(`Detached reading setup failed: ${JSON.stringify(marks)}`, { cause });
    }
    const submitHeld = deferred();
    const releaseSubmit = deferred();
    const watches: { version?: number; command?: number; requestId?: string; session?: string }[] =
      [];
    const submissions: string[] = [];
    page.on("request", (request) => {
      if (request.method() !== "POST") return;
      const path = new URL(request.url()).pathname;
      if (watchPath.test(path)) watches.push(request.postDataJSON());
      if (path.endsWith("/message-submissions")) submissions.push(path);
    });
    await page.route(
      `**/api/sessions/${displayed}/message-submissions`,
      async (route) => {
        submitHeld.resolve();
        await releaseSubmit.promise;
        await route.continue();
      },
      { times: 1 },
    );
    await page.evaluate(() => {
      document.addEventListener(
        "click",
        (event) => {
          const button =
            event.target instanceof Element
              ? event.target.closest<HTMLButtonElement>('button[aria-label="Send"]')
              : null;
          if (!button) return;
          requestAnimationFrame(() => {
            document.documentElement.dataset.switchSendAck =
              button.form?.querySelector("[data-transcript-send-ack]")?.textContent?.trim() ?? "";
          });
        },
        { capture: true },
      );
    });
    const localInput = "Send belongs to the displayed chat";
    const localReply = "Displayed chat follows after supersession";
    host.model.enqueue({ text: localReply });
    const composer = page.getByRole("textbox", { name: "Message" });
    await composer.fill(localInput);
    await page.evaluate(() => window.transcriptSnapshotGate.arm("tail"));
    try {
      await tab(page, target).click();
      await waitForHeldSnapshot(page);
      const held = watches.find((watch) => watch.session === target);
      assert.equal(held?.version, 4);
      assert.ok(held?.requestId);
      assert.equal(await composer.inputValue(), localInput);
      await visibleTranscriptText(page, old);
      assert.equal(await tab(page, displayed).getAttribute("aria-selected"), "true");
      assert.equal(await tab(page, target).getAttribute("aria-selected"), "false");
      const tailWatch = page.waitForRequest((request) => {
        if (request.method() !== "POST" || !watchPath.test(new URL(request.url()).pathname))
          return false;
        const body = request.postDataJSON();
        return body?.session === displayed && body?.target?.kind === "tail";
      });
      const sending = sendFromComposer(page, displayed, localInput);
      try {
        await Promise.race([
          submitHeld.promise,
          sending.then(() => assert.fail("Send bypassed the hold")),
        ]);
        await page.waitForFunction(
          () => document.documentElement.dataset.switchSendAck !== undefined,
        );
        assert.equal(await page.locator("html").getAttribute("data-switch-send-ack"), "Sending…");
        await tailWatch;
      } finally {
        releaseSubmit.resolve();
      }
      const run = await sending;
      await visibleTranscriptText(page, localInput);
      await visibleTranscriptText(page, localReply);
      await jump(page).waitFor({ state: "hidden" });
      await waitForRun(host.client, displayed, run);
      assert.deepEqual(submissions, [`/api/sessions/${displayed}/message-submissions`]);
      // The actual destination snapshot is delivered after the new view, not cancelled en route.
      const stopRecording = await recordTranscriptFrames(page);
      const parts = await page.evaluate(() => {
        window.transcriptSnapshotGate.release();
        return window.transcriptSnapshotGate.parts;
      });
      await waitForParsedSnapshot(page, held.requestId, parts);
      await afterPaint(page);
      assert.ok(
        !(await stopRecording()).some(({ rows }) =>
          rows.some((row) => row.text.includes(targetText)),
        ),
      );
      assert.equal(await tab(page, displayed).getAttribute("aria-selected"), "true");
      assert.equal(await tab(page, target).getAttribute("aria-selected"), "false");
      await visibleTranscriptText(page, localReply);
      assert.equal(
        await page.locator(transcriptPort).getByText(targetText, { exact: true }).count(),
        0,
      );
      const commands = watches
        .filter((watch) => watch.version === 4)
        .map((watch) => watch.command!);
      assert.ok(commands.length >= 2);
      assert.ok(
        commands.every(
          (command, i) => Number.isSafeInteger(command) && command > (commands[i - 1] ?? 0),
        ),
      );
    } finally {
      releaseSubmit.resolve();
    }
  },
);
