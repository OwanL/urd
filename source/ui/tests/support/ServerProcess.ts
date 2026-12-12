import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { access, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";

const assembly =
  process.env.URD_TEST_SERVER_ASSEMBLY ??
  fileURLToPath(
    new URL(
      "../../../tests/Urd.Backend.Tests/bin/Release/net10.0/Urd.Backend.Tests.dll",
      import.meta.url,
    ),
  );

export class ServerProcessNotStoppedError extends Error {
  constructor() {
    super("Owned server did not exit; data retained");
  }
}

// Owns only this child and any temporary data it creates. Termination is not a graceful shutdown test.
export class ServerProcess {
  readonly origin: URL;
  readonly pid: number;
  private readonly child: ChildProcessWithoutNullStreams;
  private readonly closed: Promise<void>;
  private readonly dataRoot: string;
  private readonly ownsDataRoot: boolean;

  private constructor(
    origin: URL,
    child: ChildProcessWithoutNullStreams,
    closed: Promise<void>,
    dataRoot: string,
    ownsDataRoot: boolean,
    pid: number,
  ) {
    this.origin = origin;
    this.pid = pid;
    this.child = child;
    this.closed = closed;
    this.dataRoot = dataRoot;
    this.ownsDataRoot = ownsDataRoot;
  }

  static async start(options: { dataRoot?: string } = {}): Promise<ServerProcess> {
    return (await ServerProcess.launch(options.dataRoot, false)).server;
  }

  static group() {
    let host: ReturnType<typeof ServerProcess.launch> | undefined;
    let pending = Promise.resolve();
    let lastId = 0;
    async function enqueue<T>(command: () => Promise<T>) {
      const result = pending.then(command);
      pending = result.then(
        () => {},
        () => {},
      );
      return result;
    }
    return {
      async start() {
        const id = ++lastId;
        const current = (host ??= ServerProcess.launch(undefined, true));
        const origin = await enqueue(async () => {
          const { server, next } = await current;
          return id === 1 ? server.origin : next(id);
        });
        return {
          origin,
          stop: () =>
            enqueue(async () => {
              await (await current).next(id, origin);
            }),
        };
      },
      async stop() {
        if (!host) return;
        const { server } = await host;
        const exited = server.child.exitCode !== null || server.child.signalCode !== null;
        await server.stop();
        if (exited) throw new Error("Server group exited unexpectedly");
      },
    };
  }

  private static async launch(root: string | undefined, grouped: boolean) {
    if (basename(assembly) !== "Urd.Backend.Tests.dll")
      throw new Error(
        "URD_TEST_SERVER_ASSEMBLY must point to Urd.Backend.Tests.dll, not the production server",
      );
    await access(assembly);
    const ownsDataRoot = root === undefined;
    const dataRoot = root ?? (await mkdtemp(join(tmpdir(), "urd-ui-integration-")));
    let child: ChildProcessWithoutNullStreams;
    const environment = Object.fromEntries(
      Object.entries(process.env).filter(([name]) => !name.toUpperCase().startsWith("URD_HOST_")),
    );
    try {
      child = spawn(
        process.env.DOTNET_HOST_PATH ?? "dotnet",
        grouped
          ? [assembly, "--test-server-group", dataRoot]
          : [assembly, "--data-root", dataRoot, "--port", "0", "--no-tray"],
        {
          stdio: "pipe",
          windowsHide: true,
          // Keep the fixture provider reachable without contacting the public pricing feed.
          env: {
            ...environment,
            https_proxy: "http://127.0.0.1:0",
            HTTPS_PROXY: "http://127.0.0.1:0",
            no_proxy: "127.0.0.1,localhost",
            NO_PROXY: "127.0.0.1,localhost",
          },
        },
      );
    } catch (error) {
      if (ownsDataRoot) await rm(dataRoot, { recursive: true, force: true });
      throw error;
    }

    const closed = new Promise<void>((resolve) => child.once("close", () => resolve()));
    const lines = createInterface({ input: child.stdout });
    let errors = "";
    child.stderr.setEncoding("utf8").on("data", (chunk: string) => {
      errors = (errors + chunk).slice(-8_192);
    });
    child.on("error", (error) => {
      errors = (errors + String(error)).slice(-8_192);
    });
    if (grouped) child.stdin.on("error", () => child.kill("SIGKILL"));
    else child.stdin.end();
    const next = (id: number, stopping?: URL) =>
      new Promise<URL>((resolve, reject) => {
        const timer = setTimeout(() => finish(new Error(`Server ${id} command timed out`)), 30_000);
        const onError = (error: Error) => finish(error);
        const onClose = (code: number | null, signal: NodeJS.Signals | null) =>
          finish(new Error(`Server exited before readiness (${code ?? signal})`));
        const onLine = (line: string) => {
          let ready: unknown;
          try {
            ready = JSON.parse(line);
          } catch {
            return;
          }
          if (
            typeof ready !== "object" ||
            ready === null ||
            !("event" in ready) ||
            ready.event !== (stopping ? "urd-stopped" : "urd-ready") ||
            (grouped && (!("id" in ready) || ready.id !== id))
          )
            return;
          if (stopping) return finish(undefined, stopping);
          try {
            if (!("origin" in ready) || typeof ready.origin !== "string")
              throw new Error("Readiness did not include an origin");
            const origin = new URL(ready.origin);
            if (
              origin.protocol !== "http:" ||
              origin.hostname !== "127.0.0.1" ||
              !origin.port ||
              origin.pathname !== "/" ||
              origin.search ||
              origin.hash ||
              origin.username ||
              origin.password
            )
              throw new Error(`Unexpected server origin: ${origin}`);
            finish(undefined, origin);
          } catch (error) {
            finish(error);
          }
        };
        function finish(error?: unknown, origin?: URL) {
          clearTimeout(timer);
          child.off("error", onError);
          child.off("close", onClose);
          lines.off("line", onLine);
          if (origin) resolve(origin);
          else reject(new Error(`${String(error)}\n${errors}`));
        }
        child.once("error", onError);
        child.once("close", onClose);
        lines.on("line", onLine);
        if (grouped) {
          if (child.exitCode !== null || child.signalCode !== null)
            onClose(child.exitCode, child.signalCode);
          else child.stdin.write(stopping ? `stop ${id}\n` : "start\n");
        }
      });
    try {
      const origin = await next(1);
      if (child.pid === undefined) throw new Error("Server process did not expose a PID");
      const server = new ServerProcess(origin, child, closed, dataRoot, ownsDataRoot, child.pid);
      return { server, next };
    } catch (error) {
      await ServerProcess.reap(child, closed);
      if (ownsDataRoot)
        await rm(dataRoot, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
      throw error;
    } finally {
      if (!grouped) lines.close();
    }
  }

  async stop(): Promise<void> {
    await ServerProcess.reap(this.child, this.closed);
    if (this.ownsDataRoot)
      await rm(this.dataRoot, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
  }

  private static async reap(
    child: ChildProcessWithoutNullStreams,
    closed: Promise<void>,
  ): Promise<void> {
    // Kill only our child; never remove its data until close confirms it has been reaped.
    if (child.exitCode === null && child.signalCode === null && child.pid !== undefined)
      child.kill("SIGKILL");
    let timer: ReturnType<typeof setTimeout> | undefined;
    try {
      await Promise.race([
        closed,
        new Promise<never>((_, reject) => {
          timer = setTimeout(() => reject(new ServerProcessNotStoppedError()), 10_000);
        }),
      ]);
    } finally {
      clearTimeout(timer);
    }
  }
}
