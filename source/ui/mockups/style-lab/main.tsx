import { render } from "preact";
import { useState } from "preact/hooks";
import "../../src/base.css";
import { startMotionPreference } from "../../src/preferences/MotionPreference.ts";
import { ProviderClient } from "../../src/providers/ProviderClient.ts";
import { Workspace } from "../../src/workspace/Workspace.tsx";
import { installPreviewServer } from "../session-fold/PreviewServer.ts";
import { sessions, type Turn } from "../session-fold/Scenario.ts";
import { ChatBackground } from "./backgrounds/ChatBackground.tsx";
import "./fjord.css";
import "./folio.css";
import "./relay.css";
import "./bloom.css";
import "./spine.css";
import "./offset.css";
import "./halo.css";
import "./dock.css";
import "./lab.css";

const layouts = ["Spine", "Offset", "Halo", "Dock"];
const illustrated = ["Fjord", "Folio", "Relay", "Bloom"];
const query = new URL(location.href).searchParams;
const requested = query.get("style");
const background = requested === "quiet" || requested === "ink";
const designs =
  query.get("set") === "illustrated" || illustrated.some((name) => name.toLowerCase() === requested)
    ? illustrated
    : layouts;
const styles = [...designs, "Current"];
const initial = styles.find((name) => name.toLowerCase() === requested) ?? designs[0]!;

function StyleBar() {
  const [selected, select] = useState(initial);
  function choose(name: string) {
    document.documentElement.dataset.style = name.toLowerCase();
    const next = new URL(location.href);
    if (designs === illustrated) next.searchParams.set("set", "illustrated");
    next.searchParams.set("style", name.toLowerCase());
    history.replaceState(null, "", next);
    select(name);
  }
  return (
    <header class="lab-bar">
      <span>Style lab</span>
      <div role="group" aria-label="Workspace design">
        {styles.map((name) => (
          <button
            key={name}
            type="button"
            data-swatch={name}
            aria-pressed={selected === name}
            onClick={() => choose(name)}
          >
            {name}
          </button>
        ))}
      </div>
      <button
        type="button"
        class="lab-reset"
        aria-label="Reset preview"
        title="Restore sample chats and clear preview drafts"
        onClick={() => location.reload()}
      >
        <svg
          aria-hidden="true"
          viewBox="0 0 20 20"
          width="16"
          height="16"
          fill="none"
          stroke="currentColor"
          stroke-width="1.6"
          stroke-linecap="round"
          stroke-linejoin="round"
        >
          <path d="M3 4v5h5M3.4 9a6.8 6.8 0 1 1 1.1 5" />
        </svg>
        <span>Reset</span>
      </button>
    </header>
  );
}

function turn(id: string, prompt: string, answer: string): Turn {
  return { id, prompt, answer, duration: "", startedAt: "", work: [] };
}

const sample = {
  id: "7c5a8a11-765d-4e45-a912-000000000003",
  title: "Keyboard shortcuts",
  turns: [
    turn(
      "switch",
      "How can I rearrange my chats without a mouse?",
      "Focus a tab, then hold Alt and Shift and press the left or right arrow. Each press moves the tab one place. The chat stays open while you move it.",
    ),
    turn(
      "draft",
      "What happens if I’m halfway through a reply?",
      "The draft stays with its chat. You can switch tabs, look something up and come back without losing what you typed.",
    ),
    turn(
      "focus",
      "Can we make it easier to tell which tab has focus?",
      "I’d give the focused tab a thin outline and keep the active tab filled. That way you can see where the keyboard will act without losing track of the conversation you’re reading.",
    ),
  ],
};

// The preview must never read or clear a real workspace's drafts, even on a reused port.
const drafts = new Map<string, string>();
const previewStorage: Storage = {
  get length() {
    return drafts.size;
  },
  getItem: (key) => drafts.get(key) ?? null,
  setItem: (key, value) => drafts.set(key, value),
  removeItem: (key) => drafts.delete(key),
  key: (index) => [...drafts.keys()][index] ?? null,
  clear: () => drafts.clear(),
};
Object.defineProperty(window, "sessionStorage", { value: previewStorage });
installPreviewServer({
  tabs: [
    sample,
    { ...sessions[0]!, title: "Scroll position" },
    { ...sessions[1]!, title: "Release review" },
  ],
});
document.documentElement.dataset.style = background ? requested : initial.toLowerCase();
startMotionPreference();
render(
  <>
    {!background && <StyleBar />}
    <Workspace providerClient={new ProviderClient(new URL(location.href))} />
    {background && <ChatBackground design={requested} />}
  </>,
  document.getElementById("app")!,
);
