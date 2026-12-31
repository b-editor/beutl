---
name: beutl-agent-footage-editing
description: Edit shot footage in Beutl—dialogue scenes, interviews, podcasts, vlogs, and documentary-style pieces—choosing takes, where to cut and why, J and L cuts, reactions, cutaways, pauses, and pacing, using provider-independent editing references carried out through the Beutl MCP server.
---

# Footage Editing in Beutl

Use this skill when the material is footage of people and places, and the order, length, and joins of the shots carry the piece. The craft guidance lives in `references/`, copied unchanged from two open-source projects (MIT; see `references/SOURCE.md`). Take the editing decisions from there and from the footage itself; carry them out with the Beutl MCP server and `beutl-agent-timeline-from-shotlist`.

## How to read the references

Read `references/editing-montage.md` first: what a cut is for, story order, rhythm, split edits, cutaways, and revision. Then read the genre that is closest:

| Material | File |
| --- | --- |
| A scripted scene with takes and coverage | `references/genres/scene-editor.md` |
| Interviews, documentaries, profiles | `references/genres/interview-doc.md` |
| A conversation with one or more cameras | `references/genres/podcast-episode.md` |
| Vlogs, travel, a day of clips | `references/genres/vlog.md` |

- They are judgment to draw on, not rules to satisfy. Percentages, shot lengths, frame counts, and loudness figures are their authors' starting points, and the brief and the footage decide. A pause, a rough cut, or a long hold can be the right choice.
- The genre files are one section each from Video Studio, a set of scripts that is not part of Beutl. Names such as `editor.py`, `keep-natural`, `short-film-finisher`, the genre and caption presets, and the color looks (`documentary-natural`, `portra`) belong to it. Take the intent and use the table below.
- `editing-montage.md` also covers generated clips; what it says about drifting faces and unstable first frames does not apply to shot footage. Its platform facts are dated, so check them again before relying on one.
- When this skill came from the Beutl MCP server or the Agent tab rather than a skills folder, read each reference with `resources/read` at `skill://beutl/beutl-agent-footage-editing/` followed by its path, such as `skill://beutl/beutl-agent-footage-editing/references/editing-montage.md`.

## Know the footage first

- `probe_media` gives each file's size, frame rate, duration, and audio. `extract_media_storyboard` shows what is in it, up to 48 frames at a time: pass `startSeconds` and `durationSeconds` to walk through a long take, and closely spaced `timeSeconds` to find a look, a blink, or the start of a move. For footage that is already edited, `detect_cuts` lists its shots.
- `transcribe_scene` writes down what is said in the sound that is on the timeline, on this computer, in Japanese, English and 12 other languages, with "um" and "uh" as they were said. Place the takes first, then transcribe the layers with speech; long footage takes several calls. `read_transcript` returns the text with a number for each word: read it to choose what people say and where a thought ends. Correct names with `correct_transcript_words` before you quote them or make subtitles, and do not guess at words that make no sense: a transcript has mistakes. When the models cannot be downloaded, use a subtitle file or a transcript the user has. Without either you know where there is sound and where there is silence, not what is said; say what the cuts were based on.
- Write the plan down before you cut (a paper edit or a cut list in the project folder): what each part is for, which take and which file times it uses, and why it ends where it ends. `add_marker` puts the parts on the timeline.

## Placing footage

- One shot with sound is two Elements: a `SourceVideo`, which is silent, and a `SourceSound` with the same file, on a row of its own. Give both the same `Start`, `Length`, `OffsetPosition` (where in the file the shot begins), and `Speed`.
- Link the two so that they are edited together, as when a person adds the file: the scene's `Groups` holds one string per link, the Element Ids joined with a colon, such as `"<picture id>:<sound id>"`. Add the Elements first and take their Ids from `createdIds`. `Groups` is replaced as a whole, so repeat the links that should stay.
- For slow motion, set `FrameInterpolation` of the `SourceVideo` to `OpticalFlow` as well. Without it each frame stands still until the next one, which stutters below about half the speed; `Blend` mixes neighbouring frames, which is softer and costs nothing. The first export with `OpticalFlow` can take minutes, as the motion is worked out first and then kept with the project. Look at stills of fast limbs and of what they cross: where they smear, a higher speed or `Blend` looks better.
- A file time lands on the timeline at `Start + (fileTime - OffsetPosition) / (Speed / 100)`.
- Keep the main shots together on one pair of rows, cutaways on a row with a higher `ZIndex` so they cover them, and voice, ambience, and music on rows of their own.

## Editing moves in Beutl

| In the references | In Beutl |
| --- | --- |
| Top and tail, enter late, leave early | Set `OffsetPosition` and `Length` when placing a shot; afterwards `ripple_trim` moves an edge and closes up what follows, with `includeLinked: true` for picture and sound together |
| Taking out a phrase or a false start | `cut_transcript_words` with the words of the transcript, all of a pass in one call: picture, sound, and what is linked with them go together, and everything that comes later moves up on every row. `restore_transcript_words` brings some of them back. Without a transcript, `split_elements` at both ends, then `ripple_delete` with the Ids of picture and sound; it closes up only the rows of what it deletes, so move cutaways, captions, and music that belong to later shots too |
| Um, uh, and other filler words | `cut_transcript_words(fillers: true)` takes all of them out. Read them first: one that carries hesitation or character can stay, and a cut in the middle of a phrase jumps |
| Moving a cut by a few frames | `roll_elements`; the shots on both sides give and take, and the total length stays |
| J cut: the next sound comes first | Cut picture and sound together, then move only the sound's cut earlier: `roll_elements(elementId: "<incoming sound>", edge: "start", deltaSeconds: -0.4, includeLinked: false)` |
| L cut: the sound stays while the picture moves on | The same with a positive `deltaSeconds`. Either way the shot that grows needs unused footage beyond its cut |
| Two sounds that overlap across a cut | Put one of them on another row and extend it, since a roll only moves the join |
| Another moment of the same take in the same place | `slip_elements` with the Ids of picture and sound |
| A shot that should come a little later between its neighbors | `slide_elements` |
| Cutaway, B-roll, a listener's reaction | An Element on the row above that starts before the join and ends after it. The sound below runs on; leave the cutaway's own sound out or keep it low as ambience |
| Punch-in over a jump cut | A `ScaleTransform` on one side of the cut (`Scale` 120 is 1.2x), with a `TranslateTransform` that keeps the eyes in place. Compare the source's size with the scene's, because enlarging past it softens the picture |
| Pauses and dead air | `split_on_silence` finds them. `mode: "split_only"` cuts without removing anything, so you can keep the pauses that mean something and `ripple_delete` the rest. With a transcript, `cut_transcript_words(silences: true)` shortens all of 0.75 s and more to 0.3 s |
| Switching cameras | Line the cameras up on something all of them recorded, such as a clap (`analyze_audio_rhythm` lists strong onsets in each file), by their `OffsetPosition`. Keep one sound running through, split the pictures at each switch, and leave the chosen camera |
| Room tone under the cuts | A `SourceSound` with a quiet stretch of the same recording on its own row, across the joins |
| Holding on a moment | `freeze_frame` puts a still in and moves the rest back, or stops the picture to the end of the shot |
| Speakers of different loudness | `level_element_volumes` on their sounds: every cut of one recording gets the same change. With the cuts of a single recording it brings those to each other instead |
| The same look or level on other shots | `copy_element_settings` with the `kinds` to take over |
| Clicks at a join, ducking, levels, denoise | Short `FadeEffect` fades, `DuckingEffect`, `NoiseReductionEffect`, `EqualizerEffect`, `CompressorEffect`; `beutl-agent-sound-design` describes them, and `measure_audio_loudness` gives the levels |
| Dissolve, dip to black, whip, zoom | The Element's `EnterTransition` and `ExitTransition`, with `CrossDissolveTransition`, `DipToColorTransition`, `WhipPanTransition`, or `ZoomTransition` |
| Matching cameras, a look | `ColorGrading`, `Curves`, or `LutEffect` on each shot; `beutl-agent-look-effect-chain` |
| Captions, name supers | `add_transcript_subtitles` makes captions from the transcript that follow later cuts and corrections. `import_subtitles` places a subtitle file as text Elements, whose cues do not follow later cuts, so import them, retimed, once the cut stands. `export_subtitles` writes a sidecar of either |
| Chapters | Scene markers |
| An EDL, FCPXML, or OTIO turnover | No equivalent. The Beutl project is what a person goes on editing |

## Look at the cut

- Render the frames around each join that matters: `render_storyboard` with `timeSeconds` 0.2 s before the cut, at it, and 0.2 s after. Times count from the scene's start. Look for eyelines, hands and props, a blink on the cut, and a jump in size that is too small to look intended.
- `find_gaps` lists holes in the rows, and `check_scene` reports blank frames, silent audio, and long still stretches. A locked-off interview is still on purpose.
- You see frames and measurements; you do not hear the voices or feel the rhythm. Report which joins you chose from the words, which from the picture, and which a person should play first. Everything stays on the timeline as Elements, so they can move a cut by a few frames themselves.
