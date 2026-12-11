import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { deferred } from "../support/Deferred.ts";
import { startTranscriptHost } from "./TranscriptHost.ts";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

void test("connection feedback does not move the workspace during startup", async (t) => {
  const host = await startTranscriptHost(t);
  const browser = await chromium.launch();
  t.after(() => browser.close());
  for (const width of [1280, 390]) {
    const page = await browser.newPage({ viewport: { width, height: 800 } });
    const setup = deferred<void>();
    const connection = deferred<void>();
    await page.route(new URL("/api/setup", host.origin).href, async (route) => {
      await setup.promise;
      await route.continue();
    });
    await page.route(new URL("/api/events", host.origin).href, async (route) => {
      await connection.promise;
      await route.continue();
    });
    try {
      await page.goto(host.origin.href, { waitUntil: "domcontentloaded" });
      const stack = page.locator(".transcript-chat-stack");
      await stack.waitFor();
      const before = await stack.boundingBox();
      assert.ok(before);
      const status = page.getByRole("status").filter({ hasText: "Connecting to" });
      setup.resolve();
      await status.waitFor();
      const connecting = await stack.boundingBox();
      assert.deepEqual(connecting, before, `connecting reflowed the workspace at ${width}px`);
      const notice = await status.boundingBox();
      assert.ok(notice && notice.x >= 0 && notice.x + notice.width <= width);

      connection.resolve();
      await page.locator(".connection-feedback").waitFor({ state: "hidden" });
      assert.deepEqual(await stack.boundingBox(), before, `connected reflowed at ${width}px`);
    } finally {
      setup.resolve();
      connection.resolve();
      await page.close();
    }
  }
});

void test("losing the connection does not resize the open conversation", async (t) => {
  const first = chatId(1);
  const host = await startMembershipHost(t, [first]);
  const { page, url, view } = await host.view(first);
  await page.goto(url);
  const conversation = page.getByRole("region", { name: "Conversation" });
  await conversation.waitFor();
  const before = await conversation.boundingBox();
  assert.ok(before);

  host.disconnect(view);
  await page.getByRole("status").filter({ hasText: "Reconnecting…" }).waitFor();
  assert.deepEqual(await conversation.boundingBox(), before);
});

void test(
  "New chat fills the workspace and chat handoffs retain the visible pane",
  { timeout: 20_000 },
  async (t) => {
    const first = chatId(1);
    const second = chatId(2);
    const host = await startMembershipHost(t, [first, second]);
    const { page, url } = await host.view(first);
    await page.goto(url);
    const firstPane = page.locator(`#chat-view[aria-labelledby="tab-${first}"]`);
    await firstPane.waitFor();

    await page.getByRole("button", { name: "New chat" }).click();
    const newChat = page.locator('#chat-view[aria-label="New chat"]');
    await newChat.waitFor();
    const bounds = await newChat.evaluate((element) => ({
      chatBottom: element.getBoundingClientRect().bottom,
      workspaceBottom: element.closest(".workspace")!.getBoundingClientRect().bottom,
    }));
    assert.ok(
      Math.abs(bounds.chatBottom - bounds.workspaceBottom) <= 1,
      `New chat ends at ${bounds.chatBottom}, workspace ends at ${bounds.workspaceBottom}`,
    );

    await page.locator(`#tab-${first}`).click();
    await firstPane.waitFor();
    let release!: () => void;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const transcriptUrl = /\/api\/events\/[^/]+\/transcript$/;
    await page.route(transcriptUrl, async (route) => {
      const body = route.request().postDataJSON() as { session?: string };
      if (body.session === second) await held;
      await route.continue();
    });
    try {
      const requested = page.waitForRequest(
        (request) =>
          transcriptUrl.test(request.url()) &&
          (request.postDataJSON() as { session?: string }).session === second,
      );
      await page.locator(`#tab-${second}`).click();
      await requested;
      assert.equal(
        await firstPane.isVisible(),
        true,
        "the existing pane stays visible while the next transcript loads",
      );
      release();
      await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
    } finally {
      release();
    }
  },
);

void test(
  "a transcript staged from New chat has usable geometry",
  { timeout: 20_000 },
  async (t) => {
    const first = chatId(1);
    const second = chatId(2);
    const host = await startMembershipHost(t, [first, second]);
    const { page, url } = await host.view(first);
    await page.goto(url);
    await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
    await page.getByRole("button", { name: "New chat" }).click();
    await page.locator('#chat-view[aria-label="New chat"]').waitFor();

    let release!: () => void;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    const transcriptUrl = /\/api\/events\/[^/]+\/transcript$/;
    await page.route(transcriptUrl, async (route) => {
      const body = route.request().postDataJSON() as { session?: string };
      if (body.session === second) await held;
      await route.continue();
    });
    try {
      const requested = page.waitForRequest(
        (request) =>
          transcriptUrl.test(request.url()) &&
          (request.postDataJSON() as { session?: string }).session === second,
      );
      await page.locator(`#tab-${second}`).click();
      await requested;
      const candidate = page.locator(`.transcript-chat-candidate[data-chat-session="${second}"]`);
      await candidate.waitFor({ state: "attached" });
      const geometry = await candidate.evaluate((element) => ({
        width: element.getBoundingClientRect().width,
        height: element.getBoundingClientRect().height,
        visibility: getComputedStyle(element).visibility,
        inert: element.hasAttribute("inert"),
      }));
      assert.ok(geometry.width > 0 && geometry.height > 0, "the staged pane must be measurable");
      assert.equal(geometry.visibility, "hidden");
      assert.equal(geometry.inert, true);
      release();
      await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
    } finally {
      release();
    }
  },
);
