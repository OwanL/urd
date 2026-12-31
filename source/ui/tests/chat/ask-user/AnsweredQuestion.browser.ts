import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../../support/ChromiumFixture.ts";
import { startTranscriptHost } from "../transcript/TranscriptHost.ts";

const chromium = chromiumFixture();

void test("the chosen answer stays on the question row after the buttons disappear", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const page = await host.browserPage(await chromium.newContext(t), id);
  const answer = "Approve and chart the top five";
  await host.run(id, "Review these labels.", {
    text: "",
    toolCall: {
      id: "approval",
      name: "ask_user",
      arguments: { question: "Use these labels?", choices: [answer, "Revise"] },
    },
  });
  const next = host.model.enqueueHeld({ text: "Continuing." });
  t.after(() => next.release());
  const row = page.locator('.transcript-surface:not([inert]) [data-tool-call-id="approval"]');
  await row.getByText("Question", { exact: true }).waitFor();
  const option = page.getByRole("button", { name: answer, exact: true });
  await option.click();
  await option.waitFor({ state: "hidden" });
  await row.getByText("You chose", { exact: true }).waitFor();
  assert.equal(await row.locator(".tool-row-detail").innerText(), answer);
  await page.reload();
  await row.getByText(answer, { exact: true }).waitFor();
  await row.getByRole("button").click();
  const card = page.getByRole("dialog", { name: "Tool call details" });
  await card.getByText("Use these labels?", { exact: true }).waitFor();
  assert.equal(await card.locator(".tool-inspection-output").innerText(), answer);
});
