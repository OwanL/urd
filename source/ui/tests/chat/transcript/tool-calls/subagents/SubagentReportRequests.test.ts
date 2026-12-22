import assert from "node:assert/strict";
import test from "node:test";
import { SubagentReportRequests } from "../../../../../src/chat/transcript/tool-calls/subagents/SubagentReportRequests.ts";

void test("bounds reads, removes aborted waiters, and releases slots on failure", async () => {
  const lane = new SubagentReportRequests(3);
  const controllers = Array.from({ length: 6 }, () => new AbortController());
  const started: number[] = [];
  const finish: Array<() => void> = [];
  const reads = controllers.map((controller, index) =>
    lane.run(controller.signal, async () => {
      started.push(index);
      await new Promise<void>((resolve) => {
        finish[index] = resolve;
      });
      if (index === 1) throw new Error("failed");
    }),
  );
  const aborted = assert.rejects(reads[3]!, { name: "AbortError" });
  const failed = assert.rejects(reads[1]!, /failed/);
  assert.deepEqual(started, [0, 1, 2]);
  controllers[3]!.abort();
  await aborted;
  finish[1]!();
  await failed;
  await Promise.resolve();
  assert.deepEqual(started, [0, 1, 2, 4]);
  finish[0]!();
  await reads[0];
  await Promise.resolve();
  assert.deepEqual(started, [0, 1, 2, 4, 5]);
  finish[2]!();
  finish[4]!();
  finish[5]!();
  await Promise.all([reads[2], reads[4], reads[5]]);
});

void test("does not start an already aborted read", async () => {
  const controller = new AbortController();
  controller.abort();
  let started = false;
  await assert.rejects(
    new SubagentReportRequests(3).run(controller.signal, async () => {
      started = true;
    }),
    { name: "AbortError" },
  );
  assert.equal(started, false);
});
