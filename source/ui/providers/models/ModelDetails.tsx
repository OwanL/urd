import { HoverPopover } from "../../controls/HoverPopover.tsx";
import type { ModelPickerOption } from "./ModelPicker.tsx";

const priceFormat = new Intl.NumberFormat("en-US", {
  style: "currency",
  currency: "USD",
  maximumFractionDigits: 6,
});

function formatPrice(price: number | null): string {
  if (price === null || !Number.isFinite(price) || price < 0) return "Unknown";
  if (price > 0 && price < 0.000001) return "< $0.000001";
  return priceFormat.format(price);
}

export function ModelDetails({
  model,
  tabIndex,
  enabled,
}: {
  model: ModelPickerOption;
  tabIndex: number;
  enabled: boolean;
}) {
  return (
    <HoverPopover
      label={`Details for ${model.modelLabel}, ${model.providerLabel}`}
      surfaceLabel={`${model.modelLabel} details`}
      class="model-picker-info"
      surfaceClass="model-picker-details"
      tabIndex={tabIndex}
      enabled={enabled}
      content={<DetailsContent model={model} />}
    >
      <svg
        class="icon"
        width="16"
        height="16"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        stroke-width="1.65"
        stroke-linecap="round"
        aria-hidden="true"
        focusable="false"
      >
        <circle cx="12" cy="12" r="9" />
        <path d="M12 11v5m0-8h.01" />
      </svg>
    </HoverPopover>
  );
}

function DetailsContent({ model }: { model: ModelPickerOption }) {
  return (
    <>
      <div class="model-picker-details-name">{model.modelLabel}</div>
      <div class="model-picker-details-id">
        {model.providerLabel} · {model.modelId}
      </div>
      <div class="model-picker-details-caption">Reference API prices / 1M tokens</div>
      <dl>
        <dt>Input</dt>
        <dd>{formatPrice(model.inputPrice)}</dd>
        <dt>Output</dt>
        <dd>{formatPrice(model.outputPrice)}</dd>
        <dt>Source</dt>
        <dd>
          {model.priceSource || "Unknown"}
          {model.priceSource && model.priceCapturedAt && ` (${model.priceCapturedAt.slice(0, 10)})`}
        </dd>
        <dt>Image input</dt>
        <dd>{model.supportsImages ? "Supported" : "Not supported"}</dd>
      </dl>
    </>
  );
}
