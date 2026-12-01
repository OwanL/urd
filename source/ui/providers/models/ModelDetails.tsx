import type { ModelPickerOption } from "./ModelOptions.ts";

const priceFormat = new Intl.NumberFormat("en-US", {
  style: "currency",
  currency: "USD",
  minimumFractionDigits: 0,
  maximumFractionDigits: 6,
});

function Price({ value }: { value: number | null | undefined }) {
  if (value == null || !Number.isFinite(value) || value < 0)
    return (
      <span role="img" aria-label="Unknown">
        —
      </span>
    );
  return <>{value > 0 && value < 0.000001 ? "< $0.000001" : priceFormat.format(value)}/M</>;
}

export function ModelDetails({ model }: { model: ModelPickerOption }) {
  return (
    <dl>
      <div>
        <dt>Input</dt>
        <dd>
          <Price value={model.inputPrice} />
        </dd>
      </div>
      <div>
        <dt>Output</dt>
        <dd>
          <Price value={model.outputPrice} />
        </dd>
      </div>
      <div>
        <dt>Cache</dt>
        <dd>
          <Price value={model.cachePrice} />
        </dd>
      </div>
      <div>
        <dt>Images</dt>
        <dd>{model.supportsImages == null ? "Unknown" : model.supportsImages ? "Yes" : "No"}</dd>
      </div>
    </dl>
  );
}
