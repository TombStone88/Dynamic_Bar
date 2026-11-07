# Windows 11 Dynamic Island — Design System & Visual Specification

## 1. Design Philosophy & Visual Tokens
The Dynamic Island follows Windows 11 Fluent Design merged with Apple Dynamic Island physics. It acts as an obsidian glass capsule floating right under the top display bezel, using deep blacks, frosted glass refraction, and hairline specular borders.

### Color Tokens (Matte Obsidian Theme)
* **Island Shell Background**: `#EE0B0C10` (Deep obsidian black, 94% opacity)
* **Glass Border / Rim**: `1px solid rgba(255, 255, 255, 0.12)`
* **Primary Text / Digits**: `#F0F0F0` (High contrast off-white)
* **Secondary Text / Labels**: `#8E8E93` (Muted silver-grey)
* **Muted Dividers & Grid Rails**: `rgba(255, 255, 255, 0.15)`
* **Drop Shadow (Contact & Depth)**: `rgba(0, 0, 0, 0.55)` with `Blur: 24px, Y-Offset: 6px, Spread: 0`

### Accent Colors
* **Terracotta / Rust (Calendar Accent)**: `#FFD57357` (Used for month label, active date highlight pill, and pagination active dot)
* **Weekend Inactive (Sunday/Saturday)**: `#E05A47`
* **Spotify Emerald**: `#1DB954`
* **Companion Visor Cyan**: `#00E5FF`
* **Gaming FPS Emerald**: `#10B981` (Shifts to Amber `#F59E0B` if FPS drops below 45)

---

## 2. Geometry & Spacing Rules

* **Top Screen Offset**: Exactly `14px` gap from the top screen bezel. It must **never** be attached flush to the screen edge.
* **Horizontal Positioning**: Perfectly centered on the primary monitor (`X = (ScreenWidth - Width) / 2`).
* **Continuous Curvature Formula**:
  $$Radius = \min\left(\frac{Height}{2}, 28\text{px}\right)$$
  - For compact modes ($Height \le 38\text{px}$): Strictly dynamic half-height capsule radius.
  - For expanded decks ($Height > 38\text{px}$): Smoothly scales to a maximum squircle radius of `28px`.
  - **Rule**: Never use `border-radius: 9999px` to prevent square-corner artifacts during spring overshoot animations.

---

## 3. Component Dimensions & Hierarchy

```
+-------------------------------------------------------------+
| RESTING PILL                                                |
| Size: 168px x 36px | Radius: 18px                           |
| Content: [3:55 PM]  |  [☁️ 21°]                             |
+-------------------------------------------------------------+

+-------------------------------------------------------------+
| COMPACT MUSIC PILL                                          |
| Size: 270px x 38px | Radius: 19px                           |
| Content: [Thumb + Spotify] [Track - Artist] [|||||| EQ]     |
+-------------------------------------------------------------+

+-------------------------------------------------------------+
| GAMING TELEMETRY CHIP                                       |
| Size: 290px x 34px | Radius: 17px                           |
| Content: [🎮 Cyberpunk 2077] [120 FPS] [GPU 64°C]           |
+-------------------------------------------------------------+

+-------------------------------------------------------------+
| CALENDAR DECK (EXPANDED)                                    |
| Size: 360px x 180px | Radius: 28px                          |
| Layout:                                                     |
| [ Left Inset Card ]  [ Monthly Day Grid 7x5 ]  [ Dots Rail ]|
| - JUNE 2026          - S  M  T  W  T  F  S     - (·)        |
| - 4 (Large)          - 1  2  3 [4] 5  6  7     - (•) Active |
| - Thursday           - ...                     - (·)        |
+-------------------------------------------------------------+

+-------------------------------------------------------------+
| EXPANDED MUSIC DECK                                         |
| Size: 360px x 180px | Radius: 28px                          |
| Layout:                                                     |
| [ Cassette Art + Badge ]  [ Title / Artist / 6-Bar Visual ] |
| [ 0:18 ------------------- Progress ---------------- -3:26 ] |
| [   |<<               [  ||  ]               >>|   ]        |
+-------------------------------------------------------------+

+-------------------------------------------------------------+
| VOICE COMPANION DECK                                        |
| Size: 350px x 70px | Radius: 28px                           |
| Layout:                                                     |
| [ Cyber-Puppy Avatar ] [ Live Waveform Bars ] [ Status/Text]|
+-------------------------------------------------------------+
```

---

## 4. Typography System

* **Primary Font**: `Segoe UI Variable Display` (Windows 11 native)
* **Body / Glance Font**: `Segoe UI Variable Text`
* **Telemetry & Counters**: `Cascadia Code` or `Consolas` (Monospace for numerical stability)

### Type Hierarchy
| Element | Font Weight | Size | Color |
| :--- | :--- | :--- | :--- |
| **Resting Clock** | SemiBold | `12.5px` | `#F0F0F0` |
| **Resting Weather** | SemiBold | `12.5px` | `#F0F0F0` |
| **Calendar Big Day** | Black (900) | `36px` | `#FFFFFF` |
| **Calendar Month/Year** | Bold (700) | `9px` | `#FFD57357` (Terracotta) |
| **Calendar Weekday** | Medium | `10px` | `#888888` |
| **Calendar Grid Numbers** | SemiBold | `11px` | `#E0E0E0` |
| **Track Title** | SemiBold | `13px` | `#FFFFFF` |
| **Track Artist** | Regular | `11px` | `#8E8E93` |
| **Scrub Timestamps** | Medium (Mono)| `10px` | `#777777` |
| **FPS Counter** | Bold (Mono) | `12px` | `#10B981` (Emerald) |

---

## 5. Animation Dynamics & Easing Curves

* **Expansion Spline**:
  - `KeySpline = "0.16, 1.0, 0.3, 1.0"` (Duration: `280ms`)
  - Fast acceleration out of the resting state, dynamic overshoot buffer, smooth deceleration.
* **Collapse Spline**:
  - `KeySpline = "0.25, 1.0, 0.5, 1.0"` (Duration: `200ms`)
  - Clean, snappy return to the resting pill.
* **Content Fade Dynamics**:
  - Outgoing slot: `Opacity 1.0 -> 0.0` within `80ms`.
  - Incoming slot: `Opacity 0.0 -> 1.0` within `180ms` (delayed by `60ms` so text only fades in after the pill container has finished 70% of its size expansion).

---

## 6. Micro-Interactions & States
1. **Accidental Hover Guard**: 
   - Moving the cursor quickly past the top bezel does **not** trigger the island.
   - Expansion requires an active mouse hover dwell duration of $\ge 150\text{ms}$.
2. **Long Hover Dwell (Voice Summon)**:
   - Keeping the mouse still on the resting pill for $\ge 1.5\text{s}$ expands into the Cyber-Puppy Voice Deck.
3. **Paging Indicator**:
   - The 3 vertical dots on the right of the expanded deck allow toggling between Calendar and Music views. Clicking an inactive dot triggers a smooth horizontal slide transition.
