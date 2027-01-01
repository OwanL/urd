interface TableColumnGroup {
  widths: number[] | null;
  tables: Set<HTMLTableElement>;
}

const viewports = new WeakMap<Element, Map<string, TableColumnGroup>>();

function applyColumnWidths(table: HTMLTableElement, widths: readonly number[]) {
  const header = table.rows[0];
  if (!header || header.cells.length !== widths.length) return;

  table.style.tableLayout = "fixed";
  for (const [index, cell] of [...header.cells].entries())
    cell.style.width = `${widths[index]! * 100}%`;
}

function freezeColumns(table: HTMLTableElement, group: TableColumnGroup) {
  // A second body row proves that the first data row is complete.
  if (table.rows.length < 3) return;
  const header = table.rows[0];
  if (!header?.cells.length) return;

  const widths = Array.from(header.cells, (cell) => cell.getBoundingClientRect().width);
  const total = widths.reduce((sum, width) => sum + width, 0);
  if (!Number.isFinite(total) || total <= 0) return;

  group.widths = widths.map((width) => width / total);
  for (const part of group.tables) applyColumnWidths(part, group.widths);
}

export function streamingTableColumnsRef(
  active: boolean,
  tableKey: string,
): (table: HTMLTableElement | null) => void | (() => void) {
  return (table) => {
    if (!table) return;
    if (table.dataset.continuesBefore === "true" || table.dataset.continuesAfter === "true") return;

    const viewport = table.closest(".transcript-scrollport");
    if (!viewport) return;
    const current = viewports.get(viewport);
    const known = current?.get(tableKey);
    if (!known && !active) return;
    const groups = current ?? new Map<string, TableColumnGroup>();
    if (!current) viewports.set(viewport, groups);
    const group: TableColumnGroup = known ?? { widths: null, tables: new Set() };
    if (!known) groups.set(tableKey, group);
    group.tables.add(table);
    // Reserve the same minimum as split tables before measuring the first row.
    table.style.minWidth = "calc(6em * var(--table-columns, 1))";
    if (group.widths) applyColumnWidths(table, group.widths);
    else if (active) freezeColumns(table, group);

    return () => {
      group.tables.delete(table);
      // Staging can replace the entire table in the same render pass.
      queueMicrotask(() => {
        if (!group.tables.size && groups.get(tableKey) === group) groups.delete(tableKey);
      });
    };
  };
}
