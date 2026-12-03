import assert from "node:assert/strict";
import { writeFile } from "node:fs/promises";
import { join } from "node:path";
import test from "node:test";
import { chromium, type Page } from "playwright";
import type { UserMessageReceipt } from "../../sessions/inputs/UserMessageSubmission.ts";
import { installHeldTranscriptSnapshot } from "./HeldTranscriptSnapshot.ts";
import {
  assertStableAnchor,
  projectedPort,
  recordTranscriptFrames,
  visibleTranscriptText,
} from "./ProjectedTranscriptFrames.ts";
import { startProjectedTranscriptHost, waitForRun } from "./ProjectedTranscriptHost.ts";

// Run explicitly with a Release Server containing the built production UI.
const options = { skip: process.env.URD_PROJECTED_BROWSER_TESTS !== "1", timeout: 120_000 };
const tab = (page: Page, id: string) => page.locator(`#tab-${id}`);
const jump = (page: Page) => page.getByRole("button", { name: "Jump to latest" });

async function openOlderHistory(page: Page, marker: string) {
  await page.getByRole("region", { name: "Conversation" }).press("Home");
  await visibleTranscriptText(page, marker);
  await jump(page).waitFor();
}

async function waitForHeldSnapshot(page: Page) {
  await page.waitForFunction(() => {
    const gate = window.projectedSnapshotGate;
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
  "projected workspaces recover the latest view without moving a detached reader",
  options,
  async (t) => {
    const host = await startProjectedTranscriptHost(t);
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
      if (path.includes("/markdown/")) legacyReads.push(path);
    });
    const endCold = await recordTranscriptFrames(page);
    const [watch] = await Promise.all([
      page.waitForRequest(
        (request) =>
          request.method() === "POST" &&
          /\/api\/events\/[^/]+\/transcript$/.test(new URL(request.url()).pathname) &&
          request.postDataJSON()?.session === id,
      ),
      tab(page, id).click(),
    ]);
    const height = watch.postDataJSON()?.viewportHeight;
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
    assert.deepEqual(legacyReads, [], "projected open must not fetch legacy Markdown bodies");
    assert.equal(
      await page.locator(projectedPort).getByText(rootMarker, { exact: true }).count(),
      0,
    );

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
    await page.evaluate(() => window.projectedSnapshotGate.arm("anchor"));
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
    await page.evaluate(() => window.projectedSnapshotGate.release());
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
    await page.evaluate(() => window.projectedSnapshotGate.arm("tail"));
    await jump(page).click();
    await waitForHeldSnapshot(page);
    await visibleTranscriptText(page, rootMarker);
    assert.equal(
      await jump(page).isVisible(),
      true,
      "Jump remains visible until a tail is verified",
    );
    const newReply = "The second client moved the latest message";
    host.model.enqueue({ text: newReply });
    const newerRun = await sendFromComposer(observer, id, "Advance beyond the held Jump result");
    await visibleTranscriptText(observer, newReply);
    await waitForRun(host.client, id, newerRun);
    const endJump = await recordTranscriptFrames(page);
    const heldVersion = await page.evaluate(() => {
      const gate = window.projectedSnapshotGate;
      gate.release();
      return gate.positionVersion;
    });
    assert.equal(typeof heldVersion, "number", "held tail has a real durable source version");
    await visibleTranscriptText(page, newReply);
    await jump(page).waitFor({ state: "hidden" });
    const jumpFrames = await endJump();
    assert.ok(
      jumpFrames.at(-1)?.positionVersion,
      "production view exposes its applied position version",
    );
    const reverted = jumpFrames
      .slice(1)
      .some(
        ({ positionVersion, rows }, index) =>
          positionVersion === String(heldVersion) &&
          jumpFrames[index]?.positionVersion !== positionVersion &&
          rows.some((row) => row.text.includes(streamEnd)),
      );
    assert.equal(
      reverted,
      false,
      `the superseded tail never becomes the visible Jump destination\n${(await page.evaluate(() => window.projectedSnapshotGate.trace)).join("\n")}`,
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
          const notice = form?.querySelector("[data-projected-send-ack]");
          document.documentElement.dataset.sendAckNextFrame = notice?.textContent?.trim() ?? "";
        });
      }
      document.addEventListener("click", recordNextFrame, true);
    });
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
    } finally {
      releaseSubmit.resolve();
    }
    const localRun = await sending;
    await visibleTranscriptText(page, localInput);
    await visibleTranscriptText(page, localReply);
    await visibleTranscriptText(observer, localReply);
    await jump(page).waitFor({ state: "hidden" });
    assert.equal(
      await page.locator(projectedPort).getByText(localInput, { exact: true }).count(),
      1,
    );
    await waitForRun(host.client, id, localRun);

    await page.setViewportSize({ width: 920, height: 700 });
    const resizeReply = "Following survives a programmatic viewport resize";
    host.model.enqueue({ text: resizeReply });
    await sendFromComposer(observer, id, "Send after another client's layout changes");
    await visibleTranscriptText(page, resizeReply);
    await jump(page).waitFor({ state: "hidden" });
    assert.deepEqual(pageErrors, []);
  },
);

void test(
  "a settled projected subagent row shows the resolved title on its first visible frame",
  options,
  async (t) => {
    const host = await startProjectedTranscriptHost(t);
    const parent = await host.create();
    const callId = "projected-child-title";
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
    const history = await host.client.getHistory(
      parent,
      { mode: "latest", expectedHistoryRevision: 0 },
      signal,
    );
    const tool = history.entries.find((entry) => entry.tool?.callId === callId)?.tool;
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
    await tab(page, parent).click();
    await visibleTranscriptText(page, final);
    await visibleTranscriptText(page, child.title);
    const rows = (await end()).flatMap((frame) => frame.rows);
    const titled = rows.find((row) => row.titles.includes(child.title!));
    assert.ok(titled);
    assert.ok(
      rows.find((row) => row.id === titled.id)?.titles.includes(child.title),
      "resolved title must be present on first row paint",
    );
    assert.ok(
      !rows.flatMap((row) => row.titles).some((title) => /^subagent(?:\s|$)/i.test(title)),
      "no generic subagent placeholder was painted",
    );
  },
);

void test(
  "projected first reveal waits for exact native Markdown attributes",
  options,
  async (t) => {
    const host = await startProjectedTranscriptHost(t);
    const previous = await host.create();
    const target = await host.create();
    const href = `https://example.test/${"x".repeat(3100)}`;
    const title = `Exact title ${"é".repeat(3100)}`;
    const language = `fixture-${"l".repeat(3100)}`;
    await waitForRun(
      host.client,
      previous,
      await host.run(previous, "Previous chat", { text: "Previous coherent view" }),
    );
    await waitForRun(
      host.client,
      target,
      await host.run(target, "Read exact metadata", {
        text: `[Exact link](${href} "${title}")\n\n\`\`\`${language}\nexact fence\n\`\`\``,
      }),
    );

    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ reducedMotion: "reduce" }),
      previous,
    );
    await visibleTranscriptText(page, "Previous coherent view");
    const composer = page.getByRole("textbox", { name: "Message" });
    await composer.fill("Previous draft");
    const supportPath = /\/api\/events\/[^/]+\/transcript\/[^/]+\/support\/[^/]+$/u;
    const gate = deferred();
    await page.route(supportPath, async (route) => {
      await gate.promise;
      await route.continue();
    });
    const link = page.locator(projectedPort).getByRole("link", { name: "Exact link" });
    try {
      await Promise.all([page.waitForRequest(supportPath), tab(page, target).click()]);
      await visibleTranscriptText(page, "Previous coherent view");
      assert.equal(await tab(page, previous).getAttribute("aria-selected"), "true");
      assert.equal(await composer.inputValue(), "Previous draft");
      assert.equal(await link.count(), 0);
      assert.equal(await page.locator("[data-projected-staging] a[href]").count(), 0);
    } finally {
      gate.resolve();
    }
    await link.waitFor();
    assert.equal(await link.getAttribute("href"), href);
    assert.equal(await link.getAttribute("title"), title);
    assert.equal(
      await page.locator(`${projectedPort} code`).getAttribute("data-language"),
      language,
    );
    assert.equal(await tab(page, target).getAttribute("aria-selected"), "true");
  },
);

void test("projected work disclosure expands and collapses in place", options, async (t) => {
  const host = await startProjectedTranscriptHost(t);
  const session = await host.create();
  const hidden = "Inspecting a synthetic fixture";
  const answer = "The fixture check completed";
  const path = "fold-fixture.txt";
  await writeFile(join(host.directory, path), "synthetic fixture\n");
  host.model.enqueue({
    text: hidden,
    toolCall: { id: "read-fold-fixture", name: "read", arguments: { path } },
  });
  host.model.enqueue({ text: answer });
  await waitForRun(host.client, session, await host.run(session, "Inspect one synthetic file"));
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await host.browserPage(
    await browser.newContext({ reducedMotion: "reduce" }),
    session,
  );
  await visibleTranscriptText(page, answer);
  const work = page
    .locator(projectedPort)
    .getByRole("button", { name: /worked for|finished work/i });
  const commentary = page.locator(projectedPort).getByText(hidden, { exact: true });
  await work.waitFor();
  const markerTop = await work.evaluate((button) => button.getBoundingClientRect().top);
  assert.equal(await work.getAttribute("aria-expanded"), "false");
  assert.equal(await commentary.count(), 0);
  await work.click();
  await visibleTranscriptText(page, hidden);
  assert.equal(await work.getAttribute("aria-expanded"), "true");
  assert.ok(await work.evaluate((button) => button === document.activeElement));
  assert.ok(
    Math.abs((await work.evaluate((button) => button.getBoundingClientRect().top)) - markerTop) <=
      1,
  );
  await work.press("Enter");
  await commentary.waitFor({ state: "detached" });
  assert.equal(await work.getAttribute("aria-expanded"), "false");
  assert.ok(await work.evaluate((button) => button === document.activeElement));
});

void test(
  "simple switch superseded by Send keeps the displayed chat and follows its tail",
  options,
  async (t) => {
    const host = await startProjectedTranscriptHost(t);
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
      "simple",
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
    const watchPath = /\/api\/events\/[^/]+\/transcript$/;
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
              button.form?.querySelector("[data-projected-send-ack]")?.textContent?.trim() ?? "";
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
    await page.evaluate(() => window.projectedSnapshotGate.arm("tail"));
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
        window.projectedSnapshotGate.release();
        return window.projectedSnapshotGate.parts;
      });
      await page.waitForFunction(
        ({ requestId, parts }) =>
          performance.getEntriesByName("urd:transcript:frame-parsed").filter((entry) => {
            const detail = (entry as PerformanceMark).detail;
            return detail.requestId === requestId && detail.name === "transcriptSnapshot";
          }).length === parts,
        { requestId: held.requestId, parts },
      );
      await page.evaluate(
        () =>
          new Promise<void>((done) =>
            requestAnimationFrame(() => requestAnimationFrame(() => done())),
          ),
      );
      assert.ok(
        !(await stopRecording()).some(({ rows }) =>
          rows.some((row) => row.text.includes(targetText)),
        ),
      );
      assert.equal(await tab(page, displayed).getAttribute("aria-selected"), "true");
      assert.equal(await tab(page, target).getAttribute("aria-selected"), "false");
      await visibleTranscriptText(page, localReply);
      assert.equal(
        await page.locator(projectedPort).getByText(targetText, { exact: true }).count(),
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
