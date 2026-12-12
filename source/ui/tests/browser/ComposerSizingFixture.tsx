import { render } from "preact";
import "../../base.css";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import { FixtureComposer } from "./FixtureComposer.tsx";

const root = document.createElement("main");
document.body.append(root);
document.head.insertAdjacentHTML(
  "beforeend",
  `<style>
    * { box-sizing: border-box; }
    body { margin: 0; font: 14px sans-serif; }
    main { height: 100dvh; width: 100%; display: flex; flex-direction: column; justify-content: flex-end; }
  </style>`,
);

startMotionPreference();
render(<FixtureComposer />, root);
