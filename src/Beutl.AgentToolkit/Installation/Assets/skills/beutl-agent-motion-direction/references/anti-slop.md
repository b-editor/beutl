# Motion Direction Reference: Anti-Slop Tables, `SpringEasing`, and Visual Audit

Companion reference for `beutl-agent-motion-direction`. Use these tables as concrete starting values and diagnostic questions—not rigid scores or hard bans.

---

## 1. Easing curve presets, `SpringEasing`, and overshoot budget

- **`$kf` shorthand** in `apply_edit` accepts **easing names only** (e.g. `"CubicEaseOut"`, `"BackEaseOut"`, or bare `"SpringEasing"` for the default spring). It rejects a JSON object.
- **Long-form `KeyFrames` entries** also accept an object under `Easing`: a **`SplineEasing`** (`{"X1": ..., "Y1": ..., "X2": ..., "Y2": ...}` with `X1`/`X2` in `[0, 1]` and finite `Y1`/`Y2`) or a **`SpringEasing`** with its `$type` and parameters:

```json
{
  "$type": "[Beutl.Engine]Beutl.Animation:KeyFrame<[System.Private.CoreLib]System:Single>",
  "KeyTime": "00:00:00.8000000",
  "Value": 100,
  "Easing": {
    "$type": "[Beutl.Engine]Beutl.Animation.Easings:SpringEasing",
    "Mass": 1,
    "Stiffness": 300,
    "Damping": 24,
    "InitialVelocity": 0
  }
}
```

`Mass` and `Stiffness` must be above 0 and `Damping` 0 or more; omitted parameters take the defaults (1, 100, 10, 0). The spring plays over the whole segment as one nominal second, so the parameters set the shape and the gap between keyframes sets the speed. The springs below reach 90% of the target in the first 15–40% of the segment and spend the rest settling, so give them a longer segment than a plain ease-out (e.g. 0.6–1.0 s).

### Spring presets (`Mass` 1, `InitialVelocity` 0)

| Feel / Role | `Stiffness` / `Damping` | Overshoot | Use for |
| --- | --- | --- | --- |
| Crisp settle | 300 / 35 | 0% | Buttons, toggles, tight UI cards |
| Gentle settle | 100 / 20 | 0% | Calm brands, ambient settles |
| Hero payoff | 300 / 24 | ~5% | 1–2 payoff moments per film |
| Strong payoff | 250 / 20 | ~8% | A single tactile hit |
| Playful | 200 / 15 | ~14% | Playful/character promos only |
| Default (bare `"SpringEasing"`) | 100 / 10 | ~16% | Playful/character promos only |

To tune further, work from the damping ratio, `Damping / (2 * sqrt(Stiffness * Mass))`: 1 or more never overshoots, ~0.7 gives ~5%, ~0.5 gives ~16%. These figures need `InitialVelocity` 0 and `Stiffness / Mass` of 75 or more. Keep the ratio at 0.5 or more: below that, or with a softer spring, the motion may not settle before the segment ends and can stop abruptly.

### Spline and named presets

| Feel / Role | `Easing` value | Typical behavior | Use for |
| --- | --- | --- | --- |
| Crisp / Snappy UI | `{"X1": 0.16, "Y1": 1, "X2": 0.3, "Y2": 1}` | Fast arrival, 0% overshoot | Buttons, toggles, badges, tight UI cards |
| Standard settle | `{"X1": 0.22, "Y1": 1, "X2": 0.36, "Y2": 1.04}` | Decisive with subtle settle (~1%) | Hero cards, callouts, modal reveals |
| Tactile payoff | `{"X1": 0.175, "Y1": 0.885, "X2": 0.32, "Y2": 1.2}` | Noticeable single bounce (~6%) | 1–2 payoff moments per film |
| Playful / Elastic | `"BackEaseOut"` (~37.5% overshoot) or `"ElasticEaseOut"` | Large bounce / multi-oscillation | Playful/character promos only |
| Gentle / Calm | `{"X1": 0.25, "Y1": 0.1, "X2": 0.25, "Y2": 1}` or `"CubicEaseOut"` | Smooth, damped, 0% bounce | Calm brands, ambient settles |

### Overshoot budget

| Context | Overshoot target | Notes |
| --- | --- | --- |
| Data, charts, error states, calm luxury | 0% | Use a 0% spring preset or `CubicEaseOut`/`ExponentialEaseOut` |
| Standard UI feedback | 0–4% | Keep fast and unobtrusive |
| Hero payoff (1–2 per film max) | 4–8% | Reserve visible bounce so it carries emphasis |
| Playful celebration | 10–20% | Only when the brand voice is explicitly playful |

---

## 2. Timing, distance, and reading-time benchmarks (30 fps baseline)

| Dimension | Starting benchmark |
| --- | --- |
| Micro-feedback / icon | 0.10–0.22 s |
| Card / panel entrance | 0.25–0.45 s |
| Dramatic hero reveal / page shift | 0.45–0.85 s |
| Exit vs. entrance | 65–75% of entrance duration (`CubicEaseIn` / `QuarticEaseIn`) |
| Stagger gap | 40–120 ms (1–4 f), uneven cadence with extra gap before the key word; **total stagger < 500 ms** |
| Reading time (~20 chars) | >= 1.2 s total on screen (assembly + >= 0.45 s hold) |
| Reading time (2-word phrase) | >= 0.5 s total |
| Payoff / designed breath hold | 0.5–1.0 s payoff hold; 0.6–1.5 s purposeful breath with a living cue |
| End card hold | 0.6–1.4 s; final CTA beat <= 25% of total runtime |
| Distance scaling | Short moves (~50–100 px) ~0.8–1.0x base; long moves (~300–400 px+) ~1.4–1.8x base |

### Per-word text motion (`TextBlock.SplitByCharacters` = true)

| Goal | Effect | Key settings |
| --- | --- | --- |
| Words enter one after another | `DelayAnimationEffect` | `Unit` Words, `Delay` 40–120 ms; the child effect's keyframes describe one word |
| Line by line | `DelayAnimationEffect` | `Unit` Lines, also for text without spaces |
| Highlight the spoken word k of N (from 0) | `RangeAnimatorEffect` | `Unit` Words, `Smoothness` 0, `ColorAmount` 100 with a contrasting `Color`, `RangeStart` 0, `RangeEnd` 100/N; `RangeOffset` -100, then k × 100/N with `HoldEasing` |
| Keep spoken words colored | `RangeAnimatorEffect` | Same `Unit`, `Smoothness`, `ColorAmount` and `Color`; `RangeStart` and `RangeOffset` 0; `RangeEnd` 0, then (k + 1) × 100/N with `HoldEasing` |

---

## 3. Master lookup: AI default vs. motion director decision

### Page chrome & layout

| AI default (slop) | Director decision |
| --- | --- |
| Corner brand/film labels, tracked-caps kickers, `"01 / INTRO"` counters, BPM/FPS/timecode bars | Delete chrome; let the visual beat and ground shift mark chapters |
| Left-aligned headline + grey sub-line + right-side device held across shots | Stage a single full-frame picture or a centered/split event that transforms between beats |
| Equal-length feature tour cards swapped into identical coordinates | One hero per frame; vary beat lengths (accelerate through the middle, linger on the payoff) |
| Generic rounded UI card with placeholder names/stats | Use real captured product/media assets or clearly purposeful illustrative visuals |
| Pinned dock/pill frozen at identical coordinates for 3+ shots | Let a recurring motif move, scale, or change role at every seam |

### Cuts, transitions & stillness

| AI default (slop) | Director decision |
| --- | --- |
| Opacity crossfade between every scene | Hard cut mid-motion with a carried object, pose, color, or travel vector |
| Outgoing shot settles to a stop, then cuts; incoming shot starts from rest | Cut on peak velocity or lean-out acceleration; start frame 1 of the next shot already moving |
| Blank gaps (> 3 frames) or white flash / black dip between beats | Overlap exit and entrance by ~2 frames, or transition via a growing object / feathered wipe |
| Long frozen holds with zero motion | Keep one subtle living element (slow drift, scale creep, light shift, active stroke/cursor) |
| Fade to black ending or 3+ second web-footer lockup (logo + tagline + CTA + URL) | End cleanly in motion or on a crisp 0.6–1.4 s hold with the mark arriving by cause |

### Camera & 3D

| AI default (slop) | Director decision |
| --- | --- |
| Consecutive zoom-in on every shot ("cut -> zoom in" repeated) | Alternate camera moves (push -> pull / pan / framing cut); hold camera still when the subject moves or text is read |
| Text zoomed independently from the UI/subject it labels | Place subject and paired text under one shared `DrawableGroup` or `Scene3D` camera rig |
| Full UI window shrunk to ~30% width on an empty void | Magnify and crop one focused UI fragment (1.4–4x) so UI text stays >= 4% frame height |
| Decorative 3D tilt/orbits with no physical justification | Use `Scene3D` when spatial depth, parallax, mass, or lighting serves the story |

### Motion, easing & typography

| AI default (slop) | Director decision |
| --- | --- |
| One ease-out curve on every property, or `LinearEasing` on spatial moves | Assign curves by role: fast-out entrance, accelerating exit, S-curve camera, stepped/hold cuts, linear drift/progress |
| Bouncy spring on every entrance | Spend visible spring overshoot on 1–2 hero payoffs at most |
| Headline words fading in via opacity 0→100, or letter-by-letter typewriter headlines | Whole-word entrances on beat/speech rhythm from a slight offset with `Blur` clearing (3–6 px → 0) or crisp cuts; typing only inside real input fields |
| Bold weight everywhere, default tracking 0, pure `#000`, lone serif-italic word | Weight 400–550, clear scale hierarchy (headline 7–11% H, supporting 5–7% H, one hero number 22–29% H), negative display tracking, one typeface family |
| Surviving words re-centering when a line updates | Keep surviving words anchored; swap changed words cleanly |

### Color, effects & sound

| AI default (slop) | Director decision |
| --- | --- |
| Near-black ground + central radial glow + vignette + `Bloom` as wallpaper | Match ground to the brief/brand (light or dark); build surfaces with directional light and restrained depth cues |
| New unrelated visual effect on every beat; accent color scattered everywhere | One world per film; one accent hue = one meaning; optional single signal hue |
| Flat background loop with a hit SFX on every cut | Shape sound in arcs: 1–3 hand-picked hero hits, duck music 6–10 dB during reading, use brief silence before the biggest move |

---

## 4. "Works when" exceptions (contextual judgment)

Most tells above are problematic **by default**, not banned unconditionally:

| Usually a tell | Works when |
| --- | --- |
| Opacity dissolve / soft fade | Calm/reassuring brand voice, a single object fading, or a dissolve that carries meaning (memory, privacy) |
| Typewriter text with caret | Inside a real prompt/input field of the product being demonstrated (never for film headlines) |
| Soft gradient / glow orb | Part of the brand's actual material language or a localized light reaction to a specific event |
| Serif mixed with sans | The brand's own heading typeface used consistently in that role, never a lone italic accent word |
| Mostly empty frame / tiny text | A purposeful 0.6–1.5 s breath before a payoff or isolation after a matched cut, with one clear focal point |
| Static camera hold | While the subject itself animates cleanly or viewers are actively reading copy |
| Page chrome (corner counters, HUD brackets, BPM/FPS labels, web-footer clutter) | Only if the user explicitly requested a HUD/telemetry/spec-sheet aesthetic; otherwise avoid |

---

## 5. Pre-build plan check & post-render visual audit

### Before building (Plan Check)
- What is the **one thing** the viewer should remember, and what did you leave out on purpose?
- Does each beat cause the next (handoff), or is it a list of slides?
- Is the ground dark/light because of the brief, or out of habit?
- Which single frame is the screenshot-worthy hero moment? Build and `render_still` that beat first.

### After rendering (Honest Review Checklist)
1. **Plain description:** Write one sentence describing what each `render_storyboard` frame actually shows before critiquing.
2. **Cover tests:** Cover all text—does the visual still hold up? Swap the brand/colors—does the idea still belong specifically to this brief?
3. **Boundary frames:** Inspect `cut - 2f .. cut + 1f` and mid-transitions via `render_still` / `render_storyboard` for dead pauses, accidental double-exposures, anchor jumps, or blank gaps.
4. **Small-screen check:** Render `render_storyboard(renderScale: 0.35)` to confirm headlines and UI copy stay legible.
5. **Objective sweep:** Run `check_scene`; inspect visual findings (`text_outside_title_safe`, `text_overlap`, `text_reading_time`, `static_stretch`, `blank_span`) in rendered frames, inspect `audio_missing_or_unreadable` and `audio_clip_silent` via the finding's element, time range, peak/detail, and clip source, and use `measure_audio_loudness` separately for mix-level loudness. Read `motionEasings` for easing use and segment counts; `linear_easing_majority` points to Elements whose eased motion is mostly linear, and `unanimated_clip` points to clips nothing in the document animates, though linear easing is often right for constant motion.
6. **Fix order:** (1) broken/untrue → (2) idea/clarity → (3) beat handoffs → (4) hierarchy/scale → (5) timing/easing → (6) surface/finish → (7) sound polish. Re-render after fixes and never self-certify a render from tool success flags alone.
