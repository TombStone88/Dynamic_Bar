# Forensic System Audit Report: DynamicIsland Buddy Voice Pipeline

**Audit Date:** 2026-11-21  
**Operating System:** Windows 11 Pro (OS Build 22621+, 64-bit)  
**Hardware Environment:** AMD Ryzen 7 Processor, NVIDIA GeForce RTX 3050 Laptop GPU (6GB VRAM, CUDA 12.x)  
**Audit Purpose:** Comprehensive forensic root-cause analysis of voice recognition failures, process synchronization races, stale published directories, and unresponsive hotkey behavior.  
**Strict Directive:** Zero code redesign, zero new phonetic replacements, zero file deletion without user review.

---

## 1. Executive Summary: The Forensic Breakthrough

The investigation revealed that Buddy's severe speech recognition failures ("Open Chrome" $\rightarrow$ "oh been grown", "Search YouTube" $\rightarrow$ "Search You Do", and "Ctrl+Q" not responding) were **not** random speech hallucinations. They were caused by a compounding **triad of architectural bugs**:

1. **The Stale Published Binary Anomaly**:
   - The running application (`DynamicIsland.exe`, PID `17500`) was being executed from:  
     `src\DynamicIsland.App\bin\Release\net8.0-windows10.0.22621.0\win-x64\publish\DynamicIsland.exe`
   - File timestamp: **November 7, 2026** (File size: `403,968 bytes`).
   - The source code in `src/` and the Release build in `bin/Release/` were compiled on **November 21, 2026** (File size: `429,056 bytes`).
   - **Finding**: The active process was running a **2-week-old stale compilation** that completely lacked `BuddySpeechNormalizer.cs` and all recent fixes!

2. **The Whisper Startup Race & Vosk Fallback Trap**:
   - In `VoiceEngine.cs:109`, pressing `Ctrl+Q` fired a background task to launch the Faster-Whisper Python sidecar.
   - Starting Faster-Whisper on CUDA took **4.3 to 10.4 seconds**.
   - When the user spoke during those 4 seconds, `VoiceEngine.TranscribeAndEmitAsync` checked `CheckAvailabilityAsync()`, received `false`, and **immediately diverted the audio to the offline Vosk Kaldi engine**!
   - Vosk (trained on US English LibriSpeech) transcribed Indian English `[oː.bən ɡroʊm]` as **`"hope on grow"`** or **`"oh been grown"`**!

3. **The 10.6-Second Ollama Hang & Ctrl+Q Lockout**:
   - Because `"hope on grow"` did not match a fast-path command, it was forwarded to Ollama `qwen3:4b`.
   - Ollama spent **10,390 ms to 10,670 ms** generating reasoning content (`<think>...`).
   - While Ollama was executing, the UI was stuck in `UNDERSTANDING` state.
   - When the user pressed `Ctrl+Q` to try again, `VoiceEngine._isTranscribing` was still `true`, causing `VoiceEngine.FeedAudio` to **silently discard every incoming microphone byte**.
   - After 8 seconds, the session timed out with: `"No command heard. Press Ctrl+Q to try again."`

4. **The False "Uncertainty" Gating Loop**:
   - At 13:09:54, when Faster-Whisper was finally running and transcribed the user's speech literally as **`"Open Chrome."`**, Faster-Whisper scored its confidence at `0.44` (and later `0.59`).
   - Because `confidence < 0.60`, `whisper_service.py` set `is_uncertain: true`.
   - `MainWindow.xaml.cs:1185` saw `confidence < 0.65`, intercepted the command, and asked: **`"Did you mean \"open chrome\"?"`** instead of executing it!

---

## 2. Phase 1: Process & Environment Audit

### 2.1 Live Process Inventory
Captured via `Win32_Process` query at 13:13:20:

| Process Name | PID | Parent PID | Executable Path | Command Line |
| :--- | :--- | :--- | :--- | :--- |
| **`DynamicIsland.exe`** | **17500** | 4152 (`cmd.exe`) | `...\win-x64\publish\DynamicIsland.exe` | `.\DynamicIsland.exe` |
| **`python.exe`** | **9640** | 17500 (`DynamicIsland`) | `C:\Users\gokum\AppData\Local\Programs\Python\Python314\python.exe` | `python.exe "...\win-x64\publish\Assets\Scripts\whisper_service.py" --port 11435 --model base.en --device auto` |
| **`ollama.exe`** | **15692** | 20612 (Ollama tray) | `C:\Users\gokum\AppData\Local\Programs\Ollama\ollama.exe` | `"ollama.exe" serve` |

### 2.2 Network & Socket Port Bindings

| Port | Target Service | Owning PID | Process Name | Socket State | Forensic Observations |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`11434`** | Ollama Local LLM | **15692** | `ollama.exe` | `LISTENING` | Healthy; responsive on `http://localhost:11434/api/tags`. |
| **`11435`** | Faster-Whisper Sidecar | **9640** | `python.exe` | `LISTENING` | Owned by PID 9640; 8 trailing sockets in `TIME_WAIT` status due to rapid restart attempts. |

### 2.3 Port Collision Anomaly
At 13:09:31 and 13:09:52, `buddy.log` recorded:
```
[FasterWhisperService] Fatal: Failed to bind to 127.0.0.1:11435: [WinError 10048] Only one usage of each socket address (protocol/network address/port) is normally permitted
```
* **Cause**: `VoiceEngine.cs:109` launched an un-synchronized `Task.Run` calling `EnsureServiceRunningAsync()` every time `StartListening()` was entered. Multiple callers spawned concurrent Python processes that fought over port 11435.

---

## 3. Phase 2: Source of Truth & File Integrity Audit

### 3.1 Source vs. Build vs. Publish Hash Verification

| File / Component | Location | SHA-256 Hash | Date Modified | File Size | Version Status |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`whisper_service.py`** | `src/DynamicIsland.App/Assets/Scripts/` | `919908BC7470...` | 2026-11-21 12:49 | 10,723 bytes | **Canonical Source** |
| **`whisper_service.py`** | `bin/Release/.../Assets/Scripts/` | `919908BC7470...` | 2026-11-21 12:49 | 10,723 bytes | Synchronized |
| **`whisper_service.py`** | `win-x64/publish/.../Assets/Scripts/`| `919908BC7470...` | 2026-11-21 12:49 | 10,723 bytes | Synchronized |
| **`DynamicIsland.dll`** | `bin/Release/.../DynamicIsland.dll` | **`37A41051C15B...`** | **2026-11-21 12:56** | **429,056 bytes** | **Current Source Build** |
| **`DynamicIsland.dll`** | `win-x64/publish/DynamicIsland.dll` | **`93E1C7089059...`** | **2026-11-07 14:30** | **403,968 bytes** | **STALE (November 7)** |

> [!CRITICAL]
> **Key Finding**: Running `dotnet build` updates `bin/Release/`, but does **NOT** update `win-x64/publish/`. Because the user launched `DynamicIsland.exe` from `win-x64/publish/`, the running process was completely isolated from the current codebase.

---

## 4. Phase 3: Microphone & Audio Capture Investigation

1. **Hardware Device Selection**:
   - NAudio `WaveInEvent` configured with `DeviceNumber = -1` (Windows Sound Mapper).
   - Mapped to: `Device 0: Microphone Array (AMD Audio Device)` (2 channels, 48,000 Hz, 16-bit).
2. **Resampling Implementation**:
   - `AudioCaptureService.cs` asks for `WaveFormat(16000, 16, 1)`.
   - The legacy Windows MME subsystem (`waveInOpen`) performs downmixing and sample-rate decimation from 48 kHz stereo to 16 kHz mono.
3. **Buffer Boundaries**:
   - `BufferMilliseconds = 80` (1,280 samples / 2,560 bytes per chunk).
   - Pre-roll circular buffer holds 4 chunks (320 ms).
4. **Levels & Acoustics**:
   - Background room noise: -30.8 dBFS to -36.8 dBFS (RMS: 760–940).
   - Speech RMS: -13.2 dBFS to -17.5 dBFS.
   - Peak level: -0.05 dBFS to -0.10 dBFS (near digital ceiling 32,583 / 32,767).
   - Low-frequency capsule saturation: On close speech, plosive air velocity (< 250 Hz) concentrates up to 55.5% of total signal energy, softening high-frequency fricatives and stops (/p/, /k/).

---

## 5. Phase 4: Request Lifecycle Trace & Breakdown Points

Tracing the actual request from `buddy.log` (13:09:12 – 13:09:58):

```
[13:09:12] User presses Ctrl+Q -> State: LISTENING
    │
    ├── [13:09:14] VoiceEngine attempts to launch Faster-Whisper sidecar (Takes 4.3s)
    │
    ├── [13:09:15] User speaks "Open Chrome"
    │
    ├── [13:09:16] Faster-Whisper not yet ready -> FALLS BACK TO VOSK!
    │     │
    │     └── [13:09:17] Vosk transcribes [oː.bən ɡroʊm] as "hope on grow" (Conf: 0.74)
    │
    ├── [13:09:17] Stale November 7 binary lacks BuddySpeechNormalizer -> Raw "hope on grow" passed to BuddyBrain
    │
    ├── [13:09:17] BuddyBrain routes "hope on grow" to Ollama Qwen3:4b
    │     │
    │     └── Ollama blocks background execution for 10,390 ms generating thinking tokens
    │
    ├── [13:09:26] User presses Ctrl+Q in frustration
    │     │
    │     └── Discarded because _voiceEngine._isTranscribing == true and UI is locked in Ollama wait
    │
    ├── [13:09:54] User tries again -> Faster-Whisper transcribes "Open Chrome." (Conf: 0.44, Uncertain: True)
    │     │
    │     └── Intercepted by uncertainty gate -> Prompts: "Did you mean \"open chrome\"?"
    │
    └── [13:09:58] User repeats "Open Chrome" -> Deterministic fast-path matches -> Chrome launches!
```

---

## 6. Phase 5: Configuration Audit

1. **Faster-Whisper (`whisper_service.py`)**:
   - Model: `base.en` (CTranslate2 format).
   - Device: `cuda` / `int8_float16` verified functional on RTX 3050.
   - Latency: ~65–85 ms per transcription once loaded.
   - Configuration C active: `initial_prompt=None`, `condition_on_previous_text=False`, `beam_size=1`, `vad_filter=True` (`min_silence_duration_ms=250`, `speech_pad_ms=400`).
2. **Ollama Local LLM**:
   - Model: `qwen3:4b`.
   - Response latency: **10,390 ms to 10,670 ms** per request.
   - Cause: Generates long internal chain-of-thought `<think>...</think>` before producing tool calls or chat responses.
3. **Hotkeys (`WindowManager.cs` vs `MainWindow.xaml.cs`)**:
   - Actual registered hotkey: **`Ctrl + Q`** (`MOD_CONTROL | MOD_NOREPEAT, VK_Q`).
   - Discrepancy: `MainWindow.xaml.cs:104` comment reads: `// Register Alt+Space hotkey for voice companion`.
   - When `_isTranscribing` is `true`, `Ctrl+Q` activations are blocked from processing audio.

---

## 7. Phase 6: Classification & Cleanup Plan

| Category | Component / Path | Description | Recommended Action |
| :--- | :--- | :--- | :--- |
| **A. Production Source** | `src/DynamicIsland.App/` | The canonical C# WPF application codebase. | Retain as sole source of truth. |
| **A. Release Build** | `src/DynamicIsland.App/bin/Release/net8.0-windows10.0.22621.0/` | Current freshly-compiled Release build (`429,056 bytes`). | **Target binary for testing & execution**. |
| **A. Canonical Script** | `src/DynamicIsland.App/Assets/Scripts/whisper_service.py` | Verified Configuration C Faster-Whisper server. | Retain. |
| **B. Stale Published Output** | `src/DynamicIsland.App/bin/Release/.../win-x64/publish/` | **Stale Nov 7 build** (`403,968 bytes`). | Re-publish using `dotnet publish` or discard to eliminate stale execution. |
| **B. Orphaned Processes** | PID `17500` (`DynamicIsland.exe`), PID `9640` (`python.exe`) | Active instances executing stale code from `publish/`. | Terminate prior to launching fresh Release build. |
| **C. Benchmark Suite** | `tools/BuddyBenchmark/` | Isolated testing suite, diagnostic tools, and recordings. | Retain isolated in `tools/`. |
| **D. Unused Header Code** | `INITIAL_PROMPT` constant in `whisper_service.py` | 60-word constant left in script header (unused). | Remove dead string constant to avoid confusion. |
| **E. Architectural Refinements** | `VoiceEngine.cs` & `whisper_service.py` | (1) Cold-start sidecar pre-warming.<br>(2) Calibrate `is_uncertain` for exact command matches.<br>(3) Allow `Ctrl+Q` to abort active Ollama delays. | Review and implement under change approval. |
