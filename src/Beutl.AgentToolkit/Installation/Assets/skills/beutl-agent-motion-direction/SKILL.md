---
name: beutl-agent-motion-direction
description: Direct motion design in Beutl—anti-slop craft rules, timing, easing and SpringEasing curves, camera grammar, choreography, 3D depth staging, typography hierarchy, and honest visual reviews—so edits read as intentional motion graphics rather than flat slideshows.
---

# Beutl Motion Direction

Beutl provides editing operations, rendered frames, and objective measurements; you decide the motion language and judge visual quality against the user's brief. Use `beutl-agent-timeline-from-shotlist` for MCP editing contracts and `beutl-agent-look-effect-chain` for effects and shaders.

For detailed lookup tables (easing curve presets & overshoot budget, AI-default vs. director decisions, "works when" exceptions, and the frame-review checklist), read `skill://beutl/beutl-agent-motion-direction/references/anti-slop.md` via `resources/read` (or open `references/anti-slop.md` beside this file).

## Avoid AI slop (and second-order overcorrections)

Slop is what appears when no concrete creative decision was made. Watch out for both the slide-deck default and the overcorrected "designed" house style:

- **No page or deck chrome:** Do not add corner brand/film labels, tracked-caps kickers/eyebrows, `"01 / INTRO"` counters, BPM/FPS/timecode overlays, progress bars, or "left headline + right device/card" slide layouts unless the brief explicitly asks for HUD telemetry.
- **No dark-mode pastiche by default:** Do not default to near-black ground + central radial glow + vignette + faint ghost background text + `Bloom` as wallpaper unless the brand or mood calls for it. Light grounds are equally viable; build each act's ground as a surface with intentional light and texture.
- **No technique showreel or equal-beat monotony:** Commit to one coherent world (palette, typeface, light/blur grammar, frame cadence). Vary beat lengths—tighten through the middle and let the payoff linger—instead of equal-length cards or switching effects every beat.
- **No second-order slop:** When avoiding slides, do not overcorrect into giant cropped single words on every cut, colour-flood/circle wipes on every seam, consecutive zoom-ins on every shot, or non-stop motion with no room to read.
- **No web-footer endings or default fades to black:** Avoid parking logo + tagline + CTA button + URL for 3+ seconds. Keep resolved end holds around 0.6–1.4 s (final CTA <= 25% of total runtime), or end cleanly in motion.

## Cuts, continuity, and camera grammar

- **Cut on motion, never on rest:** Prefer hard cuts mid-move where the outgoing frame is still accelerating or displaced and the incoming frame is already in motion along a carried object, pose, color, or vector. Reserve opacity crossfades for calm brands, single objects, or meaningful dissolves—not as the default join between every scene.
- **Spatial depth and 3D staging:** Stage 2D cards, UI fragments, or typography at distinct Z depths inside `Scene3D` via `DrawableObject3D` and animate `PerspectiveCamera` (`Position`, `Target`, `FieldOfView`) for dolly push-ins and parallax (`get_examples(name: "insert-scene3d-text-cards")` for text cards in depth, `insert-scene3d-camera-rig` with an object and a light). In 2D, group layers under one shared `DrawableGroup` camera rig (`insert-camera-rig-portal`). Never zoom text on a separate track from the UI/subject it belongs to.
- **Camera as punctuation, not wallpaper:** Hold the camera still when the subject itself is moving cleanly or while viewers read copy. Alternate moves (push -> pull, pan, or hard framing cut) instead of zooming in on three consecutive cuts. For UI/product shots, crop tightly (1.4–4x) so readable details fill the frame instead of floating a tiny full window in empty space.
- **No dead frames vs. designed breath:** Outside an intentional payoff hold (0.5–1.0 s) or a purposeful breath before a turn (0.6–1.5 s), keep one subtle living cue (slow drift, scale creep, light shift, or active cursor/stroke) so frames do not freeze into a slide.

## Timing, easing, and `SpringEasing` budget

A keyframe's `Easing` shapes the segment arriving at that keyframe. Assign distinct curves by role instead of reusing one global ease-out:

- **Entrances (arrive and settle):** Fast-out deceleration (`CubicEaseOut`, `QuarticEaseOut`, `ExponentialEaseOut`, or a long-form `KeyFrames` `SplineEasing` such as `{"X1": 0.16, "Y1": 1, "X2": 0.3, "Y2": 1}`) over roughly 0.25–0.70 s scaled to travel distance.
- **Exits (leave with momentum):** Accelerate out (`CubicEaseIn`, `QuarticEaseIn`) at roughly 65–75% of the entrance duration (0.18–0.40 s) so outgoing elements clear before the next hero lands.
- **Camera moves and continuous motion:** Symmetric S-curves (`SineEaseInOut`, `CubicEaseInOut`, or a gentle spline) for camera moves, so starts and stops do not snap awkwardly; `LinearEasing` only for continuous loops, constant-speed rotations, slow drift that runs across the whole shot, or progress ramps (`Pen.TrimStart`/`TrimEnd`, shader time); `HoldEasing` for deliberate rhythmic steps or hard cuts.
- **Overshoot budget and `SpringEasing`:** A long-form `KeyFrames` entry takes a tuned spring as `"Easing": {"$type": "[Beutl.Engine]Beutl.Animation.Easings:SpringEasing", "Mass": 1, "Stiffness": 300, "Damping": 24, "InitialVelocity": 0}` (~5% overshoot); `$kf` in `apply_edit` takes easing names only, and bare `"SpringEasing"` there means the defaults (~16% overshoot). Lower `Damping` bounces more. `BackEaseOut` overshoots by ~37.5%, so use a tuned spring or `SplineEasing` when targeting +4–8% (presets in `references/anti-slop.md`). **Spend overshoot sparingly:** limit visible bounce (+4–8% overshoot) to 1–2 payoff/tactile moments per film; keep data, error states, and calm luxury motion at 0% overshoot.
- **Choreography and reading time:** Stagger related entries by 40–120 ms (prefer uneven cadence with a slight pause before the key word, keeping total stagger under ~500 ms). Pair primary moves with restrained secondary follow-through (`TextBlock.Spacing` convergence, 3–8% scale settle, `Pen.TrimEnd` 0→100). Give ~20-character phrases >= 1.2 s total on screen (>= 0.45 s readable hold) and 2-word phrases >= 0.5 s.

## Typography, one world, and sound restraint

- **Type as an event, not an opacity fade:** Prefer whole-word entrances on speech/beat cadence from a slight offset with `Blur` clearing (3–6 px → 0) or crisp cuts rather than bare opacity fades; reserve letter-by-letter typing strictly for actual product input fields.
- **Per-word motion stays in one `TextBlock`:** Set `SplitByCharacters` and let an effect move the parts instead of splitting a line into Elements. `DelayAnimationEffect` with `Unit: Words` brings words in one after another (`get_examples(name: "insert-text-word-stagger")`); `DelayMode: Total` caps the whole cascade, so use it for more than five or six words. `RangeAnimatorEffect` moves, scales, fades, or colors chosen words (`insert-word-synced-caption`). Settings are in section 2 of `references/anti-slop.md`.
- **Typography hierarchy:** Check `list_fonts` before accepting a fallback. Keep headline/body weights regular-to-medium (400–550) and drive hierarchy with scale (headline ~7–11% H, supporting ~5–7% H, one hero figure ~22–29% H per film, readable UI text >= 4% H) and tighter display tracking rather than bolding everything. Never re-center surviving words during a phrase swap, and avoid lone serif-italic accent words inside sans copy.
- **Color and effect economy:** Use one accent hue with one consistent meaning (e.g., active/arriving) and spend effects (`Bokeh`, `DropShadow`, subtle `Bloom`, `FilmGrain`) to separate depth—not as uniform wallpaper.
- **Sound restraint:** When scoring or placing SFX, align key transitions with `analyze_audio_rhythm` markers, keep impact hits to 1–3 chosen moments rather than hitting every cut, duck music by ~6–10 dB during reading, and consider a brief silence before the biggest move. For the mix, read `beutl-agent-sound-design`.

## Build order and honest visual review loop

1. **Build the hardest beat first:** Author the hero moment and its toughest transition first, render `render_still` frames, and verify legibility and staging before building the rest of the timeline.
2. **Inspect across four lenses:**
   - *Thumbnail legibility:* Render a low-`renderScale` storyboard (e.g., `0.35`) to confirm the main claim reads at small size.
   - *Cover-the-text & cover-the-logo checks:* With text covered, does each frame still show a composed picture rather than a flat card? With branding swapped, does it still belong to this brief?
   - *Boundary / mid-change frames:* Sample `cut - 2f .. cut + 1f` and mid-transitions with `render_storyboard` / `render_still` to catch blended half-states, dead pauses before cuts, or blank gaps.
   - *Objective scene sweep:* Run `check_scene`; inspect visual findings (`text_outside_title_safe`, `text_overlap`, `text_reading_time`, `static_stretch`, `blank_span`) in rendered frames, inspect `audio_missing_or_unreadable` and `audio_clip_silent` via the finding's element, time range, peak/detail, and clip source, and use `measure_audio_loudness` separately for mix-level loudness. Read `motionEasings` for easing use and segment counts; `linear_easing_majority` points to Elements whose eased motion is mostly linear, and `unanimated_clip` points to clips nothing in the document animates, though linear easing is often right for constant motion.
3. **Describe before judging, never self-certify:** Summarize what each storyboard frame actually shows in one plain sentence before critiquing what fails first. Never claim a render is "verified" or "clean" from tool success flags alone.
4. **Fix in priority order:** (1) broken/untrue content → (2) idea & clarity → (3) beat handoffs → (4) hierarchy & scale → (5) timing & easing → (6) surface & finish → (7) sound polish. Do not tweak easing curves while the staging or idea is still unclear; re-render to verify each fix.
