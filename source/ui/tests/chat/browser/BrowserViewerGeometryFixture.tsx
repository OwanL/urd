import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import { SessionClient } from "../../../src/sessions/SessionClient.ts";
import { UserQuestions } from "../../../src/chat/ask-user/UserQuestions.tsx";
import { BrowserViewer } from "../../../src/chat/browser/BrowserViewer.tsx";
import {
  BrowserPageStream,
  type BrowserPageStreamHandlers,
} from "../../../src/chat/browser/BrowserPageStream.ts";
import "../../../src/base.css";
import "../../../src/chat/chat.css";
import "../../../src/chat/transcript/transcript.css";
import { FixtureComposer } from "../composer/FixtureComposer.tsx";

function fixturePages() {
  const hash = location.hash;
  if (hash === "#no-pages") return [];
  if (hash.startsWith("#login-prompt")) {
    const kind = hash.startsWith("#login-prompt-save") ? "save" : "fill";
    const targetOrigin = kind === "save" ? "https://target.example" : "http://target.example:8080";
    const staleOrigins: Record<string, string> = {
      "#login-prompt-stale": "http://stale.example:8080",
      "#login-prompt-http-wrong-port": "http://target.example:8081",
      "#login-prompt-http-wrong-scheme": "https://target.example:8080",
    };
    return [
      {
        id: "first",
        ownerId: "owner",
        title: "Example",
        url: "https://example.com",
        active: true,
      },
      {
        id: "target",
        ownerId: "owner",
        title: "Target",
        url: hash === "#login-prompt-save" ? "https://redirect.example" : `${targetOrigin}/path`,
        active: false,
        loginPrompt:
          hash === "#login-prompt-save-before"
            ? null
            : { id: "prompt-1", kind, origin: staleOrigins[hash] ?? targetOrigin },
      },
    ];
  }
  const pages = [
    {
      id: "page",
      ownerId: "owner",
      title: "Example",
      url: hash === "#saved-login-http" ? "http://example.com:8080/path" : "https://example.com",
      active: true,
    },
  ];
  if (hash === "#multiple-pages" || hash === "#saved-login-tabs")
    pages.push({
      id: "second",
      ownerId: "owner",
      title: "Second page",
      url: "https://second.example",
      active: false,
    });
  if (hash === "#saved-login-tabs")
    pages.push({
      id: "third",
      ownerId: "owner",
      title: "Third page with a very long title",
      url: "https://third.example",
      active: false,
    });
  return pages;
}

const client = new SessionClient(new URL(location.origin));
window.fetch = async (input, init) => {
  if (String(input).endsWith("/user-questions"))
    return Response.json([
      {
        id: "question",
        askingSessionId: "owner",
        question: "Keep the page open?",
        answers: ["Yes"],
        background: false,
        context: null,
        sourceTitle: null,
      },
    ]);
  if (String(input).endsWith("/login")) {
    const request = {
      url: String(input),
      method: init?.method,
      body: JSON.parse(String(init?.body)),
    };
    const fixture = window as unknown as { loginRequests: unknown[]; loginRequest: unknown };
    fixture.loginRequests ??= [];
    fixture.loginRequests.push(request);
    fixture.loginRequest = request;
    const action = (request.body as { action: string }).action;
    return Response.json({
      status: action === "dismiss-prompt" ? "dismissed" : action === "fill" ? "filled" : "saved",
    });
  }
  if (String(input).endsWith("/browser"))
    return Response.json({
      savedLogins:
        location.hash.startsWith("#saved-login") || location.hash.startsWith("#login-prompt"),
      pages: fixturePages(),
    });
  return new Response(null, { status: 404 });
};

// Every viewer uses the same 16:9 frame. Encode it once, not on every tab switch.
const frame = new Promise<Blob>((resolve) => {
  const image = document.createElement("canvas");
  image.width = 1280;
  image.height = 720;
  image.getContext("2d")!.fillRect(0, 0, image.width, image.height);
  image.toBlob((blob) => resolve(blob!));
});

BrowserPageStream.prototype.send = () => true;
BrowserPageStream.prototype.close = () => {};
BrowserPageStream.prototype.open = function () {
  const handlers = (this as unknown as { handlers: BrowserPageStreamHandlers }).handlers;
  handlers.stateChange("open", null);
  void frame.then((image) => handlers.frame(image));
};

function Fixture() {
  const [browserRefresh, setBrowserRefresh] = useState(0);
  useEffect(() => {
    const refresh = () => setBrowserRefresh((count) => count + 1);
    window.addEventListener("hashchange", refresh);
    return () => window.removeEventListener("hashchange", refresh);
  }, []);

  return (
    <div style={{ display: "flex", height: "100%" }}>
      <div class="chat-view">
        <BrowserViewer
          sessionId="session"
          active
          visible
          refresh={0}
          browserRefresh={browserRefresh}
          onReturnToQuestion={undefined}
        >
          {(launcher) => (
            <>
              <div class="transcript-area">
                <div class="transcript" />
              </div>
              {new URLSearchParams(location.search).has("question") && (
                <UserQuestions client={client} sessionId="session" connected notice="question" />
              )}
              <FixtureComposer browserLauncher={launcher} />
            </>
          )}
        </BrowserViewer>
      </div>
    </div>
  );
}

function resetFixture() {
  render(null, document.body);
  render(<Fixture />, document.body);
}

(window as unknown as { resetGeometryFixture: () => void }).resetGeometryFixture = resetFixture;
resetFixture();
