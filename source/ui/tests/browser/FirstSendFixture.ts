import assert from "node:assert/strict";
import type { TestContext } from "node:test";
import type { Page } from "playwright";
import { emptyWorkspace, encodeWorkspace } from "../../workspace/WorkspaceState.ts";
import type { FixtureReply, ModelRequest } from "../support/LocalModelServer.ts";
import type { TranscriptWatch } from "../../sessions/transcript/TranscriptProtocol.ts";
import { chromiumFixture } from "../support/ChromiumFixture.ts";
import { transcriptHostFixture } from "./TranscriptHost.ts";

const getHost = transcriptHostFixture();
const chromium = chromiumFixture();

export async function firstSendFixture(
  t: Pick<TestContext, "after">,
  prompt: string,
  reply: FixtureReply,
  options: {
    viewport?: { width: number; height: number };
    holdReply?: boolean;
  } = {},
) {
  const host = await getHost();
  const existing = await host.create();
  const context = await chromium.newContext(t, options.viewport && { viewport: options.viewport });
  const workspace = emptyWorkspace();
  workspace.lastSelection = host.llmSelection;
  const page = await host.browserPage(context, existing, async (page) => {
    await page.addInitScript(
      (json) => sessionStorage.setItem("urd.workspace.v1", json),
      encodeWorkspace(workspace),
    );
  });
  // Match the actual user turn, not preparation/title calls, which may precede it.
  const matches = (request: ModelRequest) =>
    request.tools?.some((tool) => tool.function?.name === "write") === true &&
    JSON.stringify(request.messages).includes(prompt);
  const heldReply = options.holdReply ? host.model.enqueueHeld(reply, matches) : undefined;
  if (heldReply) t.after(heldReply.release);
  else host.model.enqueue(reply, matches);
  await page.getByRole("button", { name: "New chat", exact: true }).click();
  await page.getByRole("textbox", { name: "Message" }).fill(prompt);
  return { host, existing, page, heldReply };
}

// Delay the watch, not a frame on its SSE stream; a missing frame would trigger recovery.
export async function holdTranscriptWatch(
  t: Pick<TestContext, "after">,
  page: Page,
  session: string,
) {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => (release = resolve));
  t.after(release);
  await page.route("**/api/events/*/transcript", async (route) => {
    if ((route.request().postDataJSON() as TranscriptWatch).session === session) await gate;
    await route.continue();
  });
  const requested = page.waitForRequest(
    (request) =>
      /\/api\/events\/[^/]+\/transcript$/.test(request.url()) &&
      (request.postDataJSON() as TranscriptWatch).session === session,
  );
  return { requested, release };
}

export async function holdAcceptanceReceipt(t: Pick<TestContext, "after">, page: Page) {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  t.after(release);
  let accepted!: (receipt: { sessionId: string; executionId: string; acceptance: string }) => void;
  const receipt = new Promise<{ sessionId: string; executionId: string; acceptance: string }>(
    (resolve) => {
      accepted = resolve;
    },
  );
  await page.route("**/api/sessions/*/message-submissions", async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as {
      sessionId: string;
      executionId: string;
      acceptance: string;
    };
    assert.equal(body.acceptance, "accepted");
    accepted(body);
    await gate;
    await route.fulfill({ response });
  });
  return { receipt, release };
}
