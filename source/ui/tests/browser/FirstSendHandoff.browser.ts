import assert from "node:assert/strict";
import test from "node:test";
import { join } from "node:path";
import {
  firstSendFixture,
  holdAcceptanceReceipt,
  holdTranscriptWatch,
} from "./FirstSendFixture.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";
import { waitForRun } from "./TranscriptHost.ts";

for (const scenario of [
  {
    name: "desktop open",
    viewport: { width: 1280, height: 900 },
    disclosure: "open",
    prompt: "First send geometry\nA second line for the handoff.",
  },
  {
    name: "compact closed",
    viewport: { width: 390, height: 844 },
    disclosure: "closed",
    prompt: `First send geometry ${"long text ".repeat(35)}end of full prompt`,
  },
  {
    name: "desktop reopened",
    viewport: { width: 1280, height: 900 },
    disclosure: "reopened",
    prompt: "First send **bold** disclosure",
    displayed: "First send bold disclosure",
  },
] as const) {
  void test(
    `first send handoff retains prompt geometry and ${scenario.disclosure} disclosure (${scenario.name})`,
    { timeout: 60_000 },
    async (t) => {
      const { host, page } = await firstSendFixture(
        t,
        scenario.prompt,
        { text: "Synthetic response", delayMs: 40 },
        { viewport: scenario.viewport },
      );
      // Unconsumed replies must not match requests from a later case.
      let active = true;
      t.after(() => {
        active = false;
      });
      const preparation = host.auxiliary.enqueueHeld(
        { text: '{"keptIds":[]}' },
        (request) => active && JSON.stringify(request.messages).includes("keptIds"),
      );
      t.after(preparation.release);
      // Title generation runs independently of prompt admission; hold it so preparation
      // cannot auto-collapse while the transcript anchor changes.
      const title = host.auxiliary.enqueueHeld(
        { text: "Synthetic title" },
        (request) =>
          active &&
          JSON.stringify(request.messages).includes(
            "Name this session from its first user message",
          ),
      );
      t.after(title.release);
      for (let i = 0; i < 3; i++)
        host.auxiliary.enqueue(
          { text: '{"keptIds":[]}' },
          (request) => active && JSON.stringify(request.messages).includes("keptIds"),
        );
      await page.getByRole("button", { name: "Send", exact: true }).click();
      await Promise.all([preparation.requested, title.requested]);
      const toggle = page.locator(".response-status-toggle");
      await toggle.waitFor();
      assert.equal(await toggle.getAttribute("aria-expanded"), "true");
      if (scenario.disclosure !== "open") {
        await toggle.click();
        if (scenario.disclosure === "reopened") await toggle.click();
      }
      await page.mouse.move(0, 0);
      if (scenario.disclosure !== "closed")
        assert.ok(
          await page.locator(".response-status-row:visible").count(),
          "preparation steps remain visible",
        );
      await page.locator(".response-status-disclosure").evaluate(async (element) => {
        await Promise.all(element.getAnimations().map((animation) => animation.finished));
      });
      const pending = page.locator(".transcript-tail .message-user").first();
      await pending.locator(".transcript-markdown").waitFor();
      const before = await pending.boundingBox();
      if (process.env.URD_HANDOFF_ARTIFACTS)
        await page.screenshot({
          path: join(
            process.env.URD_HANDOFF_ARTIFACTS,
            `${scenario.name.replaceAll(" ", "-")}-pending.png`,
          ),
        });
      assert.ok(before);
      const beforeText = await pending.innerText();
      const legacy = await page.locator(".chat-pending-input-preview").count();
      const preparing = await page.getByText("Preparing…", { exact: true }).count();
      preparation.release();
      const durable = page
        .locator(".transcript-block .message-user")
        .filter({ hasText: "displayed" in scenario ? scenario.displayed : scenario.prompt });
      await durable.waitFor();
      await durable.locator(".transcript-markdown").waitFor();
      await page.locator(".response-status-disclosure").evaluate(async (element) => {
        await Promise.all(element.getAnimations().map((animation) => animation.finished));
      });
      const after = await durable.boundingBox();
      if (process.env.URD_HANDOFF_ARTIFACTS)
        await page.screenshot({
          path: join(
            process.env.URD_HANDOFF_ARTIFACTS,
            `${scenario.name.replaceAll(" ", "-")}-durable.png`,
          ),
        });
      assert.ok(after);
      assert.equal(legacy, 0, "claimed input must not render as a separate preview");
      assert.equal(
        beforeText.replaceAll(/\s+/g, " ").trim(),
        ("displayed" in scenario ? scenario.displayed : scenario.prompt)
          .replaceAll(/\s+/g, " ")
          .trim(),
        "the complete input is visible during preparation",
      );
      for (const dimension of ["x", "y", "width", "height"] as const)
        assert.ok(
          Math.abs(before[dimension] - after[dimension]) <= 1,
          `${dimension} shifted from ${before[dimension]} to ${after[dimension]}`,
        );
      assert.match(await toggle.innerText(), /In progress/);
      assert.equal(
        await toggle.getAttribute("aria-expanded"),
        scenario.disclosure === "closed" ? "false" : "true",
      );
      assert.equal(preparing, 0, "claimed input must not have a separate Preparing state");
      title.release();
      await toggle.getByText("Complete", { exact: true }).waitFor();
      assert.equal(
        await toggle.getAttribute("aria-expanded"),
        "false",
        "settled preparation collapses",
      );
    },
  );
}

void test(
  "first Send keeps a truthful busy action through transcript handoff",
  { timeout: 60_000 },
  async (t) => {
    const prompt = "First send handoff unique prompt";
    const answer = "W4 synthetic first response " + "streaming ".repeat(8);
    const { host, page, heldReply } = await firstSendFixture(
      t,
      prompt,
      {
        text: answer,
        delayMs: 40,
        chunkSize: 5,
      },
      { holdReply: true },
    );
    assert.ok(heldReply);
    const acceptance = await holdAcceptanceReceipt(t, page);
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const { sessionId: session, executionId: execution } = await acceptance.receipt;
    const action = page.locator(".composer-action");
    assert.equal(
      await action.getAttribute("data-state"),
      "starting",
      "source remains busy while acceptance is held",
    );
    await page.evaluate(() => {
      const state = {
        frames: [] as {
          state: string | null;
          label: string | null;
          disabled: string | null;
          visible: boolean;
        }[],
        handle: 0,
      };
      (window as unknown as { actionFrames: typeof state }).actionFrames = state;
      const sample = () => {
        const button = Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).find(
          (element) => element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }),
        );
        state.frames.push({
          state: button?.getAttribute("data-state") ?? null,
          label: button?.getAttribute("aria-label") ?? null,
          disabled: button?.getAttribute("aria-disabled") ?? null,
          visible: !!button?.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }),
        });
        state.handle = requestAnimationFrame(sample);
      };
      sample();
    });
    const watch = await holdTranscriptWatch(t, page, session);
    acceptance.release();
    await watch.requested;
    assert.equal(await page.getByText(/(?:input|request) accepted/i).count(), 0);
    const heldSource = await page.evaluate(() => {
      const button = Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).find(
        (element) => element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }),
      );
      return {
        state: button?.getAttribute("data-state") ?? null,
        label: button?.getAttribute("aria-label") ?? null,
      };
    });
    watch.release();
    await page.getByRole("button", { name: "Stop", exact: true }).waitFor();
    assert.equal(
      await page.getByRole("button", { name: "Stop", exact: true }).getAttribute("aria-disabled"),
      "false",
      "running pane exposes a real Stop",
    );
    await heldReply.requested;
    await page.waitForFunction(() => {
      const state = (
        window as unknown as {
          actionFrames: { frames: { label: string | null; disabled: string | null }[] };
        }
      ).actionFrames;
      return (
        state.frames.length > 2 &&
        state.frames.some((frame) => frame.label === "Stop" && frame.disabled === "false")
      );
    });
    const frames = await page.evaluate(() => {
      const state = (
        window as unknown as {
          actionFrames: {
            frames: {
              state: string | null;
              label: string | null;
              disabled: string | null;
              visible: boolean;
            }[];
            handle: number;
          };
        }
      ).actionFrames;
      cancelAnimationFrame(state.handle);
      return state.frames;
    });
    assert.ok(
      host.model.calls.some(({ request }) => JSON.stringify(request.messages).includes(prompt)),
      "first-turn reply was consumed by the intended request",
    );
    heldReply.release();
    await waitForRun(host.client, session, execution);
    await visibleTranscriptText(page, answer.trimEnd());
    await page.waitForFunction(() =>
      Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).some(
        (button) =>
          button.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) &&
          button.dataset.state === "idle",
      ),
    );
    assert.deepEqual(
      heldSource,
      { state: "starting", label: "Stop" },
      "source stays busy while destination transcript is held",
    );
    assert.ok(frames.length > 2);
    assert.ok(frames.some((frame) => frame.label === "Stop" && frame.disabled === "false"));
    const invalid = frames.filter((frame) => !frame.visible || frame.state === "idle");
    assert.deepEqual(
      invalid,
      [],
      `action disappeared or went idle in ${invalid.length} handoff frames`,
    );
  },
);

void test(
  "first Send keeps a failed promoted destination reachable and retryable",
  { timeout: 60_000 },
  async (t) => {
    const prompt = "First send survives transcript failure";
    const { host, existing, page } = await firstSendFixture(t, prompt, {
      text: "Recovered first send response",
    });
    const acceptance = await holdAcceptanceReceipt(t, page);
    let session = "";
    let failures = 0;
    await page.route("**/api/events/*/transcript", async (route) => {
      const watch = route.request().postDataJSON() as { session: string };
      if (watch.session === session && failures === 0) {
        failures++;
        await route.fulfill({ status: 503, body: "Unavailable" });
      } else await route.continue();
    });
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const receipt = await acceptance.receipt;
    session = receipt.sessionId;
    const execution = receipt.executionId;
    assert.ok(session);
    assert.ok(execution);
    acceptance.release();
    const error = page
      .getByRole("alert")
      .filter({ has: page.getByRole("button", { name: "Retry", exact: true }) });
    await error.waitFor();
    assert.equal(failures, 1);
    const target = page.locator(`#tab-${session}`);
    assert.equal(await target.getAttribute("aria-busy"), "false");
    assert.match((await target.getAttribute("aria-label"))!, /Could not open/);
    await error.getByRole("button", { name: "Retry", exact: true }).click();
    await page.waitForFunction(
      (id) => document.getElementById(`tab-${id}`)?.getAttribute("aria-selected") === "true",
      session,
    );
    await page.getByText(prompt, { exact: true }).first().waitFor();
    await waitForRun(host.client, session, execution);
    await page.getByText("Recovered first send response", { exact: false }).waitFor();
    await page.locator(`#tab-${existing}`).click();
    await page.locator(`#tab-${existing}[aria-selected=true]`).waitFor();
    await target.click();
    await page.locator(`#tab-${session}[aria-selected=true]`).waitFor();
    await page.getByText(prompt, { exact: true }).first().waitFor();
  },
);
