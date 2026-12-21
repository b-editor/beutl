---
name: beutl-agent-reanimate
description: Rebuild or closely follow a reference video in Beutl—"make it like this", remaking a clip as an editable project, or matching its cuts, timing, layout, and motion—by measuring its shots, reading its frames, rebuilding with the user's content, and comparing the scene with the reference.
---

# Rebuilding a Reference Video in Beutl

Use this skill when the user gives a video or GIF to follow. The result is an editable Beutl project, not a copy of the pixels. Read `beutl-agent-timeline-from-shotlist` for the editing contract. Beutl measures and renders; you look at the pictures and judge them.

## 1. Agree on what stays and what changes

Find out which parts the user wants to keep: the cuts and rhythm, the layout, the motion, the look, or everything. Find out what replaces the reference's own content, such as its logo, footage, people, music, and words. Use the user's material for those. When the brief names a real brand or product and the user gave no material, its own public material takes their place, such as its logo, product screens, and words.

If nothing was said, keep structure, timing, and motion. Placeholders that are easy to replace suit what neither the user nor the subject's own public material supplies; say which ones they are. The user decides how close the rebuild is and what is replaced.

The tools need an absolute path to a local file. `probe_media(paths: [...])` reports each file's frame size, frame rate numerator and denominator, duration, and audio stream (null when none). GIFs work with the same tools, but their frame times are whole hundredths of a second, so take the times and cuts from the GIF itself. The reported frame rate is an average: when a GIF's frame delays vary, such as a long hold at the end, the tools can skip short frames and miss cuts. Convert such a GIF to a constant-rate video whose frame time divides every delay (100 fps always does) and use that as the reference, or tell the user that the cut list may be incomplete. GIF dithering can lower `structuralSimilarity` and widen the foreground bounds even when the pictures match, so judge GIFs from the sheet.

## 2. Take the reference apart

1. **Set up the same canvas.** Create the project with the reference's frame size, duration, and exact frame rate. `create_project` takes the rate as `frameRate` and `frameRateDenominator`, so 29.97 fps is `30000` and `1001`. Another frame rate moves every cut off its frame.
2. **List the cuts.** `detect_cuts(path: ...)` returns each cut's time, source frame index, and score, and the shots between them. Lower `threshold` when a visible change is missing, and raise it when motion or flashes are reported as cuts. Of cuts closer together than `minIntervalSeconds` (default 0.5), only the strongest is kept, so set it below the shortest shot for a fast montage, here and in `extract_media_storyboard`. Dissolves and cuts between similar pictures can be missed, so check the list against the pictures. For a long video, pass `startSeconds` and `durationSeconds` in shorter windows until `sampleStrideFrames` is 1.
3. **See the whole.** `extract_media_storyboard` without times takes one frame from each shot; pass `path` and an absolute `outputDirectory`. Pass `returnImageContent: true` to look at the contact sheet (cells run row-major, up to three per row, with timecode and the shot or requested-time name), and open single stills for text and detail. Stills are scaled to `maxLongEdge` (default 1280); pass `0` to keep source pixels. Reusing a directory and basename needs `confirmOverwrite: true`.
4. **See the motion.** One frame per shot does not show how things move. For each shot with motion, pass `timeSeconds` with closely spaced times, down to consecutive frames (`frame index / frame rate`) around entrances, exits, and cuts; the response gives each frame's `frameIndex` and actual `timeSeconds`, and times that land on the same frame are rejected. Note for each moving thing when it starts, when it stops, where it is at both, and whether it accelerates, overshoots, or settles. Most timing mistakes are one to three frames long and do not show on a sheet with one frame per second.
5. **Hear the rhythm.** For a reference with music, `analyze_audio_rhythm(path: ...)` returns beats and onsets in file seconds. Check which cuts and entrances fall on them, because the replacement music needs the same relation, not the same times.

Write the result down as a shot list before you edit: for each shot its start and end frame, what is on screen, the layout, each motion with its start, end, and easing, and how it leaves. Put a scene marker on each shot start with `add_marker(timeSeconds: ..., name: ...)`, using the shot's name. Markers use timeline seconds (rounded to the scene's frame rate), so add the scene's start on a trimmed scene.

## 3. Rebuild

- Build one shot completely first, the one with the most difficult motion, and compare it before you build the rest. What you learn about sizes and easing there applies to the other shots.
- Place Elements on the reference's frames. An Element's end is exclusive, so a shot ends on the frame where the next one starts. Write `Start` and `Length` as 7-decimal time strings from frame times; `apply_edit` snaps a time within a tick of a frame to that frame, so rounding a frame time down or up still shows on its first frame and is gone on its end frame.
- Match the rest frames before the in-between frames: set the keyframes at the starts and stops you noted, check the first and last frame of each move, and choose the easing from the frames in between.
- Take sizes and positions as shares of the frame, read from a full-size still (`maxLongEdge: 0` if the reference exceeds 1280 px). Text is easier to match by the height of its capitals and its line breaks than by a font size. Use `list_fonts` to find a similar family, and say so when the reference's font is not available.
- Rebuild text, shapes, and charts as editable objects, not as pictures cut out of the reference.

## 4. Compare and correct

1. `compare_scene_with_media` renders the scene and pairs it with the reference. Its `timeSeconds` are relative to the scene's start, as in `render_still`. Use times that matter: the middle of each shot, the first and last frame of each motion, and the frames on both sides of each cut, passed as frame times (`frame index / frame rate`): the scene renders at the exact time while the reference picks its nearest frame. While only a part is built, shift it with `referenceOffsetSeconds`, or pair the times one by one with `referenceTimeSeconds`.
2. **Look at the side-by-side sheet first** (`returnImageContent: true`, or `outputPath` for full size). The `outputPath` sheet puts the scene left and the reference right on each row with full labels; the returned preview may fit several pairs per row and shorten labels, but keeps each pair scene then reference. Say what differs in each pair before you read the numbers: a thing that is missing, late, too large, or in another place.
3. Use the numbers to choose where to look, treating them as relative to earlier rounds rather than an absolute closeness scale. Frames with the lowest `structuralSimilarity` differ most in structure, though it compares luma structure and can stay high while a difference is obvious on the sheet. `sceneForeground` and `referenceForeground` are the bounds of what stands out in brightness from the picture's border, as shares of the compared region (null when nothing stands out), so on a plain background they show an offset or a wrong size directly. A scene that shows the reference itself can measure a little below 1, because rendering softens video edges.
4. Where the user replaced content, the pictures differ on purpose and the similarity says little. Compare when things happen and where they are instead.
5. **Check the cuts as a list.** Export the scene with `export_video` and run `detect_cuts` on the exported file with the settings you used for the reference. Compare the two lists for missing, added, and shifted cuts by frame index as well as time: an export can report a slightly different frame rate and shift times by milliseconds.
6. Correct the largest difference first, in this order: missing or wrong content, shot timing, position and size, motion timing, easing, color, and finish. Compare again at the same times with a new `outputPath` (or `confirmOverwrite: true`), so that the numbers can be compared with the last round.

Stop when the differences that remain are the ones the user asked for, or ones you cannot remove. Finish with the checks in `beutl-agent-timeline-from-shotlist`, and report what matches, what differs on purpose, and what you could not match.
