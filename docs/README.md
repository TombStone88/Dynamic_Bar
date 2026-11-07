# Dynamic Island for Windows 11 (Native WPF)

A lightweight, hardware-accelerated, floating Dynamic Island utility built natively for Windows 11 using .NET 8/9 and WPF. It replicates fluid spring physics, stays anchored below the top display bezel, and delivers seamless contextual morphing across system glance, calendar, media, voice assistance, and game telemetry modes.

---

## Features (Phase 1)

* **Detached Floating Shell**: Floats 14px below the top screen bezel with continuous capsule-to-squircle curvature (`border-radius: 17px` to `28px`) and zero corner-squaring artifacts.
* **Resting Glance**: Minimalist obsidian pill displaying a 12-hour clock, hairline divider, and live weather telemetry (`3:55 PM | ☁️ 21°`).
* **Terracotta Calendar Deck**: Expands on hover into an inset date card (`JUNE 2026 / 4 / Thursday`), full 28–31 day monthly grid with weekend accents, and pagination rail.
* **Dual-Tier Music Controller**: 
  * *Compact Mode*: Slim pill showing album artwork, track title, and animated equalizer bars.
  * *Expanded Deck*: Cassette cover art with Spotify badge, live 6-bar visualizer, scrub bar, and transport controls powered by native Windows GSMTC.
* **On-Demand Cyber-Puppy Voice Engine**:
  * Dormant until summoned via 1.5s hover dwell or global hotkey (`Alt + Space`).
  * Powered by offline Vosk ASR (`vosk-model-small-en-us`).
  * Features **Speak to Open** (app launching) and **Speak to Type** (direct keystroke injection).
* **Tactical Gaming Chip**: Automatically detects fullscreen DirectX/Vulkan windows and condenses into a low-profile monospace telemetry pill showing title, FPS, and GPU/CPU thermals.

---

## Project Structure

```text
DynamicIsland.Win11/
├── src/
│   ├── DynamicIsland.App/
│   │   ├── App.xaml
│   │   ├── App.xaml.cs
│   │   ├── MainWindow.xaml
│   │   ├── MainWindow.xaml.cs
│   │   ├── Controls/
│   │   │   ├── RestingPill.xaml
│   │   │   ├── CalendarDeck.xaml
│   │   │   ├── MusicDeck.xaml
│   │   │   ├── CompactMusicPill.xaml
│   │   │   ├── CompanionVoiceDeck.xaml
│   │   │   └── GamingChip.xaml
│   │   ├── Services/
│   │   │   ├── WindowManager.cs
│   │   │   ├── MediaManager.cs
│   │   │   ├── VoiceEngine.cs
│   │   │   ├── GameDetector.cs
│   │   │   └── PerformanceMonitor.cs
│   │   └── Native/
│   │       ├── User32.cs
│   │       └── DwmApi.cs
│   └── Assets/
│       ├── Models/vosk-model-small-en-us/
│       ├── Images/
│       └── Vector/
├── docs/
│   ├── DESIGN.md
│   ├── PROJECT_SPEC.md
│   ├── ARCHITECTURE.md
│   ├── IMPLEMENTATION_STEPS.md
│   └── TESTING_AND_EDGE_CASES.md
└── DynamicIsland.sln
```

---

## Prerequisites & Dependencies

* Windows 11 (Build 22000 or newer)
* [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
* Visual Studio 2022 (v17.8+) with *.NET desktop development* workload

### NuGet Packages

```xml
<ItemGroup>
  <!-- Windows Runtime APIs (GSMTC Media Control) -->
  <PackageReference Include="Microsoft.Windows.SDK.NET.Ref" Version="10.0.22621.38"/>
  
  <!-- Offline Speech Recognition -->
  <PackageReference Include="Vosk" Version="0.3.38"/>
  <PackageReference Include="NAudio" Version="2.2.1"/>

  <!-- Hardware Telemetry / Performance Monitoring -->
  <PackageReference Include="LibreHardwareMonitorLib" Version="0.9.3"/>
</ItemGroup>
```

---

## Build & Run

```bash
# Clone the repository
git clone https://github.com/your-username/dynamic-island-windows.git
cd dynamic-island-windows

# Restore dependencies
dotnet restore

# Build in Release mode
dotnet build -c Release

# Run the app
dotnet run --project src/DynamicIsland.App
```
