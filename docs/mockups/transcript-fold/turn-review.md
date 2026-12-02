# Work disclosures at scale

Three ways to inspect the same **finished** turn. The small **Compare** bar belongs to the mockup, not to the chat. There is no working state or playback. At rest the root URL shows only the trigger and answer; selecting a design opens it for comparison.

| Design | What opening it reveals | Try it |
| --- | --- | --- |
| Inline log (`#inline`) | A short chronological window above the answer, starting at the latest entries. | Jump to the failure, open its command output, then go to the last line. |
| Phase outline (`#outline`) | Four phases with counts and outcomes. Selecting a phase **replaces** the outline with its entries, rather than nesting accordions. | Select **Replay older history**. Its page starts at the failure. **Phases** returns to the outline. |
| Inspector (`#inspector`) | A dedicated, searchable log beside the chat. On narrow screens it occupies a separate modal view. | Search `#3718` or select **Failures only**. Close or press Escape to return to the trigger. Reopening the inspector restores its query, page, selected entry and line jump for this session. |

The [fixture](../../../source/ui/tests/mockups/turn-review/Trace.ts) represents 4,096 entries, including a failed command (#3718) with 50,000 lines. The numbers correspond to navigable data, not placeholder badges. Closing the work view unmounts it. The views render at most 6 or 24 entry rows at once; raw output is generated only for the selected 80-line page. Search scans entry titles and numbers, not the output bodies. The phase boundaries and outcomes are scripted, not a proposed grouping algorithm or a finding about scroll restoration. This is a UI comparison, not a production storage or performance benchmark.

From `source/ui`, run `npm exec -- vite tests/mockups/turn-review --host 127.0.0.1` and open the printed address. The three fragments above also work as direct links. The preview uses no model or backend.
