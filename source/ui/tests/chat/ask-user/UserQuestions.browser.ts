import assert from "node:assert/strict";
import { describe, test, type TestContext } from "node:test";
import type { BrowserContextOptions, Page } from "playwright";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import type { UserQuestion } from "../../../src/sessions/inputs/UserQuestion.ts";
import type { TranscriptMarkdown } from "../../../src/sessions/transcript/TranscriptProtocol.ts";

const fixture = viteBrowserFixture("UserQuestionsFixture", { mobileViewport: true });
const questionImageKey = "a".repeat(64);

const short: UserQuestion = {
  id: "short",
  askingSessionId: "fixture",
  question: "Short question?",
  context: null,
  answers: ["Yes", "No"],
  sourceTitle: null,
  background: false,
};
function imageMarkdown(key: string, alt: string): TranscriptMarkdown[] {
  const source = { start: 0, end: alt.length + 4 };
  return [
    {
      id: "question-image",
      representationVersion: 9,
      identity: { entryId: "question-image", messageId: "question-image", entryOrder: 0 },
      order: 0,
      kind: "markdown",
      source,
      contentStamp: "question-image",
      geometry: { textUtf8Bytes: source.end, lineBreaks: 0 },
      contexts: [
        { kind: "paragraph", sourceStart: 0 },
        { kind: "image", sourceStart: 0, parent: 1, textStart: 0 },
      ],
      text: [{ context: 2, kind: "text", text: alt, source }],
      values: [{ context: 2, kind: "imageKey", text: key, source }],
    },
  ];
}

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

const questionPage = fixture.serialPage();

async function openFixture(
  t?: TestContext,
  options: BrowserContextOptions & { tall?: boolean } = {},
) {
  const { tall, ...context } = options;
  const page = t ? await fixture.newPage(t, context) : await questionPage();
  page.setDefaultTimeout(5_000);
  await page.goto(await fixture.url(tall ? "?tall" : ""));
  await page.getByRole("region", { name: "Conversation" }).waitFor();
  return page;
}

async function answerHeld(page: Page, button: string, questionId: string) {
  await page.evaluate(() => window.questionFixture.holdAnswer());
  await page.getByRole("button", { name: button }).click();
  await page.waitForFunction(
    (id) => window.questionFixture.lastAnswerQuestionId === id,
    questionId,
  );
}

async function show(page: Page, questions: UserQuestion[], view: "tail" | "earlier" = "tail") {
  await page.evaluate(
    ({ questions, view }) => {
      window.questionFixture.show(questions, view);
    },
    { questions, view },
  );
}

void describe("user questions", { concurrency: false }, () => {
  void test("choice, custom, keyboard, and draft paths work", async () => {
    const page = await openFixture();
    await show(page, [
      { ...short, id: "choice", question: "Choose an answer", answers: ["Choice A", "Choice B"] },
      { ...short, id: "custom", question: "Write an answer", answers: ["Suggested"] },
    ]);
    await page.getByRole("button", { name: "Next question" }).click();
    await page.getByRole("button", { name: "Other answer" }).click();
    const editor = page.getByRole("textbox", { name: "Custom answer" });
    await editor.fill("preserved draft");
    await page.getByRole("button", { name: "Previous question" }).click();
    await page.getByRole("button", { name: "Next question" }).click();
    assert.equal(await editor.inputValue(), "preserved draft");
    await editor.press("End");
    assert.deepEqual(
      await editor.evaluate((field) => {
        const style = getComputedStyle(field);
        return [style.outlineStyle, style.boxShadow, style.backgroundImage];
      }),
      ["none", "none", "none"],
    );
    await editor.press("Shift+Enter");
    await page.keyboard.insertText("second line");
    await editor.dispatchEvent("compositionstart");
    await editor.dispatchEvent("keydown", { key: "Enter" });
    await editor.dispatchEvent("compositionend");
    await editor.dispatchEvent("keydown", { key: "Enter", repeat: true });
    assert.equal(await page.evaluate(() => window.questionFixture.lastAnswer), undefined);
    await editor.press("Enter");
    await page.waitForFunction(() => window.questionFixture.lastAnswerQuestionId === "custom");
    assert.equal(
      await page.evaluate(() => window.questionFixture.lastAnswer),
      "preserved draft\nsecond line",
    );

    await page.getByRole("button", { name: "Choice A" }).click();
    await page.waitForFunction(() => window.questionFixture.lastAnswerQuestionId === "choice");
    assert.equal(await page.evaluate(() => window.questionFixture.lastAnswer), "Choice A");
  });

  void test("tapping an answer doesn't open the mobile keyboard, but keyboard activation restores focus", async (t) => {
    const page = await openFixture(t, {
      viewport: { width: 390, height: 640 },
      isMobile: true,
      hasTouch: true,
    });
    await show(page, [short]);
    await page.getByRole("button", { name: "Yes" }).tap();
    await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
    assert.equal(await page.locator("textarea:focus").count(), 0);

    await show(page, [short]);
    await page.getByRole("button", { name: "Yes" }).press("Enter");
    await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
    assert.ok(
      await page
        .getByRole("textbox", { name: "Message" })
        .evaluate((input) => input === document.activeElement),
    );
  });

  void test("renders Markdown in the pending question and context", async () => {
    const page = await openFixture();
    await show(page, [
      {
        ...short,
        question: "Use **bold** and `code`?",
        questionMarkdown: formatted("bold", "code"),
        context: "Review **details** and `config`.",
        contextMarkdown: formatted("details", "config"),
      },
    ]);
    for (const [selector, bold, code] of [
      [".user-question-text", "bold", "code"],
      [".user-question-context", "details", "config"],
    ]) {
      const element = page.locator(selector!);
      assert.equal(await element.locator("strong").textContent(), bold);
      assert.equal(await element.locator("code").textContent(), code);
    }
  });

  void test("pending context images use the managed route and uncaptured images stay unavailable", async (t) => {
    const page = await openFixture(t, {
      viewport: { width: 390, height: 540 },
      isMobile: true,
      hasTouch: true,
      reducedMotion: "reduce",
    });
    const png = Buffer.from(
      "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aXioAAAAASUVORK5CYII=",
      "base64",
    );
    const paths: string[] = [];
    await page.route("**/user-questions/**/markdown-images/**", async (route) => {
      paths.push(new URL(route.request().url()).pathname);
      await route.fulfill({ contentType: "image/png", body: png });
    });
    await show(page, [
      {
        ...short,
        id: "with-image",
        context: "![screenshot](question.png)",
        contextMarkdown: imageMarkdown(questionImageKey, "screenshot"),
        contextImages: [{ key: questionImageKey, byteLength: png.length, width: 1, height: 1 }],
      },
    ]);

    const image = page.getByRole("img", { name: "screenshot" });
    await image.waitFor();
    const link = page.getByRole("link", { name: "Open image: screenshot" });
    await link.waitFor();
    await link.focus();
    assert.ok(await link.evaluate((element) => element === document.activeElement));
    assert.equal(await link.getAttribute("target"), "_blank");
    assert.deepEqual(paths, [
      `/api/sessions/fixture/user-questions/with-image/markdown-images/${questionImageKey}`,
    ]);

    await show(page, [
      {
        ...short,
        id: "uncaptured-image",
        context: "![missing](missing.png)",
        contextMarkdown: imageMarkdown(questionImageKey, "missing"),
        contextImages: [],
      },
    ]);
    await page.getByText("missing (image unavailable)", { exact: true }).waitFor();
    assert.equal(await page.getByRole("img").count(), 0);
    assert.equal(paths.length, 1, "an uncaptured image must not cause a request");
  });

  void test("answered question inspection renders Markdown while raw input remains verbatim", async () => {
    const page = await openFixture();
    const input = JSON.stringify({
      question: "**bold** `code`",
      context: "**details** `config`",
      choices: ["**yes** `now`"],
    });
    await page.evaluate(
      ({ input, question, context, choice }) => {
        window.questionFixture.showInspection({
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

  void test("choice Markdown remains noninteractive and submits its original value", async () => {
    const page = await openFixture();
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
    await page.waitForFunction(() => window.questionFixture.lastAnswer !== undefined);
    assert.equal(await page.evaluate(() => window.questionFixture.lastAnswer!), choice);
  });

  void test("answering the last question returns focus to the composer without stealing later focus", async () => {
    const page = await openFixture();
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
    await answerHeld(page, "Yes", "short");
    await page.getByRole("button", { name: "Other control" }).focus();
    await page.evaluate(() => window.questionFixture.releaseAnswer());
    await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
    assert.ok(
      await page
        .getByRole("button", { name: "Other control" })
        .evaluate((element) => element === document.activeElement),
    );

    await show(page, [short]);
    await page.getByRole("button", { name: "Yes" }).waitFor();
    await answerHeld(page, "Yes", "short");
    await page.evaluate(() => (document.activeElement as HTMLElement).blur());
    await page.evaluate(() => window.questionFixture.releaseAnswer());
    await page.getByRole("region", { name: "Pending questions" }).waitFor({ state: "hidden" });
    assert.ok(await page.evaluate(() => document.activeElement === document.body));
  });

  void test("a late answer error remains attached to the submitted question", async () => {
    const page = await openFixture();
    const first = { ...short, answers: ["Answer A"] };
    const second = { ...short, id: "second", question: "Second question?", answers: ["Answer B"] };
    await show(page, [first, second]);
    await page.getByText(first.question).waitFor();

    await answerHeld(page, "Answer A", "short");
    await page.getByRole("button", { name: "Next question" }).click();
    await page.getByText(second.question).waitFor();
    await page.evaluate(() => window.questionFixture.rejectAnswer());
    await page.waitForFunction(
      () => document.querySelector(".user-question-current")?.getAttribute("aria-busy") === "false",
    );

    assert.equal(await page.getByRole("button", { name: "Answer B" }).isEnabled(), true);
    assert.equal(await page.getByRole("alert").count(), 0);
    await page.getByRole("button", { name: "Previous question" }).click();
    assert.match(await page.getByRole("alert").innerText(), /no longer pending/);
    assert.equal(await page.evaluate(() => window.questionFixture.lastAnswerQuestionId), "short");
  });

  void test("a late answer success preserves the selected question and its focus", async () => {
    const page = await openFixture();
    const questions = ["A", "B", "C"].map((letter) => ({
      ...short,
      id: letter,
      question: `Question ${letter}?`,
      answers: [`Answer ${letter}`],
    }));
    await show(page, questions);
    await page.getByText("Question A?").waitFor();

    await answerHeld(page, "Answer A", "A");
    await page.getByRole("button", { name: "Next question" }).click();
    await page.getByRole("button", { name: "Next question" }).click();
    await page.getByText("Question C?").waitFor();
    await page.getByRole("button", { name: "Other answer" }).click();
    const editor = page.getByRole("textbox", { name: "Custom answer" });
    await editor.fill("draft for C");

    await page.evaluate(() => window.questionFixture.releaseAnswer());
    await page.getByText("Question C?").waitFor();
    assert.ok((await page.locator(".user-question-pages").textContent())?.includes("2 / 2"));
    assert.equal(await editor.inputValue(), "draft for C");
    assert.ok(
      await editor.evaluate((element) => element === document.activeElement),
      "the late answer completion stole focus from the selected question",
    );
  });

  void test("answer completion fences reads that began while it was in flight", async () => {
    const page = await openFixture();
    const questions = ["A", "B"].map((letter) => ({
      ...short,
      id: letter,
      question: `Question ${letter}?`,
      answers: [`Answer ${letter}`],
    }));
    await show(page, questions);
    await page.getByText("Question A?").waitFor();

    await answerHeld(page, "Answer A", "A");
    await page.evaluate(() => window.questionFixture.holdQuestionReads());
    await show(page, questions);
    await page.waitForFunction(() => window.questionFixture.pendingQuestionReads() === 1);

    await page.evaluate(() => window.questionFixture.releaseAnswer());
    await page.getByText("Question B?").waitFor();
    await page.waitForFunction(
      () => document.querySelector(".user-question-current")?.getAttribute("aria-busy") === "false",
    );
    await page.evaluate(({ questions }) => window.questionFixture.releaseQuestionRead(questions), {
      questions,
    });
    await page.waitForFunction(() => window.questionFixture.pendingQuestionReads() === 1);

    assert.equal(await page.getByText("Question A?").count(), 0);
    await page.evaluate(
      ({ questions }) => {
        window.questionFixture.finishQuestionReads();
        window.questionFixture.releaseQuestionRead(questions);
      },
      { questions: [questions[1]!] },
    );
    await page.getByText("Question B?").waitFor();
    assert.equal(await page.getByText("Question A?").count(), 0);
  });

  void test("a live question grows into the followed tail and keyboard focus settles it", async (t) => {
    const page = await openFixture(t, { tall: true, reducedMotion: "no-preference" });
    await page.getByText("Message 17", { exact: true }).waitFor();
    const sizes = await page.evaluate(async (question) => {
      const tray = document.querySelector<HTMLElement>(".user-question-tray")!;
      const arrival = new Promise<void>((resolve) => {
        const observer = new MutationObserver(() => {
          if (tray.hidden) return;
          observer.disconnect();
          resolve();
        });
        observer.observe(tray, { attributes: true });
      });
      window.questionFixture.show([question]);
      await arrival;
      const initial = tray.offsetHeight;
      const choice = tray.querySelector("button")!;
      choice.focus();
      return { initial, focused: choice === document.activeElement, final: tray.offsetHeight };
    }, long);
    assert.ok(sizes.initial < sizes.final, JSON.stringify(sizes));
    assert.ok(sizes.focused);
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => window.questionFixture.lastAnswer === "Yes");
  });

  void test("Jump reveals pending questions and a new arrival preserves the detached reading anchor", async (t) => {
    const page = await openFixture(t, {
      tall: true,
      viewport: { width: 760, height: 600 },
      reducedMotion: "reduce",
    });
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

    const measure = () =>
      page.evaluate(() => ({
        anchor: document.querySelector('[data-transcript-block="row-15"]')!.getBoundingClientRect()
          .top,
        composer: document.querySelector("#composer")!.getBoundingClientRect().top,
      }));
    const before = await measure();
    await show(page, [short]);
    await badge.waitFor();
    const after = await measure();
    assert.ok(Math.abs(after.anchor - before.anchor) < 1, "new question moved the reading anchor");
    assert.ok(Math.abs(after.composer - before.composer) < 1, "new question moved the composer");
    await show(page, []);
    await pending.waitFor({ state: "hidden" });
    await badge.waitFor({ state: "detached" });
  });

  void test("the selected question and draft survive paging and a trip through older history", async (t) => {
    const page = await openFixture(t, { tall: true, reducedMotion: "reduce" });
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
    assert.equal(await page.getByRole("tooltip").count(), 0);
    await jump.press("Enter");
    await custom.waitFor();
    assert.equal(await custom.inputValue(), "draft for the second question");
  });

  void test("a long mobile question uses the conversation scrollport without nested scrolling", async (t) => {
    const mobile = await openFixture(t, {
      viewport: { width: 390, height: 540 },
      isMobile: true,
      hasTouch: true,
      reducedMotion: "reduce",
    });
    const mobileQuestion: UserQuestion = {
      ...long,
      question: "Long mobile question. ".repeat(18),
      context: long.context!.repeat(10),
    };
    await show(mobile, [mobileQuestion]);
    await mobile.locator(".user-question-text").waitFor();

    const layout = await mobile
      .getByRole("button", { name: "Yes", exact: true })
      .evaluate((answer: HTMLElement) => {
        const tray = answer.closest<HTMLElement>(".user-question-tray")!;
        const port = tray.closest<HTMLElement>("[data-transcript]");
        if (!port) return null;
        const nestedOverflow = getComputedStyle(tray).overflowY;
        const scrollable = port.scrollHeight > port.clientHeight;
        port.scrollTop = port.scrollHeight;
        const bounds = answer.getBoundingClientRect();
        return {
          scrollable,
          nestedOverflow,
          scrollTop: port.scrollTop,
          answer: { x: bounds.x, y: bounds.y, width: bounds.width, height: bounds.height },
        };
      });
    assert.ok(layout, "question tray is outside the native conversation scrollport");
    assert.ok(layout.scrollable, "long question did not extend the native scroll range");
    assert.ok(
      !["auto", "scroll"].includes(layout.nestedOverflow),
      "question tray creates a nested scrollport",
    );
    assert.ok(layout.answer.y >= 0 && layout.answer.y + layout.answer.height <= 540);
    assert.ok(layout.answer.height >= 40, "mobile answer target shrank");

    await mobile.mouse.move(
      layout.answer.x + layout.answer.width / 2,
      layout.answer.y + layout.answer.height / 2,
    );
    await mobile.mouse.wheel(0, -120);
    await mobile.waitForFunction(
      (start) => document.querySelector<HTMLElement>("[data-transcript]")!.scrollTop < start,
      layout.scrollTop,
    );
    assert.equal(
      await mobile
        .locator(".user-question-tray")
        .evaluate((element: HTMLElement) => element.scrollTop),
      0,
    );
  });
});
