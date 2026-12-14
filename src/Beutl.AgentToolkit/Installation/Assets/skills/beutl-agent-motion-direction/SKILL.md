---
name: beutl-agent-motion-direction
description: Direct motion design in Beutl—timing, easing curves, choreography, 3D depth staging, typography hierarchy, and visual de-slop reviews—so edits read as intentional motion graphics rather than flat slideshows.
---

# Beutl Motion Direction

Beutl provides editing operations, rendered frames, and objective measurements; you decide the motion language and judge visual quality against the user's brief. Use `beutl-agent-timeline-from-shotlist` for MCP editing contracts and `beutl-agent-look-effect-chain` for effects and shaders.

## Avoiding slideshow pacing

Flat full-screen fades and center-stacked title cards read as slideshows. Prefer continuity and spatial depth:

- **Spatial staging and 3D depth:** Place 2D cards, UI frames, or typography at distinct Z depths inside `Scene3D` via `DrawableObject3D` and animate `PerspectiveCamera` (`Position`, `Target`, `FieldOfView`) for dolly push-ins and subtle parallax (`get_examples(name: "insert-scene3d-camera-rig")`). In 2D, group foreground/midground/background layers with distinct travel speeds or a shared `DrawableGroup` camera rig (`insert-camera-rig-portal`).
- **Motivated transitions:** Carry a visual anchor across a cut—a moving ribbon, scale push, matching camera direction, or trim-path stroke—instead of cutting to black or repeating generic dissolves.
- **Keep one focal point per beat:** At any moment, one primary element should lead the viewer's eye while supporting elements settle or stay quiet.

## Timing and easing vocabulary

A keyframe's `Easing` shapes the segment arriving at that keyframe. Match the curve to the physical intent instead of leaving defaults:

- **Entrances (arrive and settle):** Use fast-out deceleration (`CubicEaseOut`, `QuarticEaseOut`, `ExponentialEaseOut`, or a custom `SplineEasing` such as `{"X1": 0.16, "Y1": 1, "X2": 0.3, "Y2": 1}`) over roughly 0.25–0.70 s depending on travel distance.
- **Exits (leave with momentum):** Accelerate out (`CubicEaseIn`, `QuarticEaseIn`) slightly faster than the entrance (0.18–0.40 s) so outgoing elements clear the stage before the next hero arrives.
- **Camera moves and continuous drift:** Use symmetric S-curves (`SineEaseInOut`, `CubicEaseInOut`, or a gentle spline) so starts and stops do not snap abruptly.
- **Emphasis and tactile pop:** Use controlled overshoot (`BackEaseOut`) sparingly on badges, icons, or callouts; keep overshoot subtle on large typography.
- **Linear and Hold:** Reserve `LinearEasing` for continuous loops, constant-speed rotations, conveyor pans, or time/progress ramps (`Pen.TrimStart`/`Pen.TrimEnd`, shader time), and `HoldEasing` for deliberate rhythmic hard cuts or stepped motion.

## Choreography and craft

- **Stagger related entries:** Offset headline, subhead, rule/accent, and supporting cards by 40–120 ms (1–4 frames at 30 fps) rather than animating everything on the same frame.
- **Secondary motion and follow-through:** Pair primary translation with a smaller secondary move—a 3–8% scale settle, slight `TextBlock.Spacing` convergence, or a `Pen` stroke reveal (`TrimEnd` 0 to 100)—so motion feels layered without turning noisy.
- **Typography hierarchy:** Establish clear contrast in size (often 2.5x+ between display headline and supporting copy), weight, and tracking. Check `list_fonts` before settling on a fallback font, and keep copy inside comfortable margins (for example the 90% title-safe bounds reported by `check_scene`).
- **Rhythm alignment:** When music is present, call `analyze_audio_rhythm` and place primary impacts, scene transitions, and hero reveals on strong beats or onsets using scene markers (`add_marker`) as a timing grid.
- **Visual polish:** Use depth cues (`Bokeh`, `DropShadow`, subtle `Bloom`, or `FilmGrain`) with restraint so foreground hierarchy separates cleanly from the background.

## Visual de-slop review loop

Never treat a clean `apply_edit` or `export_video` as finished. After building or revising a sequence:

1. Render a contact sheet with `render_storyboard` that samples **mid-transition frames** and **cut boundaries**, not only static resting frames, plus full-resolution `render_still` checks on hero frames.
2. Run `check_scene` and treat findings (`text_outside_title_safe`, `text_overlap`, `static_stretch`, `blank_span`) as concrete questions to inspect visually.
3. Critique what fails first before noting what works: flat linear motion, uniform entrance timing, cramped margins, low contrast, accidental anchor jumps (check `AlignmentX`/`AlignmentY` and `TransformGroup.Children` order), or dead pauses with no new visual information.
4. Fix the specific timing, curve, layout, or depth issue and render again to verify the change visually.
