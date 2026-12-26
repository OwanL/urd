import { randomUUID } from "node:crypto";
import type { ServerResponse } from "node:http";
import { requestJson } from "../../src/http/Requests.ts";
import { ProviderClient } from "../../src/providers/ProviderClient.ts";
import type { ProviderConnection } from "../../src/providers/ProviderConnection.ts";
import { startHttpServer } from "./HttpTestServer.ts";

export interface FixtureReply {
  // Empty with a toolCall: a tool-call reply streams no assistant text.
  text: string;
  httpError?: string;
  toolCall?: { id: string; name: string; arguments: Record<string, unknown> };
  streamToolArguments?: boolean;
  delayMs?: number;
  chunkSize?: number;
  usage?: { inputTokens: number; outputTokens: number };
}

export interface ToolDeclaration {
  type?: string;
  function?: { name?: string; description?: string; parameters?: unknown };
}

export interface ModelRequest {
  model: string;
  reasoning_effort?: string;
  messages: unknown[];
  tools?: ToolDeclaration[];
}

// A loopback-only, credential-free provider fixture. Urd still uses its real SDK,
// provider manager, execution driver, SQLite and HTTP routes; no production bypass.
export async function startLocalModelServer(onShutdown?: () => void) {
  const replies: {
    reply: FixtureReply;
    matches?: (request: ModelRequest) => boolean;
    onTextWrite?: (content: string, at: number) => void;
    gate?: Promise<void>;
    onRequest?: () => void;
  }[] = [];
  const calls: { request: ModelRequest; cancelled: boolean }[] = [];
  const timers = new Set<ReturnType<typeof setTimeout>>();
  const server = await startHttpServer((request, response) => {
    if (request.method === "GET" && request.url === "/v1/models") {
      json(response, {
        object: "list",
        data: ["fixture-a", "fixture-b"].map((id) => ({
          id,
          object: "model",
          created: 1,
          owned_by: "offline-fixture",
        })),
      });
      return;
    }
    // Test controls belong only to this fixture process, never to Urd's server.
    if (request.method === "POST" && request.url === "/__shutdown" && onShutdown) {
      json(response, {});
      onShutdown();
      return;
    }
    if (request.method === "GET" && request.url === "/__requests") {
      json(response, calls);
      return;
    }
    if (request.method === "POST" && request.url === "/__next") {
      const reply = JSON.parse(request.body) as FixtureReply;
      if (
        typeof reply.text !== "string" ||
        reply.text.length > 128_000 ||
        (reply.httpError !== undefined &&
          (typeof reply.httpError !== "string" || reply.httpError.length > 128_000)) ||
        !isValidToolCall(reply.toolCall) ||
        (reply.streamToolArguments !== undefined &&
          typeof reply.streamToolArguments !== "boolean") ||
        (reply.delayMs !== undefined &&
          (!Number.isInteger(reply.delayMs) || reply.delayMs < 0 || reply.delayMs > 1_000)) ||
        (reply.chunkSize !== undefined &&
          (!Number.isInteger(reply.chunkSize) || reply.chunkSize < 1 || reply.chunkSize > 4_096))
      ) {
        response.writeHead(400).end();
        return;
      }
      // Replace an unconsumed control reply: Stop may prevent a request entirely.
      replies.splice(0, replies.length, { reply });
      json(response, {});
      return;
    }
    if (request.method !== "POST" || request.url !== "/v1/chat/completions") {
      response.writeHead(404).end();
      return;
    }
    const body = JSON.parse(request.body) as ModelRequest;
    const call = { request: body, cancelled: false };
    calls.push(call);
    const next = replies.findIndex((queued) => !queued.matches || queued.matches(body));
    const queued = next < 0 ? undefined : replies.splice(next, 1)[0];
    const reply = queued?.reply ?? { text: "Hello from Urd." };
    if (reply.httpError !== undefined) {
      json(response, { error: { message: reply.httpError, type: "invalid_request_error" } }, 400);
      return;
    }
    const points = [...reply.text];
    const chunkSize = reply.chunkSize ?? 80;
    const id = `chatcmpl-${randomUUID()}`;
    let offset = 0;
    let argumentOffset = 0;
    const argumentPoints = [...JSON.stringify(reply.toolCall?.arguments ?? {})];
    let finished = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" });
    response.flushHeaders();
    response.once("close", () => {
      call.cancelled = !finished;
      if (timer !== undefined) {
        clearTimeout(timer);
        timers.delete(timer);
      }
    });

    function frame(delta: object, finishReason: string | null = null) {
      response.write(
        `data: ${JSON.stringify({
          id,
          object: "chat.completion.chunk",
          created: 1,
          model: body.model,
          choices: [{ index: 0, delta, finish_reason: finishReason }],
        })}\n\n`,
      );
    }
    function emitText() {
      const content = points.slice(offset, offset + chunkSize).join("");
      const onTextWrite = queued?.onTextWrite;
      const at = onTextWrite ? performance.timeOrigin + performance.now() : 0;
      frame({ content });
      onTextWrite?.(content, at);
      offset += chunkSize;
    }
    function emit() {
      if (timer !== undefined) timers.delete(timer);
      if (response.destroyed) return;
      if (offset < points.length) {
        emitText();
        if (reply.delayMs) {
          timer = setTimeout(emit, reply.delayMs);
          timers.add(timer);
          return;
        }
        while (offset < points.length) emitText();
      }
      while (reply.toolCall && argumentOffset < argumentPoints.length) {
        const first = argumentOffset === 0;
        const size = reply.streamToolArguments ? chunkSize : argumentPoints.length;
        const args = argumentPoints.slice(argumentOffset, argumentOffset + size).join("");
        argumentOffset += size;
        frame({
          tool_calls: [
            {
              index: 0,
              ...(first && { id: reply.toolCall.id, type: "function" }),
              function: { ...(first && { name: reply.toolCall.name }), arguments: args },
            },
          ],
        });
        if (reply.streamToolArguments && reply.delayMs) {
          timer = setTimeout(emit, reply.delayMs);
          timers.add(timer);
          return;
        }
      }
      frame({}, reply.toolCall ? "tool_calls" : "stop");
      if (reply.usage) {
        response.write(
          `data: ${JSON.stringify({
            id,
            object: "chat.completion.chunk",
            created: 1,
            model: body.model,
            choices: [],
            usage: {
              prompt_tokens: reply.usage.inputTokens,
              completion_tokens: reply.usage.outputTokens,
              total_tokens: reply.usage.inputTokens + reply.usage.outputTokens,
            },
          })}\n\n`,
        );
      }
      finished = true;
      response.end("data: [DONE]\n\n");
    }
    frame({ role: "assistant" });
    queued?.onRequest?.();
    if (queued?.gate) void queued.gate.then(emit);
    else emit();
  });

  return {
    origin: server.origin,
    calls,
    enqueue(
      reply: FixtureReply,
      matches?: (request: ModelRequest) => boolean,
      onTextWrite?: (content: string, at: number) => void,
    ) {
      replies.push({ reply, ...(matches && { matches }), ...(onTextWrite && { onTextWrite }) });
    },
    enqueueHeld(reply: FixtureReply, matches?: (request: ModelRequest) => boolean) {
      let release!: () => void;
      let onRequest!: () => void;
      const gate = new Promise<void>((resolve) => (release = resolve));
      const requested = new Promise<void>((resolve) => (onRequest = resolve));
      replies.push({ reply, ...(matches && { matches }), gate, onRequest });
      return { requested, release };
    },
    async install(urdOrigin: URL): Promise<ProviderConnection> {
      const connection = await requestJson<ProviderConnection>(
        new URL("/api/providers/custom", urdOrigin),
        "POST",
        {
          name: "Offline fixture",
          api: "openAIChatCompletions",
          endpoint: new URL("/v1/", server.origin).href,
          authentication: "none",
        },
      );
      await new ProviderClient(urdOrigin).refreshModels(connection.id);
      return connection;
    },
    async close() {
      for (const timer of timers) clearTimeout(timer);
      timers.clear();
      await server.close();
    },
  };
}

function isValidToolCall(toolCall: unknown) {
  if (toolCall === undefined) return true;
  if (typeof toolCall !== "object" || toolCall === null) return false;
  const record = toolCall as Record<string, unknown>;
  const id = record["id"];
  const name = record["name"];
  const callArguments = record["arguments"];
  if (typeof id !== "string" || id.trim() === "") return false;
  if (typeof name !== "string" || name.trim() === "") return false;
  if (typeof callArguments !== "object" || callArguments === null || Array.isArray(callArguments))
    return false;
  try {
    JSON.stringify(callArguments);
  } catch {
    return false;
  }
  return true;
}

function json(response: ServerResponse, body: unknown, status = 200) {
  response.writeHead(status, { "Content-Type": "application/json" });
  response.end(JSON.stringify(body));
}
