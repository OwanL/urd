import assert from "node:assert/strict";
import test from "node:test";
import { randomUUID } from "node:crypto";
import { writeFile } from "node:fs/promises";
import { chromium } from "playwright";
import { requestJson } from "../../http/Requests.ts";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import { deferred } from "../support/Deferred.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";
import { startTranscriptHost } from "./TranscriptHost.ts";

void test("a Responses batch shows both live drafts and keeps its rail on the first call paint", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const paths = ["first.txt", "second.txt"];
  for (const path of paths) await writeFile(`${host.directory}/${path}`, path);
  const begin = deferred<void>();
  const finish = deferred<void>();
  const reply = deferred<void>();
  let turn = 0;
  const provider = await startHttpServer((request, response) => {
    if (request.url === "/v1/models") {
      response.setHeader("Content-Type", "application/json");
      response.end(
        JSON.stringify({ object: "list", data: [{ id: "fixture-a", object: "model" }] }),
      );
      return;
    }
    assert.equal(request.url, "/v1/responses");
    response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" });
    const first = ++turn === 1;
    const responseId = `response-${turn}`;
    let sequence_number = 0;
    const calls = paths.map((path, index) => ({
      id: `fc-${index}`,
      type: "function_call",
      call_id: `call-${index}`,
      name: "read",
      arguments: JSON.stringify({ path }),
    }));
    function event(type: string, fields: object) {
      response.write(
        `event: ${type}\ndata: ${JSON.stringify({ type, sequence_number: sequence_number++, ...fields })}\n\n`,
      );
    }
    function envelope(status: string, output: object[]) {
      return {
        response: {
          id: responseId,
          object: "response",
          created_at: 1,
          status,
          output,
          model: "fixture-a",
          store: false,
        },
      };
    }
    event("response.created", envelope("in_progress", []));
    void (async () => {
      if (first) {
        await begin.promise;
        if (response.destroyed) return;
        for (const [output_index, call] of calls.entries()) {
          event("response.output_item.added", {
            output_index,
            item: { ...call, arguments: "", status: "in_progress" },
          });
          event("response.function_call_arguments.delta", {
            output_index,
            item_id: call.id,
            delta: call.arguments,
          });
        }
      }
      await (first ? finish.promise : reply.promise);
      if (response.destroyed) return;
      event(
        "response.completed",
        envelope("completed", first ? calls.map((call) => ({ ...call, status: "completed" })) : []),
      );
      response.end();
    })();
  });
  t.after(() => provider.close());
  t.after(() => {
    begin.resolve();
    finish.resolve();
    reply.resolve();
  });
  const connection = await requestJson<ProviderConnection>(
    new URL("/api/providers/custom", host.origin),
    "POST",
    {
      name: "Offline Responses fixture",
      api: "openAIResponses",
      endpoint: new URL("/v1/", provider.origin).href,
      authentication: "none",
    },
  );
  await new ProviderClient(host.origin).refreshModels(connection.id);
  const browser = await chromium.launch({ channel: "chromium" });
  t.after(() => browser.close());
  const page = await host.browserPage(await browser.newContext(), id);
  const firstDraft = await page.evaluateHandle(() => {
    const firstPaint = new Promise<{ height: number; header: number; masked: boolean }>(
      (resolve) => {
        const sample = () => {
          const surface = document.querySelector(".transcript-surface:not(.transcript-stage)");
          const row = surface?.querySelector('[data-tool-row-kind="draft"]');
          const wrapper = row?.closest("[data-streaming-draft]");
          if (!row || !wrapper) {
            requestAnimationFrame(sample);
            return;
          }
          const title = row.querySelector("[data-tool-title]");
          resolve({
            height: wrapper.getBoundingClientRect().height,
            header: row.getBoundingClientRect().height,
            masked: [...CSS.highlights].some(
              ([name, ranges]) =>
                name.startsWith("urd-streaming-") &&
                [...ranges].some((range) => title?.contains(range.startContainer)),
            ),
          });
        };
        requestAnimationFrame(sample);
      },
    );
    return { firstPaint };
  });
  const receipt = await host.client.submitMessage(id, {
    submissionId: randomUUID(),
    expectedHistoryRevision: 0,
    text: "Read both files",
    llmSelection: { ...host.llmSelection, connection },
  });
  assert.equal(receipt.acceptance, "accepted");
  const live = page.locator(".transcript-surface:not(.transcript-stage)");
  const drafts = live.locator('[data-tool-row-kind="draft"]');
  await live.getByText("Read both files", { exact: true }).waitFor();
  begin.resolve();
  await drafts.getByText("second.txt", { exact: true }).waitFor();
  assert.equal(await drafts.getByText("Drafting", { exact: true }).count(), 2);
  assert.deepEqual(
    await drafts.evaluateAll((rows) => rows.map((node) => getComputedStyle(node).paddingLeft)),
    ["20px", "20px"],
  );
  // Capture the first active call geometry, not the settled style or the hidden staging surface.
  const painted = page.evaluate(
    () =>
      new Promise<string[]>((resolve) => {
        const sample = () => {
          const surface = document.querySelector(".transcript-surface:not(.transcript-stage)");
          const calls = [...(surface?.querySelectorAll('[data-tool-row-kind="call"]') ?? [])];
          if (calls.length) resolve(calls.map((node) => getComputedStyle(node).paddingLeft));
          else requestAnimationFrame(sample);
        };
        requestAnimationFrame(sample);
      }),
  );
  await page.evaluate(() => {});
  finish.resolve();
  await live.locator('[data-tool-call-id="call-1"]').waitFor();
  const padding = await painted;
  const draft = await firstDraft.evaluate(({ firstPaint }) => firstPaint);
  await firstDraft.dispose();
  assert.ok(
    draft.height >= draft.header && !draft.masked,
    `first draft header: ${JSON.stringify(draft)}`,
  );
  assert.ok(
    padding.every((value) => value === "20px"),
    `first saved row padding: ${padding}`,
  );
});
