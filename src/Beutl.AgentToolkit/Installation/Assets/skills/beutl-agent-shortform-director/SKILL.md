---
name: beutl-agent-shortform-director
description: Plan, structure, pace, caption, and verify short-form social videos (9:16 Reels, Shorts, TikTok) in Beutl from hook and beat structure through silence trimming, subtitles, and loudness checks.
---

# Beutl Short-Form Video Direction

Use this skill when turning raw footage, a script, or a concept into a high-retention short-form video (typically 9:16 `1080x1920`, 15–60 s). Combine it with `beutl-agent-timeline-from-shotlist` for MCP contracts and `beutl-agent-motion-direction` for visual polish. Beutl supplies measurements and edits; you and the user decide the creative hook and final cut.

## 1. Lock the beat structure before editing

Before placing clips or styling effects, map the narrative on the timeline with `add_marker` (pass `timeSeconds` from timeline zero—adding `SceneStartSeconds` from `list_markers` to each scene-relative beat time on trimmed scenes—and omit `elementId`, `objectId`, and `position` to create a scene timeline marker). After any ripple cuts that shift downstream clips, move affected scene markers with `edit_marker` so later `measure_audio_loudness(perMarker: true)` calls measure the right intervals:

- **Hook (0.0–2.0 s):** Open mid-action with an immediate visual or textual question, unexpected contrast, or proof of stakes. Avoid slow logo intros, throat-clearing preambles, or early product pitches that feel like an ad. If the user has not locked the opening line, propose 3–5 concrete hook options (with visual + spoken/on-screen text) before committing to one.
- **Tension via "But" and "Therefore":** Connect beats by causality or contrast (*setup -> but complication -> therefore twist/action -> payoff*) rather than flat "and then" lists. Place a scene marker at every beat shift and state the visual change planned there.
- **Format ground truth:** When the user supplies a reference video or rough cut, measure its pacing first (shot durations via `detect_cuts(path: ...)`, beats via `analyze_audio_rhythm`, and speech via `transcribe_audio` + `read_ai_job` when targeting a running editor—directly or via stdio with `instanceId`—or an existing timed transcript/subtitle file in headless file-backed sessions) and map those structural beats onto markers before rebuilding with the user's story. For following a reference closely, read `beutl-agent-reanimate`.

## 2. Compress dead air and tighten pacing

- **Cut anything that adds no new information:** Run `split_on_silence(mode: "ripple_delete")` on talking-head or voiceover layers to strip dead pauses (start around `thresholdDb: -40`, `minimumMilliseconds: 250–350`, `paddingMilliseconds: 60–100`, keeping `includeLinked: true` so video follows audio).
- **Inspect static stretches:** Run `check_scene` and inspect `static_stretch` windows; if a stretch holds on the same visual with no new information, introduce a framing punch-in, B-roll cut, visual callout, or trim the line.
- **Beat-driven accents:** If a music bed is present, call `analyze_audio_rhythm` and align pattern interrupts, punch-ins, and text reveals to detected beats or onsets. Run `check_scene` with `rhythmElementId` set to the music Element to measure cuts and transition starts with `rhythm_alignment`.

## 3. Caption everything cleanly

Short-form viewers frequently watch muted or on small screens:

- When no subtitle file exists, `transcribe_audio` and `read_ai_job` require a running Beutl editor (available on direct editor connections and through the installed stdio server when passing `instanceId`). With a running editor, start `transcribe_audio`, poll `read_ai_job` until the timed transcript completes, and write an absolute-path `.srt`, `.ass`, `.ssa`, or `.vtt` file before calling `import_subtitles` (pass a reusable styled `templateId` from `list_templates` / `list_element_templates` when a consistent caption look is desired). In headless file-backed sessions without a live editor, ask the user for a timed subtitle file (or author timed text clips directly).
- Keep cue times aligned with the edited timeline: `transcribe_audio` reads the source media file while `import_subtitles` keeps the file's timestamps as-is. If you already ran `split_on_silence` or trimmed clips, map transcript timestamps through clip placement, trims, and removed intervals when generating the subtitle file—or export the edited audio mix and transcribe that export (alternatively, import subtitles before silence-splitting if you keep them synced with the cut).
- Keep caption chunks short (typically 2–5 words per cue), high-contrast (outline, subtle shadow, or clean backing), and positioned inside mobile safe zones—away from top status chrome and bottom/right platform UI overlays.
- **Word-synced captions:** when the transcript has word times (`transcribe_audio` returns words only when the model reports them), highlight the spoken word with `RangeAnimatorEffect` from `get_examples(name: "insert-word-synced-caption")`, patched onto each imported cue. Keyframe times are relative to the cue's Element: map each word time onto the edited timeline as above, then subtract the cue's start. Without word times, animate whole cues. For the same entrance on every cue, save a styled `TextBlock` with `insert-text-word-stagger` as a template and pass it as `templateId`.
- Verify bounds and legibility with `check_scene` (`text_bounds`, `text_overlap`, `reading_time`) and adjust timing or line breaks with `list_subtitles` + `apply_edit`.

## 4. Pre-delivery verification

Review the cut like a viewer scrolling a phone feed:

1. **Opening 2-second check:** Render full-size frames at `0.0 s`, `0.5 s`, `1.2 s`, and `2.0 s` with `render_still` or `render_storyboard`. Confirm the first frame is not blank (`first_frame_empty`), inspect `openingMotion` and `opening_low_motion` from `check_scene`, and confirm the opening immediately communicates visual interest.
2. **Small-screen legibility check:** Render a low-`renderScale` storyboard (for example `renderScale: 0.35`) to verify headline and caption readability at phone scale.
3. **Audio levels check:** Run `measure_audio_loudness` (and `perMarker: true` across beats) to check speech clarity and consistent energy, targeting typical web delivery levels (around -14 LUFS, true peak <= -1 dBTP) while noting that audio was measured rather than heard. For mixing and ducking, read `beutl-agent-sound-design`.
4. **Diagnostic mapping:** When iterating on an underperforming cut with the user, separate symptoms cleanly—weak first 2 seconds (hook), slow mid-section or static visuals (pacing/editing), unclear captions or audio balance (execution), versus core angle (concept)—so edits target the actual bottleneck.
