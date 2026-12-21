# Editing the setup previews

[SourceIgnorePreview.tsx](SourceIgnorePreview.tsx) supplies the sample tree and estimates, not the dialog frame.
The PNGs show an earlier setup design. To make an updated capture:

1. In a temporary UI fixture, use the setup dialog and its styles. Copy the preview
   next to the fixture so it resolves the same Preact dependencies. Import the named
   `SourceIgnorePreview` export.
2. In the dialog’s source-selection step, render the matching body **instead of**
   `SourceIgnorePicker`. Use the corresponding heading and start with a fresh mount:

   | Heading | Body | Default eligible files | Capture |
   | --- | --- | ---: | --- |
   | Project instructions | `<SourceIgnorePreview kind="instructions" />` | 7/10 | [Preview](project-instructions.png) |
   | Skills | `<SourceIgnorePreview kind="skills" />` | 5/6 | [Preview](skills.png) |

3. Capture the whole dialog at a 1440 × 1080 CSS-pixel viewport, device scale 1.
   The surrounding dialog has changed, so compare the result visually rather than expecting
   a pixel-identical reproduction. Keep the sample data out of the live picker.
