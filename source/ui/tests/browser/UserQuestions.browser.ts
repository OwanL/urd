import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import type { TranscriptMarkdown } from "../../sessions/transcript/TranscriptProtocol.ts";

let server: ViteDevServer;
let browser: Browser;
const short: UserQuestion = {
  id: "short",
  askingSessionId: "fixture",
  question: "Short question?",
  context: null,
  answers: ["Yes", "No"],
  sourceTitle: null,
  background: false,
};
function formatted(bold: string, code: string): TranscriptMarkdown[] {
  const source = { start: 0, end: 100 };
  return [
    {
      id: "fixture",
      representationVersion: 9,
      identity: { entryId: "fixture", messageId: "fixture", entryOrder: 0 },
      order: 0,
      kind: "markdown",
      source,
      contentStamp: "fixture",
      geometry: { textUtf8Bytes: 100, lineBreaks: 0 },
      contexts: [
        { kind: "paragraph", sourceStart: 0 },
        { kind: "strong", sourceStart: 0, parent: 1, textStart: 0 },
        { kind: "inlineCode", sourceStart: 0, parent: 1, textStart: 1 },
      ],
      text: [
        { context: 2, kind: "text", text: bold, source },
        { context: 3, kind: "text", text: code, source },
      ],
      values: [],
    },
  ];
}

const long: UserQuestion = {
  ...short,
  id: "long",
  question: "Long question?",
  context: "A longer question with additional context. ".repeat(12),
};

before(async () => {
  server = await createServer({
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { hmr: false, port: 0 },
    appType: "custom",
  });
  server.middlewares.use((request, response, next) => {
    if (request.url !== "/questions-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><meta name="viewport" content="width=device-width,initial-scale=1"><script type="module" src="/tests/browser/UserQuestionsFixture.tsx"></script>',
    );
  });
  await server.listen();
  browser = await chromium.launch({
    ignoreDefaultArgs: ["--hide-scrollbars"],
    args: ["--disable-features=OverlayScrollbar,FluentOverlayScrollbar"],
  });
});

after(async () => {
  await browser?.close();
  await server?.close();
});

async function openFixture(page: Page) {
  await page.goto(`${server.resolvedUrls!.local[0]}questions-test`);
  page.setDefaultTimeout(5_000);
  await page.getByRole("region", { name: "Conversation" }).waitFor();
}

async function show(
  page: Page,
  questions: UserQuestion[],
  view: "tall" | "short" | "earlier" = "tall",
) {
  await page.evaluate(
    ({ questions, view }) => {
      (
        window as unknown as {
          showQuestions: (questions: UserQuestion[], view: "tall" | "short" | "earlier") => void;
        }
      ).showQuestions(questions, view);
    },
    { questions, view },
  );
}

void test("renders Markdown in the pending question", async (t) => {
  const page = await browser.newPage();
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [
    { ...short, question: "Use **bold** and `code`?", questionMarkdown: formatted("bold", "code") },
  ]);
  const question = page.locator(".user-question-text");
  await question.waitFor();
  assert.deepEqual(
    await question.evaluate((element) => ({
      bold: element.querySelector("strong")?.textContent,
      code: element.querySelector("code")?.textContent,
    })),
    { bold: "bold", code: "code" },
  );
});

void test("renders Markdown in the pending question context", async (t) => {
  const page = await browser.newPage();
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [
    {
      ...short,
      context: "Review **details** and `config`.",
      contextMarkdown: formatted("details", "config"),
    },
  ]);
  const context = page.locator(".user-question-context");
  await context.waitFor();
  assert.deepEqual(
    await context.evaluate((element) => ({
      bold: element.querySelector("strong")?.textContent,
      code: element.querySelector("code")?.textContent,
    })),
    { bold: "details", code: "config" },
  );
});

void test("answered question inspection renders Markdown while raw input remains verbatim", async (t) => {
  const page = await browser.newPage();
  t.after(() => page.close());
  await openFixture(page);
  const input = JSON.stringify({
    question: "**bold** `code`",
    context: "**details** `config`",
    choices: ["**yes** `now`"],
  });
  await page.evaluate(
    ({ input, question, context, choice }) => {
      (
        window as unknown as { showQuestionInspection: (transcript: unknown) => void }
      ).showQuestionInspection({
        input,
        output: "**yes** `now`",
        truncated: false,
        projectionFinal: true,
        inputTokens: null,
        outputTokens: null,
        askUserMarkdown: { question, context, choices: [choice] },
      });
    },
    {
      input,
      question: formatted("bold", "code"),
      context: formatted("details", "config"),
      choice: formatted("yes", "now"),
    },
  );
  assert.equal(await page.locator(".tool-artifact-question strong").textContent(), "bold");
  assert.equal(await page.locator(".tool-artifact-context code").textContent(), "config");
  assert.equal(await page.locator(".tool-artifact-choice strong").textContent(), "yes");
  await page.getByRole("button", { name: "Raw" }).click();
  assert.ok((await page.locator(".tool-inspection").textContent())?.includes("**bold**"));
});

void test("choice Markdown remains noninteractive and submits its original value", async (t) => {
  const page = await browser.newPage();
  t.after(() => page.close());
  await openFixture(page);
  const choice = "**bold** [link](https://example.com)";
  const block = formatted("bold", "link")[0]!;
  const linked: TranscriptMarkdown = {
    ...block,
    contexts: [
      block.contexts[0]!,
      block.contexts[1]!,
      { kind: "link", sourceStart: 0, parent: 1, textStart: 1 },
    ],
    values: [
      { context: 3, kind: "destination", text: "https://example.com", source: block.source },
    ],
  };
  await show(page, [{ ...short, answers: [choice], answersMarkdown: [[linked]] }]);
  const button = page.getByRole("button", { name: /bold.*link/ });
  await button.waitFor();
  assert.equal(await button.locator("strong").textContent(), "bold");
  assert.equal(await button.locator("a, button, [tabindex]").count(), 0);
  await button.click();
  await page.waitForFunction(
    () => (window as unknown as { lastAnswer?: string }).lastAnswer !== undefined,
  );
  assert.equal(
    await page.evaluate(() => (window as unknown as { lastAnswer: string }).lastAnswer),
    choice,
  );
});

void test("answering the last question returns focus to the composer without stealing later focus", async (t) => {
  const page = await browser.newPage();
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [short]);
  await page.getByRole("button", { name: "Yes" }).click();
  await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
  assert.ok(
    await page
      .getByRole("textbox", { name: "Message" })
      .evaluate((element) => element === document.activeElement),
  );

  await show(page, [short]);
  await page.getByRole("button", { name: "Yes" }).waitFor();
  await page.evaluate(() => (window as unknown as { holdAnswer: () => void }).holdAnswer());
  await page.getByRole("button", { name: "Yes" }).click();
  await page.getByRole("button", { name: "Other control" }).focus();
  await page.evaluate(() => (window as unknown as { releaseAnswer: () => void }).releaseAnswer());
  await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
  assert.ok(
    await page
      .getByRole("button", { name: "Other control" })
      .evaluate((element) => element === document.activeElement),
  );

  await show(page, [short]);
  await page.getByRole("button", { name: "Yes" }).waitFor();
  await page.evaluate(() => (window as unknown as { holdAnswer: () => void }).holdAnswer());
  await page.getByRole("button", { name: "Yes" }).click();
  await page.evaluate(() => (document.activeElement as HTMLElement).blur());
  await page.evaluate(() => (window as unknown as { releaseAnswer: () => void }).releaseAnswer());
  await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
  assert.ok(await page.evaluate(() => document.activeElement === document.body));
});

void test("a pending question arriving while detached preserves the composer and reading anchor", async (t) => {
  const page = await browser.newPage({
    viewport: { width: 760, height: 600 },
    reducedMotion: "reduce",
  });
  t.after(() => page.close());
  await openFixture(page);
  const port = page.getByRole("region", { name: "Conversation" });
  await port.hover();
  await page.mouse.wheel(0, -200);
  const jump = page.getByRole("button", { name: "Jump to latest", exact: true });
  await jump.waitFor();
  const measure = () =>
    page.evaluate(() => ({
      anchor: document.querySelector('[data-transcript-block="row-15"]')!.getBoundingClientRect()
        .top,
      composer: document.querySelector("#composer")!.getBoundingClientRect().top,
    }));
  const before = await measure();
  await show(page, [short]);
  await jump.locator(".jump-question-badge").waitFor();
  const after = await measure();
  assert.ok(Math.abs(after.anchor - before.anchor) < 1, "new question moved the reading anchor");
  assert.ok(Math.abs(after.composer - before.composer) < 1, "new question moved the composer");
});

void test("Jump to latest reveals pending questions and clears their badge when settled", async (t) => {
  const page = await browser.newPage({
    viewport: { width: 760, height: 600 },
    reducedMotion: "reduce",
  });
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [short]);
  const pending = page.getByRole("region", { name: "Pending questions" });
  await pending.waitFor();

  const port = page.getByRole("region", { name: "Conversation" });
  await port.hover();
  await page.mouse.wheel(0, -200);
  const jump = page.getByRole("button", { name: "Jump to latest", exact: true });
  await jump.waitFor();
  const badge = jump.locator(".jump-question-badge");
  await badge.waitFor();
  await jump.hover();
  const tooltip = page.getByRole("tooltip");
  await tooltip.waitFor();
  assert.ok((await tooltip.textContent())?.includes(short.question));

  // The badge clears as soon as the question enters view, before follow resumes.
  await port.evaluate((element) => {
    element.scrollTop = element.scrollHeight - element.clientHeight - 40;
  });
  await badge.waitFor({ state: "detached" });
  assert.ok(await jump.isVisible());
  await port.evaluate((element) => {
    element.scrollTop = 0;
  });
  await badge.waitFor();
  await jump.click();
  await jump.waitFor({ state: "hidden" });
  const destination = await port.evaluate((element: HTMLElement) => {
    const bounds = element.getBoundingClientRect();
    const question = element.querySelector(".user-question-text")!.getBoundingClientRect();
    return {
      atBottom: element.scrollTop + element.clientHeight >= element.scrollHeight - 1,
      questionVisible: question.top >= bounds.top && question.bottom <= bounds.bottom,
    };
  });
  assert.ok(destination.atBottom, "jump did not reach the transcript tail");
  assert.ok(destination.questionVisible, "pending question is not visible after the jump");

  await page.getByRole("button", { name: "Yes", exact: true }).click();
  await pending.waitFor({ state: "hidden" });
  await port.hover();
  await page.mouse.wheel(0, -200);
  await jump.waitFor();
  await badge.waitFor({ state: "detached" });

  await show(page, [short]);
  await badge.waitFor();
  await show(page, []);
  await pending.waitFor({ state: "hidden" });
  await badge.waitFor({ state: "detached" });
});

void test("the selected question and draft survive paging and a trip through older history", async (t) => {
  const page = await browser.newPage({ reducedMotion: "reduce" });
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [short, long]);
  await page.getByText(short.question).waitFor();
  await page.getByRole("button", { name: "Next question" }).click();
  await page.getByText(long.question).waitFor();
  assert.ok((await page.locator(".user-question-pages").textContent())?.includes("2 / 2"));

  await page.getByRole("button", { name: "Other answer" }).click();
  const custom = page.getByRole("textbox", { name: "Custom answer" });
  await custom.fill("draft for the second question");
  await page.getByRole("button", { name: "Previous question" }).click();
  await page.getByText(short.question).waitFor();
  await page.getByRole("button", { name: "Next question" }).click();
  assert.equal(await custom.inputValue(), "draft for the second question");

  await show(page, [short, long], "earlier");
  await custom.waitFor({ state: "hidden" });
  const jump = page.getByRole("button", { name: "Jump to latest", exact: true });
  await jump.locator(".jump-question-badge").waitFor();
  await jump.focus();
  await page.getByRole("tooltip").getByText(long.question).waitFor();
  await jump.click();
  await custom.waitFor();
  assert.equal(await custom.inputValue(), "draft for the second question");
});

void test("a long mobile question uses the conversation scrollport without nested scrolling", async (t) => {
  const mobile = await browser.newPage({
    viewport: { width: 390, height: 540 },
    isMobile: true,
    hasTouch: true,
    reducedMotion: "reduce",
  });
  t.after(() => mobile.close());
  await openFixture(mobile);
  const mobileQuestion: UserQuestion = {
    ...long,
    question: "Long mobile question. ".repeat(18),
    context: long.context!.repeat(10),
  };
  await show(mobile, [mobileQuestion], "short");
  await mobile.locator(".user-question-text").waitFor();

  const port = mobile.getByRole("region", { name: "Conversation" });
  const tray = mobile.locator(".user-question-tray");
  assert.ok(
    await tray.evaluate((element: HTMLElement) => element.closest("[data-transcript]") !== null),
    "question tray is outside the native conversation scrollport",
  );
  assert.ok(
    await port.evaluate((element: HTMLElement) => element.scrollHeight > element.clientHeight),
    "long question did not extend the native scroll range",
  );
  assert.ok(
    await tray.evaluate(
      (element: HTMLElement) => !["auto", "scroll"].includes(getComputedStyle(element).overflowY),
    ),
    "question tray creates a nested scrollport",
  );

  await port.evaluate((element: HTMLElement) => {
    element.scrollTop = element.scrollHeight;
  });
  const answer = mobile.getByRole("button", { name: "Yes", exact: true });
  const target = await answer.boundingBox();
  assert.ok(target && target.y >= 0 && target.y + target.height <= 540);
  assert.ok(target.height >= 40, "mobile answer target shrank");
  const before = await port.evaluate((element: HTMLElement) => element.scrollTop);
  await mobile.mouse.move(target.x + target.width / 2, target.y + target.height / 2);
  await mobile.mouse.wheel(0, -120);
  await mobile.waitForFunction(
    (start) => document.querySelector<HTMLElement>("[data-transcript]")!.scrollTop < start,
    before,
  );
  assert.equal(await tray.evaluate((element: HTMLElement) => element.scrollTop), 0);
});
