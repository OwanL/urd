import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../../support/ChromiumFixture.ts";
import { startTranscriptHost, waitForRun } from "../transcript/TranscriptHost.ts";

const chromium = chromiumFixture();

void test("browser links target a live tab without submitting an answer or opening a fallback", async (t) => {
  const host = await startTranscriptHost(t);
  const session = await host.create();
  const target = "01234567-89ab-4cde-8100-0123456789ab";
  const link = `(urd:browser/${target})`;
  const pages = [
    { id: session, title: "Active", ownerId: session, active: true, url: "https://example.org" },
    { id: target, title: "Board", ownerId: session, active: false, url: "https://example.com" },
  ];
  await waitForRun(
    host.client,
    session,
    await host.run(session, `[User input]${link}`, {
      text: `[Try the prototype]${link}\n\nSee the [board]${link}.\n\n[Invalid](urd:browser/not-a-page)`,
    }),
  );
  const page = await host.browserPage(await chromium.newContext(t), session, async (page) => {
    await page.route(`**/api/sessions/${session}/browser`, (route) =>
      route.fulfill({ json: { pages } }),
    );
    await page.routeWebSocket("**/browser-view/**", () => {});
  });
  const button = (name: string) => page.getByRole("button", { name, exact: true });
  const viewer = page.getByRole("region", { name: "Browser window" });
  await button("Try the prototype").press("Enter");
  await viewer.getByRole("tab", { name: "Board", selected: true }).waitFor();
  assert.equal(await button("User input").count(), 0);
  assert.equal(await button("Invalid").count(), 0);
  assert.equal(await button("Question").count(), 0);
  await button("Minimize viewer").click();

  await host.run(session, "Sign in", {
    text: "",
    toolCall: {
      id: "ask",
      name: "ask_user",
      arguments: {
        question: "Can you sign in?",
        context: `[Open browser]${link}`,
        choices: ["Done", `[Answer]${link}`],
      },
    },
  });
  const question = page.getByRole("region", { name: "Pending questions" });
  await button("Open browser").click();
  await viewer.getByRole("tab", { name: "Board", selected: true }).waitFor();
  assert.equal(await button("Question").count(), 0);
  await button("Minimize viewer").click();
  await viewer.waitFor({ state: "hidden" });
  await question.waitFor();
  assert.equal(await question.locator("button button").count(), 0);
  assert.equal(await question.evaluate((node) => node === document.activeElement), true);

  await page.route(`**/api/sessions/${session}/browser`, (route) => route.abort(), { times: 1 });
  await button("board").click();
  await page.getByText("Couldn’t check this tab. Try again.").waitFor();
  assert.equal(await viewer.count(), 0);

  pages.pop();
  await button("board").click();
  await page.getByText("This tab is no longer open.").waitFor();
  assert.equal(await viewer.count(), 0);
  await button("Done").click();
  await question.waitFor({ state: "hidden" });
  await button("Join browser").click();
  await viewer.getByText("Active", { exact: true }).waitFor();
});
