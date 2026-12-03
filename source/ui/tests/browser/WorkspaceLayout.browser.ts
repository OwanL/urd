import assert from "node:assert/strict";
import test from "node:test";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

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
