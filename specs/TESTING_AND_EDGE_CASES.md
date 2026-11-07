# Windows 11 Dynamic Island — Testing & Edge Cases

## 1. UI & Visual Verification Checklist
* [ ] **Curvature Continuity**: Inspect transitions in slow motion. Verify that `CornerRadius` transitions smoothly without ever dropping to a square 90° angle mid-animation.
* [ ] **Bezel Anchor Stability**: Ensure the island never jumps or shifts vertically during expansion. The top edge must remain anchored at `Top = 14px`.
* [ ] **Zero Window Stutter**: Ensure the root OS window is never resized. Check GPU performance counters in Task Manager to verify stable 60–120 FPS UI compositing.
* [ ] **DPI Awareness**: Verify scaling on 100%, 125%, 150%, and 200% Windows display scaling settings without blurriness or layout distortion.

---

## 2. Interaction & Focus Edge Cases
* [ ] **No-Focus-Stealing Test**: Open Notepad and start typing. Hover and click the island's media play/pause button. Ensure the cursor remains focused inside Notepad without interrupting keystrokes.
* [ ] **Accidental Hover Filter**: Quickly sweep the mouse across the resting pill. Verify that a dwell duration under 150ms does not trigger the full calendar expansion.
* [ ] **Fullscreen Video Handling**: When playing a fullscreen YouTube or Netflix video in a browser, ensure the Island does not sit on top of the video unless hovered.

---

## 3. Subsystem Edge Cases
* [ ] **No Media Session Active**: If Spotify or the browser is closed, the island must gracefully fall back to the Resting state (`Clock | Weather`) without throwing null-reference exceptions.
* [ ] **Microphone Disconnection**: If the default audio recording device is disconnected while the voice engine is running, the app must catch the exception, release the audio buffer, and remain functional.
* [ ] **Game Exiting / Minimizing**: When Alt-Tabbing out of a game to the desktop, the island must immediately collapse from the Gaming telemetry chip back to the Resting or Music state.
