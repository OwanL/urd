import assert from "node:assert/strict";
import test from "node:test";
import { decodeWorkspace } from "../../workspace/WorkspaceState.ts";
import { deferred } from "../support/Deferred.ts";
import { chatId, startMembershipHost } from "./WorkspaceMembershipHost.ts";

void test(
  "workspace handoffs, membership and live questions preserve the reading view",
  { timeout: 40_000 },
  async (t) => {
    const [first, second, question, added] = [1, 2, 3, 4].map(chatId) as [
      string,
      string,
      string,
      string,
    ];
    const host = await startMembershipHost(t, [first, second, question]);
    const { page, url, view } = await host.view(first);
    await page.goto(url, { timeout: 20_000 });
    const firstPane = page.locator(`#chat-view[aria-labelledby="tab-${first}"]`);
    const secondPane = page.locator(`#chat-view[aria-labelledby="tab-${second}"]`);
    const newChat = page.locator('#chat-view[aria-label="New chat"]');
    const transcript = /\/api\/events\/[^/]+\/transcript$/;
    await firstPane.waitFor();

    let gate = deferred<void>();
    let started = deferred<void>();
    let completed = deferred<void>();
    let cancelled = false;
    await page.route(transcript, async (route) => {
      if ((route.request().postDataJSON() as { session?: string }).session === second) {
        started.resolve();
        await gate.promise;
      }
      try {
        await route.continue();
      } catch (error) {
        // Navigating away can abort the held request before it resumes.
        if (!cancelled) throw error;
      } finally {
        completed.resolve();
      }
    });
    try {
      await page.locator(`#tab-${second}`).click();
      await started.promise;
      assert.equal(await firstPane.isVisible(), true, "the old pane stays visible during handoff");
      await page.getByRole("button", { name: "New chat" }).click();
      await newChat.waitFor();
      cancelled = true;
      gate.resolve();
      await completed.promise;
      await newChat.waitFor();
      assert.equal(await secondPane.count(), 0, "a cancelled handoff cannot replace New chat");
      const bounds = await newChat.evaluate((element) => ({
        chat: element.getBoundingClientRect().bottom,
        workspace: element.closest(".workspace")!.getBoundingClientRect().bottom,
      }));
      assert.ok(Math.abs(bounds.chat - bounds.workspace) <= 1);

      gate = deferred<void>();
      started = deferred<void>();
      completed = deferred<void>();
      cancelled = false;
      await page.locator(`#tab-${second}`).click();
      await started.promise;
      const candidate = page.locator(`.transcript-chat-candidate[data-chat-session="${second}"]`);
      await candidate.waitFor({ state: "attached" });
      const geometry = await candidate.evaluate((element) => ({
        width: element.getBoundingClientRect().width,
        height: element.getBoundingClientRect().height,
        visibility: getComputedStyle(element).visibility,
        inert: element.hasAttribute("inert"),
      }));
      assert.ok(geometry.width > 0 && geometry.height > 0);
      assert.equal(geometry.visibility, "hidden");
      assert.equal(geometry.inert, true);
      gate.resolve();
      await secondPane.waitFor();
    } finally {
      gate.resolve();
    }

    const composer = page.getByRole("textbox", { name: "Message" });
    await composer.fill("Keep this draft");
    host.status(question, "waiting", true);
    await page.locator(`#tab-${question} .tab-question-marker`).waitFor();
    assert.deepEqual(
      await page
        .locator(".chat-tabs [role=tab]")
        .evaluateAll((tabs) => tabs.map((tab) => tab.id.slice(4))),
      [question, first, second],
    );
    host.sessions.add(added);
    host.emit(view, ["sessions-changed"]);
    await page.locator(`#tab-${added}`).waitFor();
    assert.equal(await composer.inputValue(), "Keep this draft");
    assert.equal(await composer.evaluate((element) => element.matches(":focus")), true);
    await secondPane.waitFor();
  },
);

void test("reload identifies the damaged draft and keeps the selected chat editable", async (t) => {
  const first = chatId(1);
  const second = chatId(2);
  const host = await startMembershipHost(t, [first, second]);
  const { page, url } = await host.view(second);
  await page.goto(url);
  const composer = page.getByRole("textbox", { name: "Message" });
  await page.locator(`#tab-${first}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
  await composer.fill("Saved snapshot");
  await page.locator(`#tab-${second}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
  await composer.fill("Keep these edits");
  await page.evaluate((id) => sessionStorage.setItem(`urd.workspace.v1.draft.${id}`, "{"), first);
  await page.reload();

  const notice = page.getByRole("alert").filter({ hasText: /saved snapshot.*Chat 1/ });
  await notice.waitFor();
  await page.locator(`#chat-view[aria-labelledby="tab-${second}"]`).waitFor();
  assert.equal(await composer.inputValue(), "Keep these edits");
  await composer.fill("Still editable");
  await notice.getByRole("button", { name: "Dismiss" }).click();
  await notice.waitFor({ state: "hidden" });
  await page.locator(`#tab-${first}`).click();
  await page.locator(`#chat-view[aria-labelledby="tab-${first}"]`).waitFor();
  assert.equal(await composer.inputValue(), "Saved snapshot");
});

void test("generated titles render before persistence and fold intervening typing into page exit", async (t) => {
  const id = chatId(2);
  const host = await startMembershipHost(t, [id]);
  const { page, url } = await host.view(id);
  await page.clock.install({ time: new Date(0) });
  await page.goto(url);
  const composer = page.getByRole("textbox", { name: "Message" });
  await page.locator(`#chat-view[aria-labelledby="tab-${id}"]`).waitFor();
  const saved = async () => {
    const raw = await page.evaluate(() => sessionStorage.getItem("urd.workspace.v1"));
    const { title, draft } = decodeWorkspace(raw!).chats[id]!;
    return { title, draft };
  };
  await page.waitForFunction((id) => {
    const raw = sessionStorage.getItem("urd.workspace.v1");
    return raw && JSON.parse(raw).chats[id]?.title === "Chat 2";
  }, id);
  await page.clock.pauseAt(new Date(60_000));
  host.retitle(id, "Generated title");
  await page.locator(`#tab-${id}`).getByText("Generated title").waitFor({ state: "attached" });
  await composer.evaluate((input: HTMLTextAreaElement) => {
    input.value = "Typed after the title";
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
  assert.equal((await saved()).title, "Chat 2");
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent("pagehide")));
  assert.deepEqual(await saved(), { title: "Generated title", draft: "Typed after the title" });
});
