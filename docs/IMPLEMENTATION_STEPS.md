# Windows 11 Dynamic Island — Step-by-Step Implementation Guide

## Step 1: Solution Scaffolding & Dependencies
1. Create a new WPF Application targeting `.NET 8.0` (or `.NET 9.0`) named `DynamicIsland.App`.
2. Add the required NuGet dependencies:
   - `Microsoft.Windows.SDK.NET.Ref` (for GSMTC media session access)
   - `Vosk` (offline speech recognition)
   - `NAudio` (microphone audio streaming)
   - `LibreHardwareMonitorLib` (hardware thermals and sensor polling)
3. Download the lightweight English model (`vosk-model-small-en-us`) and copy it to `Assets/Models/vosk/` with build action set to `Copy if newer`.

---

## Step 2: Native Window & Shell Setup
1. Define the master window in `MainWindow.xaml`:
   - Set fixed bounds (`500x260`), `AllowsTransparency="True"`, and position at `Top = 14`.
   - Implement `User32.cs` with `SetWindowLongPtr` to enforce `WS_EX_TOOLWINDOW` and `WS_EX_NOACTIVATE`.
2. Implement `<Border x:Name="IslandShell">` with default resting properties:
   - Width: `168`, Height: `36`, CornerRadius: `18`, Background: `#EE0B0C10`.
3. Add keyframe splines in `Window.Resources` for `Width`, `Height`, and `CornerRadius` using spline coordinates `KeySpline="0.16, 1, 0.3, 1"`.

---

## Step 3: Implement Core UI Slots
Inside `IslandShell`, set up the mutually exclusive content slots:
1. **Resting Slot**: TextBlock for clock + hairline divider + weather icon and temperature.
2. **Calendar Slot**: 
   - Left column: Inset terracotta card (`#16171D`) showing month, day number, and weekday name.
   - Right column: `UniformGrid` (7 columns) rendering days of the current month with weekend highlights and active date circle.
   - Right side: 3-dot vertical pagination rail.
3. **Music Slot (Compact & Expanded)**:
   - Cassette artwork with mini Spotify icon.
   - Track label, artist label, 6-bar dynamic equalizer.
   - Timeline scrub bar and circular playback control buttons.
4. **Voice Slot**:
   - Cyber-puppy vector avatar with blinking visor eyes.
   - Live audio wave visualizer bars and recognition text preview.
5. **Gaming Slot**:
   - Monospace telemetry chip with game title, FPS number, and GPU thermals.

---

## Step 4: Wire Media Subsystem (GSMTC)
1. Instantiate `GlobalSystemMediaTransportControlsSessionManager.RequestAsync()`.
2. Bind playback events to update the island:
   - If music starts playing and the island is in Resting mode, transition to `CompactMusic`.
   - If music stops and no user interaction is active, transition back to `Resting`.
3. Wire playback buttons (Play, Pause, Skip Next, Skip Previous) directly to current session methods.

---

## Step 5: Wire Voice Engine & App Shortcuts
1. Initialize `VoskRecognizer` on an asynchronous background task.
2. Bind `WaveInEvent` with buffer size set to 100ms for immediate audio throughput.
3. Configure command routing:
   - `"open steam"` → `Process.Start("steam://open/main")`
   - `"open browser"` → `Process.Start("https://google.com")`
   - `"open code"` → `Process.Start("code")`
   - Unmatched sentences in dictation mode → route directly through Win32 `SendInput`.

---

## Step 6: Wire Foreground Game Detection
1. Set up a low-overhead background timer (every 1.5–2 seconds).
2. Query `GetForegroundWindow()` → retrieve process file path.
3. If the process path contains `steamapps`, `Epic Games`, or matches known game binaries:
   - Transition Island to `Gaming` state.
   - Query GPU temperature and framerate telemetry.
4. When game window loses foreground focus, return smoothly to `Resting` or `CompactMusic`.
