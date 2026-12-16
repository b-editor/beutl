---
name: beutl-agent-sound-design
description: Design and mix sound in Beutl—layering voice, effects, and music, sidechain ducking, placing hits and swells on the picture, fades, EQ, and checking the mix with measurements.
---

# Sound Design in Beutl

Use this skill when a video needs sound beyond one music loop: layering voice, effects, and music, ducking music under speech, placing sounds on picture moments, and checking levels. Read `beutl-agent-timeline-from-shotlist` for the editing contract and delivery targets. Agents cannot hear rendered audio, so this skill relies on measurements. Numbers here are starting points; adjust them by measurement.

## 1. Decide the arc first

Decide what carries the piece: voice, music, or effects. Decide where it is quiet. Use at most 1 to 3 hero hits rather than a hit on every cut, and leave a short silence before the biggest moment. Mark each picture moment (cut, landing, reveal, click) before adding sound, and put a scene marker on each section so later measurements line up.

## 2. Use three layers: voice, effects, and music

Put voice, effects, and music on their own timeline rows. Give each sound its own Element on the right layer, and name Elements and objects by content (`Voice`, `Hit ...`, `Music ...`). Start levels with the voice as the anchor: voice at 0 dB (`Gain` 100), music below it, and effects sized for their weight. `Gain` is percent of the source file's amplitude:

| dB | percent |
| --- | --- |
| -3 | 71 |
| -6 | 50 |
| -10 | 32 |
| -12 | 25 |
| -18 | 13 |
| -20 | 10 |

Music under speech is commonly 15 to 20 dB below the voice, and music without speech sits much closer. With ducking (section 3), this is the level after the reduction: set the music's `Gain` for the parts without speech, and let the ducking do the rest. Check the levels by measurement, because files differ in loudness.

## 3. Duck the music under speech

Use `DuckingEffect` on the music; a `CompressorEffect` has no sidechain and does not duck. `SourceLayers` holds TimelineLayer Ids, not ZIndex values or Element Ids.

1. Get the Id of the voice's layer. Look in `Layers` of `read_document` for the entry with the voice's `ZIndex` and use its `Id`. A row has no entry until something changed it; then add one with a patch such as `{"Layers":[{"ZIndex":0,"Name":"Voice"}]}` and read its `Id` from `read_document`, because `createdIds` does not list it. Do not add a second entry for a row: only the first one counts.
2. Patch the music SourceSound's `Effect` with this object, replacing `<voice-layer-id>` with the voice layer Id. When the sound already has effects, patch that group by its `Id` and add only the `DuckingEffect` to its `Children`, so the others stay:

```json
{
  "$type": "[Beutl.Engine]Beutl.Audio.Effects:AudioEffectGroup",
  "Children": [
    {
      "$type": "[Beutl.ProjectSystem]Beutl.Audio.Effects:DuckingEffect",
      "SourceLayers": ["<voice-layer-id>"],
      "Threshold": -24,
      "Reduction": 8,
      "Attack": 30,
      "Release": 300
    }
  ]
}
```

`Threshold` is the source peak level in dBFS (default -24); the detector reads the source layer's output after its gain and effects. For speech, reductions of about 8 to 12 dB, attack 20 to 50 ms, and release 250 to 500 ms are common. An Id of a layer that does not exist is ignored and ducks nothing. Use gain keyframes on the music only for single, intended moves such as a deliberate drop before a reveal.

## 4. Place effects on the picture

- **Sharp sounds (click, impact):** Put the onset on the frame of the contact, or up to one frame earlier. `analyze_audio_rhythm(path: ...)` returns strong onsets in file-relative seconds; its analysis grid is 512 samples (about 11 ms at 48 kHz), and a hit at 0.75 s was reported at 0.7467 s.
- **Swelling sounds (whoosh, riser):** Put the peak on the cut or the fastest moment, so the file starts earlier; a lead-in of 1 to 3 frames is this pre-roll. `analyze_audio_rhythm` reports an onset near the swell, not the exact peak (a whoosh peaking at 0.80 s was reported at 0.7893 s). Find the peak with `measure_audio_loudness(path: ..., sections: [...])` in short sections (5 to 20 ms) and take the loudest; noise makes this approximate (a few tens of ms), so use a sharp hit when exact frame timing matters.
- **Timing formula:** with the file's `OffsetPosition` and `Speed` (percent, `100` = 1x), a file event at `fileTime` lands on the timeline at `Start + (fileTime - OffsetPosition) / (Speed / 100)`. To place it at timeline `Hit` (seconds): `Start = Hit - (fileTime - OffsetPosition) / (Speed / 100)`. If `Start` would be negative, start at 0 and raise `OffsetPosition` to `fileTime - Hit * (Speed / 100)`. Example: `fileTime 1.2`, `OffsetPosition 0.2`, `Speed 80`, `Hit 2.0` gives `Start 0.75` and lands within 5 ms; for `fileTime 0.8`, `Hit 0.1`, `Speed 100`, `Start 0` and `OffsetPosition 0.7` lands at 0.1 s.
- **Weight and variation:** Match size and weight—a small UI move gets a small, quiet sound, not a hero hit. Vary repeated sounds with `Gain`, `Speed`, and `Pan` so they do not sound like a machine.

## 5. Clean edges and frequencies

- **Fades:** Short fades of about 5 to 20 ms on cut sounds prevent clicks; give the music a longer fade at its end. Add `FadeEffect` to the sound's `Effect.Children` with `FadeIn` and `FadeOut` as time strings such as `"00:00:00.020"` (both default to `00:00:00`). The fade covers the first `FadeIn` and last `FadeOut` seconds of the clip; when they would overlap they scale down proportionally. A 100 ms fade-in and 200 ms fade-out over a 1 s clip were verified by sections.
- **Equalizer:** The default 10-band `EqualizerEffect` has bands at 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, and 16000 Hz (Peak filters, Q 1.4). Make one or two small cuts in the music where speech sits, around 1 to 4 kHz, 2 to 4 dB down; read the band's Id and frequency from `read_document`, then patch that band by Id in `Bands`, for example `{"Id": "<band-id>", "Gain": -3}`. To change a band's frequency instead, set `Frequency` on the same entry; do not assume the preset's band order.
- **Voice and peaks:** For an uneven voice, add light `CompressorEffect` (low ratio, threshold above the quiet level); fix levels in the mix rather than normalizing each effect. Keep `LimiterEffect` (default ceiling -1 dBFS) only as a safety net, not as a mixing step.

## 6. Finding sounds

First use the user's files and the project's. When a sound is missing, read `media-asset-sourcing` for finding and downloading one with a license record. Never invent a file and never claim a license that was not read.

## 7. Check by measuring

Place a scene marker at each section and run `measure_audio_loudness(perMarker: true)`; compare speech sections with gaps. Use `measure_audio_loudness(sections: ...)` for named ranges and `measure_audio_loudness(layer: ...)` for each Element on a layer; `layer` measures the whole mix during those Elements, not that layer alone. To measure one layer alone, note the current flags in `Layers`, set `IsAudioMuted` on the other sounding layers with `apply_edit`, measure, and set the flags you changed back at once. `IsSolo` works too, but hides the picture of the other layers, and a layer that is already solo stays audible. Without the voice nothing ducks, so music measured alone shows its level before the reduction; judge the balance on the full mix. Run `check_scene` for `audio_clip_silent` and `audio_missing_or_unreadable`, and `check_scene(rhythmElementId: ...)` to check cuts against the music. Check the exported file's true peak with `export_video` or `measure_audio_loudness(path: ...)`, because lossy encoding can raise it. For delivery targets, follow `beutl-agent-timeline-from-shotlist`. Tell the user the sound was measured, not heard.
