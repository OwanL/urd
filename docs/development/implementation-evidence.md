# Implementation evidence

See the [plan](implementation-plan.md) for acceptance criteria and the [audit](architecture-audit.md) for decisions. The application baseline is `00e9eea2`. The full local Linux x64 suite passed at the planning commit `ae7d9efc`. Tests use owned fixtures, not live accounts or profiles. Changes interleave: compare each revision to its parent. Deltas are net [source lines](testing.md), including test helpers.

Full Linux x64 verification passed at `c65df37c` (B), `d5566c71` (A including the expiry fix) and `4f7c50c2` (both audit follow-ups, C through scheduled dispatch, the send-marker and fallback-title fixes, E2 characterization tests). At the last revision, application / test lines were 110,867 / 95,563, up 262 / 989 from baseline.

## A. Protect saved work

| Item | Before and after | App / tests |
| --- | --- | ---: |
| A1 `b61c41ca` | A bad draft reset the workspace. Chromium reload now identifies the affected chat and restores its snapshot without losing the other draft. Separate tests cover newer images, selection, pending journals and edits before cleanup retry. | +52 / +82 |
| A2 `d079b022` | Injected argument and JSON failures after Send and queue commits changed from 400 to 500. All four receipts survived. Known invalid input still returns 400. Separate reload tests cover first Send, existing chats and queued prompts without automatic replay. | +18 / +157 |
| A3 `b3eac517` | Four producers now share `SpillFile` creation and publication, not buffering or cancellation. Bash under Linux `umask 000`: 0666 → 0600, identical raw bytes. Collision, cancellation, reported partial output and failed final close checked. | +38 / +89 |
| A4 `9d62276c` | After a vault timeout, late success needed refocus. A visible provider view now refreshes choices once without another vault call. Synthetic vault and Chromium checks include hiding, disposal, failure and manual Retry. | +15 / +125 |
| A4 audit `d5566c71` | During initialization, repeated 503s or a stalled focus read left setup checking indefinitely. Both now restore Retry and credential-free setup at expiry. A new focus read begun after expiry still has no timeout. | +1 / +53 |
| A5 `1dd94c28` | Lost or malformed MCP acknowledgements looked like refusals. Connect and Reconnect now report uncertainty, clear the credential and refresh once without resending. Mocked requests cover confirmed refusals, failed refresh and disposal. | +20 / +91 |

The independent audit caught the A4 regression. Keep refusal decisions at the relevant route, not in generic HTTP handling. For Bash, tests distinguish readable reported bytes from failure during owner disposal; they do not force a first-close error in `BashOutput.Finish`. No production fault-injection hook was added. Windows ACLs, macOS and native vault behaviour still need platform verification.

## B. Cut repeated work

| Item | Before and after | App / tests |
| --- | --- | ---: |
| B1 `27dc1dad` | `updateTitle` displays immediately and batches only cache writes on a 50 ms timer. Cold Chromium registration at 8 / 128 chats: full saves 9→2 / 129→2, draft reads 72→16 / 16,512→256. At 128 chats, 4,858,878→75,362 UTF-8 bytes written. Warm unchanged titles wrote nothing; typing saved one draft. Frame delays were mixed. A crash can leave an older cached title until reconnect. | +40 / +22 |
| B1 audit `094212c2` | A held queue POST in Chromium proves the saved title and journal match the visible title and exact submission at dispatch and after 500 ms. Omitting the generated title from the saved state failed the dispatch assertion. This checks contents, not duplicate writes. | 0 / +41 |
| B2 `7942aeb3` | Materialise eligible requests once per query. SQLite 3.53.3: ordered rows matched in 800 pairs across 1, 16 and 256 requests, including compaction boundaries. Median warm writer time fell 17–20%; managed allocation rose 40 bytes per claim. Fresh-open wall times were mixed. Native temporary space was not measured. | 0 / 0 |
| B3 `c65df37c` | Named request options replace positional flags. `TranscriptCoverage` matched 772 sizing cases. Staging stays with the viewport that cancels it. Checked supersession in the coordinator; Chromium verified reversed scrolling and drag selection across arrivals after mouse-up, not mid-drag promotion. | +43 / +41 |

The independent audit found no production regression. Pin the complete claim workload to an exact source revision before C3. Do not infer smoother rendering or lower total memory use from these measurements.
