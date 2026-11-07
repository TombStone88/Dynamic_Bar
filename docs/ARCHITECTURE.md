# Windows 11 Dynamic Island — Architecture & Technical Design

## 1. Window Composition & Win32 Interop

To achieve fluid, stutter-free 120 FPS morphing, the OS-level window dimensions must **never** be resized at runtime (resizing native Win32 windows forces complete DWM surface reallocations and causes jitter).

### Window Setup Pattern
* Create a single, transparent, borderless master WPF window:
  - `WindowStyle = WindowStyle.None`
  - `AllowsTransparency = true`
  - `Background = Brushes.Transparent`
  - `Topmost = true`
  - Fixed size: `Width = 500`, `Height = 260`, positioned at `Top = 14`, horizontally centered.
* All visual animations, morphing, and corner radii are handled exclusively by an internal XAML `<Border x:Name="IslandShell">`.

### Win32 Extended Window Styles (`WS_EX`)
Apply during `OnSourceInitialized` via `SetWindowLongPtr`:
* `WS_EX_TOOLWINDOW` (`0x00000080`): Hides the window from `Alt + Tab` and the Windows Taskbar.
* `WS_EX_NOACTIVATE` (`0x08000000`): Prevents the window from stealing focus when clicked (ensures background apps stay active while clicking media controls or dictating text).

---

## 2. State Machine & Transitions

The application is controlled by a central UI state machine:

```
[RESTING PILL] (168x36, r=18)
      │
      ├─(Hover >150ms)──────> [CALENDAR DECK] (360x180, r=28)
      │                               ▲
      │                        (Switch via Dots)
      │                               ▼
      ├─(Media Detected)────> [COMPACT MUSIC] (270x38, r=19) ─(Click/Hover)─> [EXPANDED MUSIC] (360x180, r=28)
      │
      ├─(Hover 1.5s / Hotkey)─> [VOICE COMPANION] (350x70, r=28)
      │
      └─(Game Active)───────> [GAMING TELEMETRY] (290x34, r=17)
```

### Content Morphing Principle
* **Container expands first**: The black obsidian container stretches via keyframe splines.
* **Content crossfades cleanly**: The outgoing content fades to `Opacity = 0` in 80ms; incoming content fades to `Opacity = 1` with a slight 60ms delay to eliminate text stretching artifacts.

---

## 3. Subsystem Architecture

### 3.1 Media Subsystem (`MediaManager.cs`)
* Uses `Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager`.
* Subscribes to `CurrentSessionChanged` and `PlaybackInfoChanged`.
* Extracts track metadata, album art stream (`IRandomAccessStreamWithContentType`), and play/pause/skip status across Spotify, Chrome, Edge, and VLC.

### 3.2 Voice Subsystem (`VoiceEngine.cs`)
* Input: Audio captured at 16kHz Mono PCM via `NAudio.Wave.WaveInEvent`.
* Recognition: Offline processing via `Vosk.VoskRecognizer`.
* Dispatch:
  - Command mode: Process execution via `Process.Start()`.
  - Dictation mode: Keycode translation and injection via Win32 `SendInput`.

### 3.3 Game & Telemetry Subsystem (`GameDetector.cs`, `TelemetryMonitor.cs`)
* Polling timer (2-second interval) queries `GetForegroundWindow()` and checks process attributes.
* Frame timing and GPU telemetry read from DXGI performance counters / `LibreHardwareMonitorLib`.
