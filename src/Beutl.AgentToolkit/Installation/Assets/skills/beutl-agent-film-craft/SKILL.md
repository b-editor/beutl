---
name: beutl-agent-film-craft
description: Plan and direct an original film in Beutl—story, look, motion, sound, and review—using the HyperFrames film-craft references, carried out through the Beutl MCP server.
---

# Beutl Film Craft

Use this skill when making an original video from a brief, such as a promo, launch film, explainer, or vertical social clip. The creative guidance lives in `references/`, copied unchanged from HyperFrames (HeyGen, Apache-2.0; see `references/SOURCE.md`). Use their creative decisions; carry them out with the Beutl MCP server and `beutl-agent-timeline-from-shotlist`, with Beutl elements, HTML clips, or both.

## How to read the references

The references were written for HyperFrames, which builds films from HTML, CSS, and GSAP. In Beutl:

- The `npx hyperframes` commands are not part of Beutl. Use the Beutl equivalent in the table below; when there is none, skip that step. HyperFrames' page format works here: a page written to its `window.__hf` contract is drawn as an HTML clip (`get_started` describes it), so when you choose to write HTML and GSAP, the references' techniques for them apply as they are, and Beutl composes the result with the rest of the timeline.
- Paths such as `../story.md` or `format.md` point at HyperFrames files. Only the files in `references/` are here; ignore links to the rest. The `SKILL.md` whose work loop `review.md` follows is HyperFrames' own, not this file; the two cases `review.md` lists under it are all you need.
- When this skill came from the Beutl MCP server or the Agent tab rather than a skills folder, read each reference with `resources/read` at `skill://beutl/beutl-agent-film-craft/` followed by its path, such as `skill://beutl/beutl-agent-film-craft/references/story.md`.
- Where a reference expects the person to answer, follow the brief instead: when the brief says to work without stops, take your own recommendation and keep going.
- Let the subject decide the ground. `spec.md` bans a dark void as an unearned default, not darkness itself: when the subject lives in the dark (a night sky, sleep, a cinema, a nightclub), keep a dark ground through the whole film and give it light, texture, and one accent, rather than switching scenes to bright fields only to avoid it.
- Plan the film before you look up how to build it. Beutl can do most of what the references describe—3D scenes and cameras, shaders and node graphs, masks, motion along paths, per-word text, video and audio—so write the storyline and the spec from the brief first (`story.md`, `spec.md`), then find how to build each part. When you cannot find a way, search `get_examples` and `get_schema`, or read `beutl-agent-source-grounding`, before cutting the idea.

Read in this order: `references/story.md`, `references/spec.md`, `references/look.md`, `references/motion.md`, `references/film.md`, `references/sound.md`, `references/review.md`. For a promo or launch film add `references/types/launch.md`; for 9:16 add `references/types/vertical.md`; for a storyboard, `references/storyboard.md`.

## HyperFrames terms in Beutl

| HyperFrames | Beutl |
| --- | --- |
| Composition, sub-composition, scene | A `Scene`; one scene's parts as Elements on layers, grouped with `DrawableGroup` |
| `class="clip"`, `data-start`, `data-duration` | An Element's `Start` and `Length` |
| A GSAP tween, an ease (`power2.out`, `expo.out`, `sine.inOut`) | A keyframe animation with an `Easing` (`CubicEaseOut`, `ExponentialEaseOut`, `SineEaseInOut`, or a `SplineEasing`) |
| A spring by damping ratio ζ | `SpringEasing` with `Mass` 1: ζ = `Damping` / (2 × √`Stiffness`); for example `Stiffness` 300 with `Damping` 24 gives ζ ≈ 0.7 |
| CSS transforms (`x`, `y`, `scale`, `rotation`) | The drawable's `Transform` (translate, scale, rotate), or a `TransformEffect` |
| A camera push, punch-in, or pan | A `DrawableGroup` camera rig (`get_examples(name: "insert-camera-rig-portal")`), or `Scene3D` with a `PerspectiveCamera` |
| `data-motion-blur` | The `MotionBlur` filter effect |
| CSS `blur(15px)` | The `Blur` filter effect with `Sigma` 15 in both directions. It works on HDR footage too, so the references' `--sdr` is not needed for it |
| Text that splits into words or lines | `TextBlock.SplitByCharacters` with `DelayAnimationEffect` (`get_examples(name: "insert-text-word-stagger")`) |
| `npx hyperframes check` | `check_scene`. It reports no text below a size floor and no silent film: check text size on a small `render_storyboard` (`renderScale` about 0.35) and the whole mix with `measure_audio_loudness` |
| `npx hyperframes snapshot` (`--review`, `--range`, `--at`) | `render_storyboard` and `render_still`. For the strip across a cut, pass `timeSeconds` at the cut −0.2 s, the cut, and +0.2 s. These times count from the scene's start, so subtract `SceneStartSeconds` from a timeline time a tool reports; move a time before the start or past the end to the scene's first or last frame and drop duplicates; `subdivisionLevel` adds evenly spaced frames between anchors, not that window. For `--composition`, pass times inside that part |
| `npx hyperframes beats` | `analyze_audio_rhythm` |
| `npx hyperframes audio`, `normalize-audio` | `measure_audio_loudness`, then set volumes (`beutl-agent-sound-design`). Without `path` it measures the scene's mix, so do not wait for a render as `review.md` says; after `export_video`, measure the file too with `path`. For when the sound hits, run `analyze_audio_rhythm` on the exported file |
| The catalog, registry blocks, `capture`, `figma`, `/media-use` | No equivalent; find assets with `media-asset-sourcing` |
| Studio, the desktop app, `memory`, `events`, `preview`, `open`, a Framey line | No equivalent; skip, including the "Desktop handoff" section of `review.md` |
| `STORYLINES.md`, `STORYBOARD.md`, `REVIEW.md` | Write them in the project folder if they help |
