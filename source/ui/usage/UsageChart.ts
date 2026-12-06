import {
  Chart,
  Filler,
  LineController,
  LineElement,
  PointElement,
  LinearScale,
  Tooltip,
} from "chart.js";

Chart.register(Filler, LineController, LineElement, PointElement, LinearScale, Tooltip);

export { Chart };
