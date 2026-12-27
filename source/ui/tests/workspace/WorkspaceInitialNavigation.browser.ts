import assert from "node:assert/strict";
import test from "node:test";
import { editDraft, newChat } from "../../src/chat/ChatState.ts";
import { encodeWorkspace, emptyWorkspace } from "../../src/workspace/WorkspaceState.ts";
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
