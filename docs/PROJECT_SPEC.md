# Windows 11 Dynamic Island — Phase 1 Project Specification

## 1. Product Summary
A native, lightweight, hardware-accelerated desktop utility for Windows 11 built in C# (.NET 8/9) with WPF. The application creates a floating "Dynamic Island" anchored just below the top bezel of the display. It smoothly morphs between system status, an interactive calendar glance, Spotify/media playback, an on-demand voice-activated companion, and an automatic gaming FPS/hardware telemetry chip.

---

## 2. Target Design Standards & Dimensions
* **Screen Placement**: Floating capsule centered horizontally, top offset: `14px` from the primary monitor's upper edge.
* **Palette**: Deep matte obsidian glass (`#0B0C10` with 94% opacity), specular white border (`1px solid rgba(255, 255, 255, 0.12)`), subtle vertical drop shadow (`blur: 24px, offset-y: 6px, opacity: 0.5`).
* **Physics & Curves**:
  - Elastic spring easing: `cubic-bezier(0.16, 1.0, 0.3, 1.0)`.
  - Dynamic corner radius formula: $Radius = \min(Height / 2, 28\text{px})$. Never interpolate down from `9999px` to prevent square-corner artifacts mid-transition.

### Dimension Matrix
| Mode | Width | Height | Corner Radius | Trigger Condition |
| :--- | :--- | :--- | :--- | :--- |
| **Resting Pill** | 168px | 36px | 18px | System idle, no game running, music paused |
| **Calendar Deck** | 360px | 180px | 28px | Mouse hover over Resting Pill (>150ms dwell) |
| **Compact Music** | 270px | 38px | 19px | Windows media playing (minimized work state) |
| **Expanded Music** | 360px | 180px | 28px | Click / hover on Compact Music Pill |
| **Companion Voice**| 350px | 70px | 28px | 1.5s hover dwell or hotkey (`Alt + Space`) |
| **Gaming Telemetry**| 290px | 34px | 17px | Fullscreen DirectX/Vulkan game detected |

---

## 3. Visual & Functional Specifications

### 3.1 Resting State
* Content: Digital time (e.g., `3:55 PM`), a muted vertical divider (`#33FFFFFF`), and current weather condition (`☁️ 21°`).
* Action: Hovering for 150ms expands into the Calendar Deck. Hovering for 1.5s awakens the Voice Companion.

### 3.2 Calendar Deck
* **Left Sub-Card**: Inset dark rounded tile (`#16171D`) showing the terracotta month & year (`JUNE 2026`), giant bold white day numeral (`4`), and muted day of week (`Thursday`).
* **Right Calendar Grid**: Authentic monthly calendar view showing 28–31 days, `S M T W T F S` headers with red weekend indicators, and the active date marked with an orange/terracotta circular badge.
* **Right Rail**: 3-dot pagination indicator with an orange accent allowing quick paging between Calendar and Music decks.

### 3.3 Dual-Tier Music Controller
* **Source**: Hooks directly into Windows Global System Media Transport Controls (GSMTC). Zero third-party web APIs.
* **Compact Music Pill**:
  - Small album thumbnail with an embedded mini Spotify logo badge.
  - Track title & artist in single-line ellipsis format.
  - Animated 6-bar audio visualizer pulsing when media status is `Playing`.
* **Expanded Music Deck**:
  - High-res cassette / album artwork tile with Spotify badge.
  - Full title (`Good Tonight x Chrissy`), artist (`Dreamkid`), live visualizer bars.
  - Interactive scrub bar with current time (`0:18`) and remaining time (`-3:26`).
  - Transport controls: Previous Track, Play/Pause toggle pill, Next Track.

### 3.4 On-Demand Voice Companion
* **Summon Only**: Companion is invisible when idle. It appears only when listening.
* **Avatar**: Stylized cyber-puppy vector face with animated cyan LED visor eyes and ear twitches.
* **Speech Engine**: Offline Vosk ASR using `vosk-model-small-en-us` (~40MB). Zero cloud dependencies.
* **Actions**:
  - **Speak to Open**: Parses target application keywords (e.g., *"open steam"*, *"open browser"*, *"open terminal"*) and executes the process.
  - **Speak to Type**: Real-time dictation injecting recognized words into the active foreground window via `SendInput`.
  - Automatically collapses back to Resting/Music pill once speech completes.

### 3.5 Gaming Telemetry Chip
* **Detection**: Background thread checks active foreground window PID against known game executables or fullscreen DXGI/Direct3D hooks.
* **Telemetry**: High-contrast monospace pill reading: `[🎮 Cyberpunk 2077 | 120 FPS | GPU 64°C | CPU 45%]`.
* **Behavior**: Locks in place without expanding on accidental mouse graze to prevent blocking game visuals.
