import type { JSX, TargetedKeyboardEvent } from "preact";
import {
  useContext,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover, scrollOptionIntoView } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { PreferencesContext } from "../../preferences/usePreferences.ts";
import type { ModelIdentity } from "../../preferences/PreferencesClient.ts";
import { ModelDetails } from "./ModelDetails.tsx";
import type { ModelPickerOption } from "./ModelOptions.ts";
import { olderModelKeys, sortModelPickerOptions } from "./ModelPickerOrder.ts";
import "../../controls/selector.css";
import "./model-picker.css";

export type { ModelPickerOption } from "./ModelOptions.ts";

interface ModelPickerProps {
  models: readonly ModelPickerOption[];
  modelKey: string | null;
  modelLabel: string;
  ariaLabel?: string;
  onModelChange: (key: string) => void;
  loadingModels?: boolean;
  refreshingModels?: boolean;
  modelsError?: string | null;
  onRetryModels?: (() => void) | undefined;
  tooltipOnlyWhenTruncated?: boolean;
  disabled: boolean;
}

interface ModelContext {
  key: string;
  anchor: { current: HTMLDivElement };
}

interface ModelDetailsTarget extends ModelContext {
  fromHover: boolean;
}

export function ModelPicker({
  models,
  modelKey,
  modelLabel,
  ariaLabel,
  onModelChange,
  loadingModels,
  refreshingModels,
  modelsError,
  onRetryModels,
  tooltipOnlyWhenTruncated = false,
  disabled,
}: ModelPickerProps) {
  const id = useId();
  const preferences = useContext(PreferencesContext);
  const hiddenIdentities = preferences?.preferences?.hiddenModels;
  const hiddenKeys = useMemo(
    () => new Set(hiddenIdentities?.map(hiddenModelKey)),
    [hiddenIdentities],
  );
  const trigger = useRef<HTMLButtonElement>(null);
  const label = useRef<HTMLSpanElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const activeRow = useRef<HTMLDivElement>(null);
  const hideAction = useRef<HTMLButtonElement>(null);
  const rows = useRef(new Map<string, HTMLDivElement>());
  const hoveredRow = useRef<ModelContext | null>(null);
  const enterTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const closeTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const touchTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const suppressClick = useRef(false);
  const touchStart = useRef<{ x: number; y: number } | null>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [activeKey, setActiveKey] = useState<string | null>(null);
  const [context, setContext] = useState<ModelContext | null>(null);
  const [details, setDetails] = useState<ModelDetailsTarget | null>(null);
  const [showOlder, setShowOlder] = useState(false);
  const [showHidden, setShowHidden] = useState(false);
  const [saveFailed, setSaveFailed] = useState(false);
  const expanded = open && !disabled;
  const explicitDetails = details !== null && !details.fromHover;

  const orderedModels = useMemo(
    () => (expanded ? sortModelPickerOptions(models) : []),
    [expanded, models],
  );
  const { visibleModels, hiddenModels } = useMemo(() => {
    const visibleModels: ModelPickerOption[] = [];
    const hiddenModels: ModelPickerOption[] = [];
    for (const model of orderedModels) {
      (hiddenKeys.has(hiddenModelKey(model)) ? hiddenModels : visibleModels).push(model);
    }
    return { visibleModels, hiddenModels };
  }, [hiddenKeys, orderedModels]);
  const term = query.trim().toLocaleLowerCase();
  const { mainResults, olderResults, hiddenResults } = useMemo(() => {
    if (term) {
      const matches = (model: ModelPickerOption) =>
        `${model.modelLabel} ${model.providerLabel} ${model.modelId}`
          .toLocaleLowerCase()
          .includes(term);
      return {
        mainResults: visibleModels.filter(matches),
        olderResults: [],
        hiddenResults: hiddenModels.filter(matches),
      };
    }
    const olderKeys = olderModelKeys(visibleModels, modelKey);
    return {
      mainResults: visibleModels.filter((model) => !olderKeys.has(model.key)),
      olderResults: visibleModels.filter((model) => olderKeys.has(model.key)),
      hiddenResults: hiddenModels,
    };
  }, [term, visibleModels, hiddenModels, modelKey]);
  const olderExpanded = showOlder && olderResults.length > 0;
  const options = useMemo(
    () => (olderExpanded ? [...mainResults, ...olderResults] : mainResults),
    [mainResults, olderExpanded, olderResults],
  );
  const keyedActiveIndex = options.findIndex((model) => model.key === activeKey);
  const activeIndex = keyedActiveIndex >= 0 ? keyedActiveIndex : term && options.length ? 0 : -1;
  const activeModel = options[activeIndex];
  const activeIsOlder = activeIndex >= mainResults.length;
  const contextModel = context
    ? [...options, ...hiddenResults].find((model) => model.key === context.key)
    : undefined;
  const contextModelHidden = contextModel ? hiddenKeys.has(hiddenModelKey(contextModel)) : false;
  const contextModelSelected = !contextModelHidden && contextModel?.key === modelKey;
  const canChangeVisibility = preferences?.loaded && !preferences.pending && !contextModelSelected;
  const detailsModel = details
    ? [...options, ...hiddenResults].find((model) => model.key === details.key)
    : undefined;
  const selectedModel = models.find((model) => model.key === modelKey);
  const sameLabelModels = selectedModel
    ? models.filter(
        (model) => model.key !== selectedModel.key && model.modelLabel === selectedModel.modelLabel,
      )
    : [];
  const selectionQualifier =
    selectedModel && sameLabelModels.length
      ? sameLabelModels.some((model) => model.providerLabel === selectedModel.providerLabel)
        ? selectedModel.modelId
        : selectedModel.providerLabel
      : null;
  const triggerLabel = selectionQualifier ? `${modelLabel} · ${selectionQualifier}` : modelLabel;

  function close(returnFocus: boolean) {
    clearTimeout(touchTimer.current);
    clearDetails();
    setContext(null);
    setOpen(false);
    if (returnFocus) trigger.current?.focus({ preventScroll: true });
  }

  function show() {
    if (disabled) return;
    clearDetails();
    setQuery("");
    setActiveKey(modelKey);
    setContext(null);
    setShowOlder(false);
    setShowHidden(false);
    setSaveFailed(false);
    setOpen(true);
  }

  function choose(key: string) {
    if (disabled) return;
    close(true);
    onModelChange(key);
  }

  function showContext(model: ModelPickerOption, row: HTMLDivElement) {
    clearDetails();
    if (!hiddenKeys.has(hiddenModelKey(model))) setActiveKey(model.key);
    setContext({ key: model.key, anchor: { current: row } });
  }

  function closeContext(returnFocus: boolean) {
    setContext(null);
    if (returnFocus) search.current?.focus({ preventScroll: true });
  }

  function clearDetails() {
    hoveredRow.current = null;
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    setDetails(null);
  }

  function reveal(model: ModelPickerOption, row: HTMLDivElement) {
    hoveredRow.current = null;
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    setDetails({ key: model.key, anchor: { current: row }, fromHover: false });
  }

  function scheduleHover() {
    clearTimeout(enterTimer.current);
    const target = hoveredRow.current;
    if (target)
      enterTimer.current = setTimeout(() => setDetails({ ...target, fromHover: true }), 300);
  }

  function hoverRow(model: ModelPickerOption, row: HTMLDivElement) {
    if (hoveredRow.current?.anchor.current === row) return;
    if (explicitDetails) setDetails(null);
    clearTimeout(closeTimer.current);
    hoveredRow.current = { key: model.key, anchor: { current: row } };
    scheduleHover();
  }

  function scrollRows() {
    if (details?.fromHover) setDetails(null);
    scheduleHover();
  }

  function closeDetailsSoon() {
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    closeTimer.current = setTimeout(() => {
      const focused = document.activeElement;
      if (
        details?.anchor.current === focused ||
        document.getElementById(`${id}-details`)?.contains(focused)
      )
        return;
      setDetails(null);
    }, 220);
  }

  function rowEvents(model: ModelPickerOption, hidden: boolean): JSX.IntrinsicElements["div"] {
    return {
      ref: (row) => {
        if (row) rows.current.set(model.key, row);
        else rows.current.delete(model.key);
      },
      tabIndex: hidden ? 0 : -1,
      onFocus: (event) => {
        if (!context) reveal(model, event.currentTarget);
      },
      onPointerEnter: (event) => {
        // Scrolling a keyboard-active row into view can move another row under a still pointer.
        if (event.pointerType === "touch" || context || explicitDetails) return;
        hoverRow(model, event.currentTarget);
      },
      onPointerMove: (event) => {
        if (event.pointerType === "touch" && touchStart.current) {
          if (
            Math.hypot(event.clientX - touchStart.current.x, event.clientY - touchStart.current.y) >
            10
          )
            clearTimeout(touchTimer.current);
        } else if (event.pointerType !== "touch" && !context) {
          if (explicitDetails) hoverRow(model, event.currentTarget);
          if (!hidden) setActiveKey(model.key);
        }
      },
      onWheel: explicitDetails ? (event) => hoverRow(model, event.currentTarget) : undefined,
      onPointerLeave: () => {
        clearTimeout(touchTimer.current);
        if (!hoveredRow.current) return;
        hoveredRow.current = null;
        closeDetailsSoon();
      },
      onPointerDown: (event) => {
        suppressClick.current = false;
        if (event.pointerType === "mouse" && event.button === 0) event.preventDefault();
        if (event.pointerType !== "touch") return;
        touchStart.current = { x: event.clientX, y: event.clientY };
        const row = event.currentTarget;
        touchTimer.current = setTimeout(() => {
          suppressClick.current = true;
          showContext(model, row);
        }, 500);
      },
      onPointerUp: () => clearTimeout(touchTimer.current),
      onPointerCancel: () => clearTimeout(touchTimer.current),
      onContextMenu: (event) => {
        event.preventDefault();
        clearTimeout(touchTimer.current);
        showContext(model, event.currentTarget);
      },
      onKeyDown: (event) => {
        if (event.key !== "ContextMenu" && !(event.key === "F10" && event.shiftKey)) return;
        event.preventDefault();
        event.stopPropagation();
        showContext(model, event.currentTarget);
      },
      onClick: () => {
        if (suppressClick.current) {
          suppressClick.current = false;
          return;
        }
        if (!hidden) choose(model.key);
      },
    };
  }

  useLayoutEffect(() => {
    if (!details) return;
    const escape = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      event.stopPropagation();
      clearDetails();
    };
    window.addEventListener("keydown", escape, true);
    return () => window.removeEventListener("keydown", escape, true);
  }, [details]);

  useEffect(
    () => () => {
      clearTimeout(enterTimer.current);
      clearTimeout(closeTimer.current);
      clearTimeout(touchTimer.current);
    },
    [],
  );

  function optionRow(model: ModelPickerOption, index: number) {
    const active = index === activeIndex;
    const selected = model.key === modelKey;
    const visibleIdentity = `${model.modelLabel} ${model.providerLabel}`;
    const showModelId =
      term &&
      !visibleIdentity.toLocaleLowerCase().includes(term) &&
      model.modelId.toLocaleLowerCase().includes(term);
    return (
      <div
        key={model.key}
        id={`${id}-option-${index}`}
        class={`model-picker-row model-picker-option${active ? " is-active" : ""}`}
        role="option"
        aria-selected={selected}
        aria-label={`${model.modelLabel}, ${model.providerLabel}/${model.modelId}`}
        {...rowEvents(model, false)}
        ref={(row) => {
          if (row) rows.current.set(model.key, row);
          else rows.current.delete(model.key);
          if (active) activeRow.current = row;
        }}
      >
        <span class="model-picker-selection" aria-hidden="true">
          {selected && <Icon name="check" />}
        </span>
        <span class="model-picker-option-identity">
          <span class="model-picker-label">{model.modelLabel}</span>
          {showModelId && <span class="model-picker-model-id">{model.modelId}</span>}
        </span>
        <span class="model-picker-provider">{model.providerLabel}</span>
      </div>
    );
  }

  function navigate(event: TargetedKeyboardEvent<HTMLInputElement>) {
    if (event.isComposing || event.keyCode === 229) return;
    if (event.key === "ContextMenu" || (event.key === "F10" && event.shiftKey)) {
      event.preventDefault();
      event.stopPropagation();
      if (activeModel && activeRow.current) showContext(activeModel, activeRow.current);
      return;
    }
    if (event.key === "Enter") {
      event.preventDefault();
      if (activeModel) choose(activeModel.key);
      return;
    }
    if (event.key === "Home" || event.key === "End") {
      event.preventDefault();
      const next = event.key === "Home" ? options[0] : options.at(-1);
      if (next) {
        setActiveKey(next.key);
        const row = rows.current.get(next.key);
        if (row) reveal(next, row);
      }
      return;
    }
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    event.preventDefault();
    if (!options.length) return;
    const direction = event.key === "ArrowDown" ? 1 : -1;
    const next =
      activeIndex < 0
        ? direction > 0
          ? 0
          : options.length - 1
        : (activeIndex + direction + options.length) % options.length;
    const model = options[next]!;
    setActiveKey(model.key);
    const row = rows.current.get(model.key);
    if (row) reveal(model, row);
  }

  useEffect(() => {
    if (!disabled) return;
    clearTimeout(touchTimer.current);
    clearDetails();
    setContext(null);
    setOpen(false);
  }, [disabled]);

  useLayoutEffect(() => {
    if (!expanded || !activeModel) return;
    if (activeIsOlder) scrollOlderOptionIntoView(activeRow.current);
    else scrollOptionIntoView(activeRow.current);
  }, [expanded, activeModel, activeIsOlder]);

  useLayoutEffect(() => {
    if (!expanded || !context || (contextModel && context.anchor.current.isConnected)) return;
    setContext(null);
    search.current?.focus({ preventScroll: true });
  }, [expanded, context, contextModel, hiddenKeys]);

  useLayoutEffect(() => {
    if (details && (!detailsModel || !details.anchor.current.isConnected)) clearDetails();
  }, [details, detailsModel, hiddenKeys]);

  return (
    <div class="model-picker">
      <Tooltip
        content={
          tooltipOnlyWhenTruncated || !selectedModel
            ? triggerLabel
            : `${selectedModel.providerLabel} · ${selectedModel.modelLabel}`
        }
        disabled={expanded}
        canOpen={() => {
          if (!tooltipOnlyWhenTruncated) return true;
          const element = label.current;
          return element !== null && element.scrollWidth > element.clientWidth;
        }}
      >
        <button
          class="selector model-picker-trigger"
          type="button"
          ref={trigger}
          disabled={disabled}
          aria-label={ariaLabel ?? `Model: ${triggerLabel}`}
          aria-haspopup="dialog"
          aria-expanded={expanded}
          aria-controls={expanded ? `${id}-popover` : undefined}
          onClick={() => (expanded ? close(false) : show())}
          onKeyDown={(event) => {
            if (event.key === "ArrowDown" || event.key === "ArrowUp") {
              event.preventDefault();
              show();
            }
          }}
        >
          <span class="model-picker-label" ref={label}>
            {triggerLabel}
          </span>
          <Icon name="chevron" />
        </button>
      </Tooltip>
      {expanded && (
        <Popover
          anchor={trigger}
          initialFocus={search}
          onClose={() => close(false)}
          placement="above"
          class="model-picker-popover"
          id={`${id}-popover`}
          label="Choose model"
        >
          <div class="model-picker-search-row">
            <Icon name="search" />
            <input
              class="model-picker-search"
              ref={search}
              type="search"
              placeholder="Search models"
              aria-label="Search models"
              aria-description="Arrow keys show details. Right-click or press Shift+F10 for actions; touch and hold for actions."
              role="combobox"
              list={undefined}
              aria-autocomplete="list"
              autoComplete="off"
              spellcheck={false}
              aria-expanded="true"
              aria-controls={`${id}-options`}
              aria-activedescendant={activeModel ? `${id}-option-${activeIndex}` : undefined}
              aria-describedby={detailsModel ? `${id}-details` : undefined}
              value={query}
              onInput={(event) => {
                clearDetails();
                setQuery(event.currentTarget.value);
                setShowOlder(false);
                setShowHidden(false);
                setActiveKey(null);
              }}
              onKeyDown={navigate}
            />
          </div>
          <div
            class="model-picker-options"
            id={`${id}-options`}
            role="listbox"
            aria-label="Models"
            onScroll={scrollRows}
            aria-owns={olderExpanded ? `${id}-older` : undefined}
          >
            {mainResults.map(optionRow)}
          </div>
          {olderResults.length > 0 && (
            <button
              class="model-picker-disclosure"
              type="button"
              id={`${id}-older-disclosure`}
              aria-expanded={olderExpanded}
              aria-controls={olderExpanded ? `${id}-older` : undefined}
              onClick={() => {
                clearDetails();
                setShowOlder(!olderExpanded);
                if (olderExpanded) {
                  if (activeIsOlder) setActiveKey(null);
                } else {
                  setActiveKey(olderResults[0]!.key);
                  search.current?.focus({ preventScroll: true });
                }
              }}
            >
              <Icon name="chevron" />
              Older versions ({olderResults.length})
            </button>
          )}
          {olderExpanded && (
            <div
              class="model-picker-older"
              id={`${id}-older`}
              role="group"
              onScroll={scrollRows}
              aria-labelledby={`${id}-older-disclosure`}
            >
              {olderResults.map((model, index) => optionRow(model, mainResults.length + index))}
            </div>
          )}
          {!options.length && (!term || !hiddenResults.length) && (!modelsError || term) && (
            <div class="model-picker-empty" role="status">
              {term
                ? "No models match your search"
                : refreshingModels
                  ? "Refreshing models…"
                  : loadingModels
                    ? "Loading models…"
                    : hiddenModels.length
                      ? "No visible models"
                      : "No models available"}
            </div>
          )}
          {hiddenResults.length > 0 && (
            <>
              {term ? (
                <div class="model-picker-hidden-heading">
                  Hidden models ({hiddenResults.length})
                </div>
              ) : (
                <button
                  class="model-picker-disclosure"
                  type="button"
                  aria-expanded={showHidden}
                  aria-controls={showHidden ? `${id}-hidden` : undefined}
                  onClick={() => setShowHidden(!showHidden)}
                >
                  <Icon name="chevron" />
                  Hidden models ({hiddenResults.length})
                </button>
              )}
              {(term || showHidden) && (
                <ul
                  class="model-picker-hidden"
                  id={`${id}-hidden`}
                  aria-label="Hidden models"
                  onScroll={scrollRows}
                >
                  {hiddenResults.map((model) => {
                    const visibleIdentity = `${model.modelLabel} ${model.providerLabel}`;
                    const showModelId =
                      term &&
                      !visibleIdentity.toLocaleLowerCase().includes(term) &&
                      model.modelId.toLocaleLowerCase().includes(term);
                    return (
                      <li key={model.key}>
                        <div
                          class={`model-picker-row model-picker-hidden-row${
                            details?.key === model.key || context?.key === model.key
                              ? " is-active"
                              : ""
                          }`}
                          role="group"
                          aria-label={`${model.modelLabel}, ${model.providerLabel}/${model.modelId}`}
                          aria-description="Press Shift+F10 for actions."
                          aria-describedby={
                            details?.key === model.key ? `${id}-details` : undefined
                          }
                          {...rowEvents(model, true)}
                        >
                          <span class="model-picker-selection" aria-hidden="true" />
                          <span class="model-picker-option-identity">
                            <span class="model-picker-label">{model.modelLabel}</span>
                            {showModelId && (
                              <span class="model-picker-model-id">{model.modelId}</span>
                            )}
                          </span>
                          <span class="model-picker-provider">{model.providerLabel}</span>
                        </div>
                      </li>
                    );
                  })}
                </ul>
              )}
            </>
          )}
          {saveFailed && (
            <div class="model-picker-save-error" role="status">
              Could not save hidden models.
            </div>
          )}
          {(modelsError || (refreshingModels && options.length > 0)) && (
            <div class="model-picker-footer">
              <div class="model-picker-feedback">
                {refreshingModels && (
                  <div class="model-picker-refreshing" role="status">
                    Refreshing models…
                  </div>
                )}
                {modelsError && (
                  <div class="model-picker-error" role="status">
                    {modelsError}
                  </div>
                )}
              </div>
              {onRetryModels && (
                <button
                  class="model-picker-retry"
                  type="button"
                  aria-label="Retry loading models"
                  onClick={onRetryModels}
                >
                  <Icon name="refresh" />
                  Retry
                </button>
              )}
            </div>
          )}
          {details && detailsModel && (
            <Popover
              anchor={details.anchor}
              id={`${id}-details`}
              placement="diagonal"
              label={`${detailsModel.modelLabel} details`}
              class="model-picker-details"
              autoFocus={false}
              onClose={clearDetails}
            >
              <div
                class="model-picker-details-hover"
                onPointerEnter={() => {
                  clearTimeout(enterTimer.current);
                  clearTimeout(closeTimer.current);
                }}
                onPointerLeave={closeDetailsSoon}
              >
                <div class="model-picker-details-content">
                  <ModelDetails model={detailsModel} />
                </div>
              </div>
            </Popover>
          )}
          {context && contextModel && (
            <Popover
              anchor={context.anchor}
              initialFocus={hideAction}
              role="menu"
              label={`Actions for ${contextModel.modelLabel}`}
              class="model-picker-menu"
              onClose={closeContext}
            >
              <button
                ref={hideAction}
                class="model-picker-hide"
                type="button"
                role="menuitem"
                onClick={() => {
                  const row = context.anchor.current;
                  setContext(null);
                  search.current?.focus({ preventScroll: true });
                  reveal(contextModel, row);
                }}
              >
                Details
              </button>
              <button
                class="model-picker-hide"
                type="button"
                role="menuitem"
                aria-disabled={!canChangeVisibility}
                aria-description={contextModelSelected ? "Selected model" : undefined}
                onClick={() => {
                  if (!canChangeVisibility || !preferences) return;
                  closeContext(true);
                  setSaveFailed(false);
                  void preferences
                    .saveHiddenModels([contextModel], !contextModelHidden)
                    .then((saved) => {
                      if (!saved) setSaveFailed(true);
                    });
                }}
              >
                {contextModelHidden ? "Unhide" : "Hide model"}
              </button>
            </Popover>
          )}
        </Popover>
      )}
    </div>
  );
}

// Keep keyboard scrolling inside the older section, not the surrounding popover or chat.
function scrollOlderOptionIntoView(option: HTMLDivElement | null) {
  const older = option?.parentElement;
  if (!option || !older) return;
  const row = option.getBoundingClientRect();
  const bounds = older.getBoundingClientRect();
  if (row.top < bounds.top) older.scrollTop -= bounds.top - row.top;
  else if (row.bottom > bounds.bottom) older.scrollTop += row.bottom - bounds.bottom;
}

function hiddenModelKey({ connectionId, modelId }: ModelIdentity): string {
  return JSON.stringify([connectionId, modelId]);
}
