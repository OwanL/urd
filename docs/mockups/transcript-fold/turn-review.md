# The work disclosure

This [mockup](../../../source/ui/tests/mockups/turn-review/) isolates one control in a finished Urd turn. **Show work** opens a flat, chronological log above the answer. **Hide work** closes it from the same spot. There’s no playback, status strip or nested disclosure.

The control is a native HTML disclosure: click the label or chevron, or focus it and use Enter or Space. Only the detail below it changes height. The chevron and content transition are disabled for reduced motion. The conversation is a fixture, not a test result about Urd.

From `source/ui`, run `npm exec -- vite tests/mockups/turn-review --host 127.0.0.1` and open the printed address. No backend is needed.
