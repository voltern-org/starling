# Text tracks

Scripts can add timed text tracks and WebVTT cues to `audio` and `video` elements. Cues become active and inactive as playback and seeking move the position, and fire their events, as the WHATWG HTML Standard section "Timed text tracks" specifies. Starling does not draw cues and does not load `track` elements.

`TextTrack`, `TextTrackList`, `TextTrackCue`, `TextTrackCueList`, `VTTCue` and `VTTRegion` are exposed in windows. `TrackEvent.track` accepts a `TextTrack`.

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
- `track` elements, WebVTT files and `getCueAsHTML()` are absent. `TextTrack.id` and `inBandMetadataTrackDispatchType` are empty, and `TextTrack.sourceBuffer` is `null`.
