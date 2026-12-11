import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import type { TranscriptMarkdown } from "../../sessions/transcript/TranscriptProtocol.ts";
import { afterPaint } from "./TranscriptFrames.ts";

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

async function show(page: Page, questions: UserQuestion[], height: "tall" | "short" = "tall") {
  await page.evaluate(
    ({ questions, height }) => {
      (
        window as unknown as {
          showQuestions: (questions: UserQuestion[], height: "tall" | "short") => void;
        }
      ).showQuestions(questions, height);
    },
    { questions, height },
  );
}

// Sample the space occupied by the panel, including its margins, without relying on its markup.
async function sample(page: Page, action: () => Promise<void>, duration = 650) {
  await page.evaluate((duration) => {
    const history = document.querySelector(".transcript-viewport")!;
    const composer = document.querySelector("#composer")!;
    const row = document.querySelector('[data-transcript-block="row-15"]')!;
    const samples: { gap: number; composer: number; anchor: number }[] = [];
    (window as unknown as { samples: typeof samples }).samples = samples;
    const start = performance.now();
    function frame(now: number) {
      const h = history.getBoundingClientRect();
      const c = composer.getBoundingClientRect();
      samples.push({
        gap: c.top - h.bottom,
        composer: c.top,
        anchor: row.getBoundingClientRect().top,
      });
      if (now - start < duration) requestAnimationFrame(frame);
      else (window as unknown as { sampled: boolean }).sampled = true;
    }
    (window as unknown as { sampled: boolean }).sampled = false;
    requestAnimationFrame(frame);
  }, duration);
  await action();
  await page.waitForFunction(() => (window as unknown as { sampled: boolean }).sampled);
  return page.evaluate(
    () =>
      (window as unknown as { samples: { gap: number; composer: number; anchor: number }[] })
        .samples,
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

void test("the native transcript scrollbar reaches the composer beside pending questions", async (t) => {
  const page = await browser.newPage({
    viewport: { width: 760, height: 600 },
    reducedMotion: "reduce",
  });
  t.after(() => page.close());
  await openFixture(page);
  await show(page, [long]);
  await page.getByText(long.question).waitFor();
  const port = page.getByRole("region", { name: "Conversation" });
  const measure = () =>
    port.evaluate((element: HTMLElement) => {
      const rect = element.getBoundingClientRect();
      const tray = document.querySelector(".user-question-tray")!.getBoundingClientRect();
      const visible = document.querySelector(".transcript-viewport")!.getBoundingClientRect();
      return {
        bottom: rect.bottom,
        right: rect.right,
        width: element.offsetWidth - element.clientWidth,
        top: element.scrollTop,
        limit: element.scrollHeight - element.clientHeight,
        trayLeft: tray.left,
        trayRight: tray.right,
        trayTop: tray.top,
        visibleBottom: visible.bottom,
        tail: document.querySelector('[data-transcript-block="row-25"]')!.getBoundingClientRect()
          .bottom,
        composerTop: document.querySelector("#composer")!.getBoundingClientRect().top,
      };
    });
  await page.waitForFunction(
    () => document.querySelector(".user-question-tray")!.clientHeight > 20,
  );
  const start = await measure();
  assert.ok(start.limit > 0, "fixture must have a native vertical scroll range");
  assert.ok(
    Math.abs(start.bottom - start.composerTop) < 1,
    `native port ends ${start.composerTop - start.bottom}px above the composer`,
  );
  assert.ok(start.visibleBottom < start.trayTop && start.tail <= start.visibleBottom);
  assert.ok(Math.abs(start.top - start.limit) < 1, "latest did not stay aligned above the tray");
  assert.ok(
    start.width > 0 && start.trayRight <= start.right - start.width,
    "tray overlaps the native gutter",
  );
  const gutterX = start.right - start.width / 2;
  const y = start.bottom - 20;
  assert.ok(y > start.trayTop);
  await page.mouse.move(gutterX, y);
  await page.mouse.down();
  await page.mouse.move(gutterX, y - 150, { steps: 8 });
  await page.mouse.up();
  assert.ok((await measure()).top < start.top - 80, "native thumb did not drag alongside the tray");
  await page.getByRole("button", { name: "Jump to latest" }).waitFor();
  const behindTray = await port.evaluate((element) => {
    const tray = document.querySelector(".user-question-tray")!.getBoundingClientRect();
    return document
      .elementsFromPoint(tray.left + 40, tray.top + 20)
      .some((hit) => element.contains(hit));
  });
  assert.equal(behindTray, false, "only the scrollbar should extend into the question tray");
  await page.mouse.move(start.trayLeft + 100, start.visibleBottom / 2);
  await page.mouse.wheel(0, 2_000);
  await page.getByRole("button", { name: "Jump to latest" }).waitFor({ state: "hidden" });
  await page.setViewportSize({ width: 760, height: 510 });
  await afterPaint(page);
  const resized = await measure();
  assert.ok(Math.abs(resized.bottom - resized.composerTop) < 1);
  assert.ok(
    resized.tail <= resized.visibleBottom && resized.visibleBottom < resized.trayTop,
    `resized viewport did not place the tail above the tray: ${JSON.stringify(resized)}`,
  );
  assert.ok(Math.abs(resized.top - resized.limit) < 1, "resized viewport did not follow the tail");
});

void test("a capped mobile question scrolls above a short transcript", async (t) => {
  const mobile = await browser.newPage({
    viewport: { width: 390, height: 540 },
    isMobile: true,
    hasTouch: true,
    reducedMotion: "reduce",
  });
  t.after(() => mobile.close());
  await openFixture(mobile);
  await show(mobile, [{ ...long, context: long.context!.repeat(10) }], "short");
  const tray = mobile.locator(".user-question-tray");
  await mobile.getByText(long.question).waitFor();
  await mobile.locator('[data-transcript-position-version="1"]').waitFor();
  const box = await tray.boundingBox();
  assert.ok(box && box.height <= 540 * 0.45 + 1);
  assert.ok(await tray.evaluate((element) => element.scrollHeight > element.clientHeight));
  assert.ok(
    await mobile.getByRole("region", { name: "Conversation" }).evaluate((element) => {
      const composer = document.querySelector("#composer")!.getBoundingClientRect().top;
      return (
        Math.abs(element.getBoundingClientRect().bottom - composer) < 1 &&
        element.scrollHeight === element.clientHeight
      );
    }),
    "short history gained a native scroll range",
  );
  await mobile.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await mobile.mouse.wheel(0, 20_000);
  await mobile.waitForFunction(() => document.querySelector(".user-question-tray")!.scrollTop > 0);
  const answer = mobile.getByRole("button", { name: "Yes" });
  assert.ok((await answer.boundingBox())!.height >= 40, "coarse-pointer answer target shrank");
  await answer.tap();
  await mobile.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
});

void test("questions animate without moving composer or a scrolled-up history anchor", async (t) => {
  const page = await browser.newPage({ viewport: { width: 760, height: 600 } });
  t.after(() => page.close());
  await openFixture(page);
  const port = page.getByRole("region", { name: "Conversation" });
  await port.hover();
  await page.mouse.wheel(0, -200);
  await page.getByRole("button", { name: "Jump to latest" }).waitFor();
  const opening = await sample(page, () => show(page, [short, long]));
  const swap = await sample(page, () =>
    page.getByRole("button", { name: "Next question" }).click(),
  );
  await page.getByText("Long question?").waitFor();
  await page.getByRole("button", { name: "Other answer" }).click();
  const custom = page.getByRole("textbox", { name: "Custom answer" });
  assert.ok(await custom.evaluate((element) => element === document.activeElement));
  await custom.fill("draft");
  assert.equal(await custom.inputValue(), "draft");
  const closing = await sample(page, () => show(page, []));
  assert.equal(await page.getByRole("region", { name: "Pending questions" }).count(), 0);
  const reopened = await sample(page, async () => {
    await show(page, [short]);
    await page.getByText("Short question?").waitFor();
    await show(page, []);
    await page.evaluate(
      () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve())),
    );
    await show(page, [short]);
  });
  await page.getByRole("button", { name: "Yes" }).click();
  await page.waitForFunction(() => !document.querySelector(".user-question-text"));
  await page.emulateMedia({ reducedMotion: "reduce" });
  const reduced = await sample(page, () => show(page, [short]));
  const reducedClose = await sample(page, () => show(page, []));
  const all = [...opening, ...swap, ...closing, ...reopened, ...reduced, ...reducedClose];
  assert.ok(
    all.every((point) => Math.abs(point.composer - all[0]!.composer) < 1),
    "composer moved",
  );
  assert.ok(
    all.every((point) => Math.abs(point.anchor - all[0]!.anchor) < 1),
    "history anchor moved",
  );
  assert.ok(Math.abs(closing.at(-1)!.gap) < 1, "closed panel left a gap");
  assert.ok(Math.abs(reducedClose.at(-1)!.gap) < 1, "reduced-motion close left a gap");
  assert.ok(swap.at(-1)!.gap > opening.at(-1)!.gap, "long question did not expand");
  const hasIntermediate = (values: typeof opening, end: number) =>
    values.some(({ gap }) => gap > 1 && gap < end - 1);
  assert.ok(hasIntermediate(opening, opening.at(-1)!.gap), "opening had no intermediate height");
  assert.ok(
    swap.some(({ gap }) => gap > opening.at(-1)!.gap + 1 && gap < swap.at(-1)!.gap - 1),
    "switching questions snapped to the new height",
  );
  assert.ok(hasIntermediate(closing, closing[0]!.gap), "closing had no intermediate height");
  assert.ok(
    reduced.slice(3).every(({ gap }) => Math.abs(gap - reduced.at(-1)!.gap) < 1),
    "reduced-motion opening animated",
  );
  assert.ok(
    reducedClose.slice(3).every(({ gap }) => Math.abs(gap) < 1),
    "reduced-motion closing animated",
  );
});
