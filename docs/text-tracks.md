# Text tracks

`audio` and `video` elements hold timed text tracks from `track` elements and from script. Cues become active and inactive as playback and seeking move the position, and fire their events, as the WHATWG HTML Standard section "Timed text tracks" specifies. Starling does not draw cues.

`TextTrack`, `TextTrackList`, `TextTrackCue`, `TextTrackCueList`, `VTTCue` and `VTTRegion` are exposed in windows. `TrackEvent.track` accepts a `TextTrack`.

## Load WebVTT files with track elements

- Each `track` child of a media element adds its `track.track` to `textTracks`, before script tracks, in tree order. `kind`, `label`, `srclang` and `id` set the track's attributes, also after a change.
- A new track is `disabled`. Without user preferences, automatic selection shows the first `subtitles` or `captions` track with `default`, and the first `descriptions` track with `default`. A `chapters` or `metadata` track with `default` becomes `hidden`.
- A track that is not `disabled` fetches its `src` with the `track` destination and the media element's `crossorigin` setting.
- The W3C WebVTT parser (section 6.1) reads cue identifiers, timings, text and the `vertical`, `line`, `position`, `size` and `align` settings. It skips `NOTE`, `STYLE` and `REGION` blocks, and cues with invalid timings.
- A file parses, `readyState` becomes `LOADED` (2) and `load` fires at the element. A network error, a response the page cannot read, or a file without the `WEBVTT` signature sets `ERROR` (3) and fires `error`.
- A new `src` empties the cues and loads again. Removing the element removes its track and fires `removetrack`.
- `cuechange` fires at the track, then at its `track` element.

## Add tracks and cues from script

- `addTextTrack(kind, label, language)` adds a track in `hidden` mode to `textTracks` and fires `addtrack` at the list. An unknown kind throws a `TypeError`.
- `new VTTCue(startTime, endTime, text)` makes a cue with the WebVTT defaults of the W3C WebVTT specification section 7.1. `line` and `position` read `"auto"` until set. A `position` or `size` outside 0 to 100 throws `IndexSizeError`.
- `addCue()` moves a cue from any other track. `removeCue()` throws `NotFoundError` for a cue of another track.
- `cues` and `activeCues` list cues by start time, then by later end time, then by the order they were added. Both are `null` while the track is `disabled`.
- Setting `endTime` to `NaN` or `-Infinity` throws a `TypeError`. `Infinity` makes an unbounded cue.
- Mode changes in one task fire one `change` at `textTracks`.

## Playback and seeking update active cues

The element runs the "time marches on" steps after each frame that moves playback, after each seek, and when a cue, its times or a track mode change.

- A cue is active while `startTime <= currentTime < endTime` and its track is `hidden` or `showing`.
- A cue that becomes active fires `enter`. A cue that stops being active fires `exit`. Each track with such a cue then fires one `cuechange`.
- A cue that starts and ends between two frames of normal playback fires `enter` and `exit` in the same step. A seek past a cue fires neither.
- Events fire in cue time order. Cues with the same time follow cue order, with `enter` before `exit`.
- When normal playback leaves a cue with `pauseOnExit`, the element pauses at that frame's position.
- Removing a cue, disabling its track, or a new load clears the active flag without `exit`.

## Limits

- Changes take effect at once. `activeCues` shows the change in the same script, not from the next task.
- Cues are not drawn. Text track rendering waits for a renderer design.
- The WebVTT parser reads a whole file once. It keeps no regions, stylesheets or cue text markup. `getCueAsHTML()` is absent.
- The media element's blocked-on-parser flag, the list of pending text tracks and the user's caption preferences are absent. Text tracks do not delay the `canplay` ready states.
- `inBandMetadataTrackDispatchType` is empty, and `TextTrack.sourceBuffer` is `null`. Media resources expose no in-band text tracks.
