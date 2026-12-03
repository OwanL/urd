import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { TestContext } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import type { BrowserContext, Page } from "playwright";
import { requestJson } from "../../http/Requests.ts";
import { PreferencesClient } from "../../preferences/PreferencesClient.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import { startLocalModelServer, type FixtureReply } from "../support/LocalModelServer.ts";
import { ServerProcess } from "../support/ServerProcess.ts";

// Use the production bundle, SDK, SQLite and event publisher. Only the provider is scripted.
export async function startProjectedTranscriptHost(t: Pick<TestContext, "after">) {
  const directory = await mkdtemp(join(tmpdir(), "urd-projected-workdir-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const model = await startLocalModelServer();
  t.after(() => model.close());
  const auxiliary = await startLocalModelServer();
  t.after(() => auxiliary.close());
  const child = await startLocalModelServer();
  t.after(() => child.close());
  const server = await ServerProcess.start();
  t.after(() => server.stop());
  const connection = await model.install(server.origin);
  const auxConnection = await auxiliary.install(server.origin);
  const childConnection = await child.install(server.origin);
  const client = new SessionClient(server.origin);
  const preferences = new PreferencesClient(server.origin);
  const llmSelection: LlmSelection = {
    connection,
    modelId: "fixture-a",
    family: "other",
    supportsImages: false,
    contextWindow: null,
    reasoningEffort: "high",
  };
  await preferences.setWorkingDirectory(directory);
  for (const bucket of ["small", "medium", "large"] as const)
    await preferences.setBucketModels(bucket, [
      {
        connectionId: bucket === "small" ? childConnection.id : connection.id,
        modelId: "fixture-a",
      },
    ]);
  for (const purpose of ["tools", "skills", "instructions", "title"] as const)
    await preferences.setModelChoice(purpose, {
      bucket: null,
      connectionId: auxConnection.id,
      modelId: "fixture-a",
    });
  const setup = await requestJson<{ required: boolean }>(
    new URL("/api/setup/complete", server.origin),
    "POST",
    {},
  );
  assert.equal(setup.required, false);
  return {
    directory,
    origin: server.origin,
    client,
    model,
    child,
    llmSelection,
    async create() {
      const id = await client.create();
      await client.setWorkingDirectory(id, directory);
      return id;
    },
    async run(id: string, text: string, reply?: FixtureReply) {
      if (reply) model.enqueue(reply);
      const { historyRevision } = await client.getSnapshot(id, AbortSignal.timeout(10_000));
      const receipt = await client.submitMessage(id, {
        submissionId: randomUUID(),
        expectedHistoryRevision: historyRevision,
        text,
        llmSelection,
      });
      assert.equal(receipt.acceptance, "accepted");
      assert.ok(receipt.executionId);
      return receipt.executionId;
    },
    async browserPage(
      context: BrowserContext,
      id: string,
      beforeNavigation?: (page: Page) => Promise<void>,
      mode: "projected" | "simple" = "projected",
    ) {
      const page = await context.newPage();
      page.setDefaultTimeout(10_000);
      await page.route("**/*", (route) =>
        new URL(route.request().url()).origin === server.origin.origin
          ? route.continue()
          : route.abort("blockedbyclient"),
      );
      await beforeNavigation?.(page);
      const timing = mode === "simple" ? "&transcriptTiming=1" : "";
      await page.goto(new URL(`/?transcript=${mode}${timing}#${id}`, server.origin).href);
      await page.getByRole("textbox", { name: "Message" }).waitFor();
      return page;
    },
  };
}

export async function waitForRun(client: SessionClient, id: string, executionId: string) {
  const signal = AbortSignal.timeout(20_000);
  for (let snapshot = await client.getSnapshot(id, signal); !signal.aborted;) {
    if (snapshot.lastSettlement?.executionId === executionId) {
      assert.equal(
        snapshot.lastSettlement.outcome,
        "completed",
        snapshot.lastSettlement.error ?? "",
      );
      return;
    }
    await delay(25, undefined, { signal });
    snapshot = await client.getSnapshot(id, signal);
  }
  signal.throwIfAborted();
}
