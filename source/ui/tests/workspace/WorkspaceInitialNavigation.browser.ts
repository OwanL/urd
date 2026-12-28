import assert from "node:assert/strict";
import test from "node:test";
import { editDraft, newChat } from "../../src/chat/ChatState.ts";
import { encodeWorkspace, emptyWorkspace } from "../../src/workspace/WorkspaceState.ts";
import { deferred } from "../support/Deferred.ts";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

void test(
  "an initial direct chat link does not show New chat while membership loads",
  { timeout: 15_000 },
  async (t) => {
    const id = chatId(1);
    const host = await startMembershipHost(t, [id]);
    const { page, url, view } = await host.view(id);
    const workspace = emptyWorkspace();
    workspace.tabs = [id];
    workspace.chats[id] = editDraft(newChat(null), "Restored draft");
    await page.addInitScript(({ value }) => sessionStorage.setItem("urd.workspace.v1", value), {
      value: encodeWorkspace(workspace),
    });

    const list = host.holdNextList(view);
    await page.goto(url);
    await list.started;

    const newChatPane = page.locator('#chat-view[aria-label="New chat"]');
    assert.equal(await newChatPane.count(), 0);

    list.release();
    const chatPane = page.locator(`#chat-view[data-chat-session="${id}"]`);
    await chatPane.waitFor();
    assert.equal(await newChatPane.count(), 0);
    assert.equal(
      await chatPane.getByRole("textbox", { name: "Message" }).inputValue(),
      "Restored draft",
    );
  },
);

void test("a saved chat opens its real composer before history without flashing placeholder tabs", async (t) => {
  const id = chatId(1);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  const registration = deferred<void>();
  const history = deferred<void>();
  await page.route(/\/api\/events\/[^/]+$/, async (route) => {
    await registration.promise;
    await route.continue();
  });
  await page.route("**/api/events/*/transcript", async (route) => {
    await history.promise;
    await route.continue();
  });
  const registering = page.waitForRequest(/\/api\/events\/[^/]+$/);
  const loading = page.waitForRequest("**/api/events/*/transcript");
  await page.goto(url);
  const chat = page.locator(`#chat-view[data-chat-session="${id}"]`);
  const field = chat.getByRole("textbox", { name: "Message" });
  try {
    await registering;
    await field.waitFor();
    // Even a slow registration must not reveal the provisional “New chat” titles.
    await page.locator(".chat-tab-bar").evaluate((bar) => {
      for (const animation of bar.getAnimations()) animation.finish();
    });
    assert.equal(await page.locator('#chat-view[aria-label="New chat"]').count(), 0);
    assert.equal(await page.getByRole("tab", { name: "New chat" }).count(), 0);
    registration.resolve();
    await loading;
    await page.getByRole("tab", { name: "Chat 1" }).waitFor();
    assert.ok(await field.isVisible());
    assert.equal(await chat.locator("[data-transcript]").count(), 0);
    const placeholder = chat.getByRole("status", { name: "Loading history" });
    assert.ok(await placeholder.isVisible());
    await field.fill("Start typing now");
    assert.ok(await chat.locator(".composer-action").isDisabled());
    const before = await field.boundingBox();
    history.resolve();
    await chat.locator("[data-transcript]").waitFor();
    assert.equal(await placeholder.count(), 0);
    assert.equal(
      await chat
        .locator(".transcript-presentation")
        .evaluate((node) => getComputedStyle(node).transitionDuration),
      "0s",
      "the loaded transcript must not fade into view",
    );
    assert.equal(await field.inputValue(), "Start typing now");
    assert.ok(await field.evaluate((node) => node === document.activeElement));
    assert.deepEqual(await field.boundingBox(), before);
  } finally {
    registration.resolve();
    history.resolve();
  }
});

void test(
  "unknown links fall back to New chat and a genuine New chat stays visible while loading",
  { timeout: 15_000 },
  async (t) => {
    const host = await startMembershipHost(t, [chatId(1)]);
    const { page, url, view } = await host.view(chatId(2));
    const list = host.holdNextList(view);
    await page.goto(url);
    await list.started;

    const newChatPane = page.locator('#chat-view[aria-label="New chat"]');
    assert.equal(await newChatPane.count(), 0);
    list.release();
    await newChatPane.waitFor();

    const fresh = await host.view(chatId(1));
    const freshUrl = new URL(fresh.url);
    freshUrl.hash = "";
    const freshList = host.holdNextList(fresh.view);
    await fresh.page.goto(freshUrl.href);
    await freshList.started;
    assert.equal(await fresh.page.locator('#chat-view[aria-label="New chat"]').count(), 1);
    freshList.release();
  },
);

void test(
  "a failed initial membership read keeps the New chat fallback and its error",
  { timeout: 15_000 },
  async (t) => {
    const id = chatId(1);
    const host = await startMembershipHost(t, [id]);
    const { page, url } = await host.view(id);
    await page.route("**/api/sessions", (route) =>
      route.fulfill({ status: 503, body: "Temporary failure" }),
    );
    await page.goto(url);

    const newChatPane = page.locator('#chat-view[aria-label="New chat"]');
    await newChatPane.waitFor();
    await page.getByText(/Could not load chats:/).waitFor();
    assert.equal(await newChatPane.count(), 1);
  },
);

void test(
  "a failed snoozed-chat read keeps the New chat fallback available",
  { timeout: 15_000 },
  async (t) => {
    const host = await startMembershipHost(t, [chatId(1)]);
    const { page, url, view } = await host.view(chatId(1));
    await page.route("**/api/sessions/snoozed", (route) =>
      route.fulfill({ status: 503, body: "Temporary failure" }),
    );
    await page.goto(url);

    const newChatPane = page.locator('#chat-view[aria-label="New chat"]');
    await newChatPane.waitFor();
    await page.getByRole("button", { name: "Retry loading snoozed chats" }).waitFor({
      state: "attached",
    });
    assert.equal(await newChatPane.count(), 1);
    assert.equal(view.listReads, 0);
  },
);
