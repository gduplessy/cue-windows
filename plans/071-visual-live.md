# 071 • Visual Intelligence — live window

Depends on 070. Start only on explicit selection during an active Cue call.

- Capture a selected application window through Windows Graphics Capture. Bound frame processing and drop stale frames. Never fall back to desktop capture. Support narrowing to a participant region.
- Show capture status, recent movements and a stop action in the HUD. Keep live analysis local. Align new transcript segments and remote audio with the capture clock.
- Stop on call end, pause, target closure, review closure, cancellation or worker failure. Do not resume automatically. No frame files.
- Test source loss, selection, frame delivery, cancellation and repeated starts against a controlled test window. Reserve real meeting-app validation for an authorized call.
