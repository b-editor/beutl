<!--
For AI agents only. Human authors can skip this note and fill in the sections below as usual.

Put pictures and evidence in pull request artifacts with the `gh pr-artifact` extension
(https://docs.github.com/en/pull-requests/how-tos/review-pull-requests/adding-artifacts-to-a-pull-request),
and keep the template's text in this body:
  - "Overview": an HTML page that shows the change in the form that makes it obvious fastest, such as
    before/after captures, tabs or a wipe over renders, a chart of measurements, a diagram of the
    flow, or a few slides. Skip it when the body says it all (docs, CI, dependency bumps, small fixes).
    GitHub does not run its scripts or load other hosts' resources: use HTML and CSS alone, and put
    images in as data: URIs. Do not draw text with an image-generation model; it garbles it.
  - "Screenshots": the full-size captures and render output, in a Markdown artifact with `--attach`,
    whenever anything visible changes.
  - "Verification": the tests and checks that ran, with counts, failures and measurements.
Start the body with one line that links the artifacts, then an "At a glance" table: what changes,
trade-offs, breaking changes, whether the format floor rises, and the test results, failures
included; write "None" or "No" instead of leaving a row out. Then fill in every section below.
Signed-out readers cannot see artifacts, so the body must make sense without them. Put no images
in the body. Release notes are written from "Breaking changes", so it stays in the body.
Do not hide text in an HTML comment: on the PR page only people who can edit the PR can read it.
After review fixes, publish the artifacts the push changes again under the same names.
-->

## Description
<!-- What does this PR do and why? Bullet points encouraged. -->

## Screenshots / Render output
<!-- Show what this PR changes on screen or in rendered output. Write "None" if nothing visible changes.
     - UI: a screenshot or short screen recording of the new behavior
     - Rendering / effects / text / 3D / video: the same scene rendered before and after, and the settings used
     - Pixel-level changes: a diff image or the measured difference
     Put everything below this comment: text inside it stays hidden.
     Drag images or videos in, or put them in a "Screenshots" pull request artifact
     (`gh pr-artifact publish <pr> 'screenshots.md#Screenshots' --attach ./before.png --attach ./after.png`)
     and link it here with a line on what it shows. Before / after side by side:

     | Before | After |
     | --- | --- |
     | ![Before](./before.png) | ![After](./after.png) |

     Fold long galleries in the body into <details><summary>More</summary> ... </details>. -->

## Affected areas
<!-- Check the modules this PR touches. These map to the `area-*` labels. -->
- [ ] `Beutl.Engine` (rendering / scene / track)
- [ ] `Beutl.ProjectSystem` (project / document persistence)
- [ ] UI (`Beutl.Editor`, `Beutl.Editor.Components`, `Beutl.Controls`)
- [ ] `Beutl.Extensibility` (plugin abstractions)
- [ ] `Beutl.NodeGraph` (node editor)
- [ ] `Beutl.FFmpegIpc` / `Beutl.FFmpegWorker` (media IPC boundary)
- [ ] `Beutl.Api` (server API client)
- [ ] Build / CI / docs only

## Breaking changes
<!-- Public API / behavior changes that downstream code must adapt to.
     Write "None" if there are none. Breaking PRs use a `feat!:` / `refactor!:`
     title and a `BREAKING CHANGE:` commit footer. -->

## Raises the format floor?
<!-- Does this PR change the meaning of a persisted member, change the structure of persisted data,
     or write a type or member under a new name? Then older versions would misread what this build
     saves: raise `FileFormat.Floor` (`src/Beutl.Core/Serialization/FileFormat.cs`) in this PR,
     together with the migration that reads the old form, and give the new value here.
     New members and new types do not raise it, except a new type of expression, which older
     versions drop when they save. Write "No" otherwise. -->

## Test plan
<!-- - Unit/integration tests added or updated (path + brief intent)
     - Manual repro steps for behavior changes
     - Results: counts and failures; full logs and measurements can go in a "Verification" pull request artifact -->

## Fixed issues / References
<!-- - Closes #1234
     - Project board: b-editor/projects/9 ("item title")
     - Leave blank if none -->

---
<!--
Reminders (see CONTRIBUTING.md):
- New logic ships with a NUnit test under `tests/`.
- New XAML uses compiled bindings (`x:CompileBindings="True"` + `x:DataType`).
- Do not cross the GPL/MIT boundary: MIT projects must not reference `Beutl.FFmpegWorker`.
-->
