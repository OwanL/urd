import assert from "node:assert/strict";
import test from "node:test";
import {
  firstSendFixture,
  holdAcceptanceReceipt,
  holdTranscriptWatch,
} from "./FirstSendFixture.ts";
import { waitForRun } from "./TranscriptHost.ts";

void test(
  "first Send keeps a truthful busy action through transcript handoff",
  { timeout: 60_000 },
  async (t) => {
    const prompt = "First send handoff unique prompt";
    const answer = "W4 synthetic first response " + "streaming ".repeat(100);
    const { host, page } = await firstSendFixture(t, prompt, {
      text: answer,
      delayMs: 40,
      chunkSize: 5,
    });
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
    await page.waitForTimeout(150);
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
    await waitForRun(host.client, session, execution);
    await page.getByText("W4 synthetic first response", { exact: false }).waitFor();
    await page.waitForFunction(() =>
      Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).some(
        (button) =>
          button.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) &&
          button.dataset.state === "idle",
      ),
    );
    assert.deepEqual(
      heldSource,
      { state: "starting", label: "Starting…" },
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
