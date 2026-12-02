import { render } from "preact";
import "../../../base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { ReviewTurn } from "./ReviewTurn.tsx";
import "./preview.css";

render(
  <div class="review-surface">
    <div class="review-pane">
      <ChatFrame busy={false} waiting={false}>
        <ReviewTurn />
      </ChatFrame>
    </div>
  </div>,
  document.getElementById("app")!,
);
