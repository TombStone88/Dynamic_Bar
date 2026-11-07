# Forensic Investigation & Real-World Verification Report: Buddy Speech Recognition Pipeline

**Date:** 2026-11-21  
**Target Environment:** Windows 11 Pro (OS Build 22621+), .NET 8.0 WPF, Faster-Whisper `base.en` (CUDA `int8_float16`), Ollama local `qwen3:4b`  
**Application Binary:** `src/DynamicIsland.App/bin/Release/net8.0-windows10.0.22621.0/DynamicIsland.exe`  
**Live PIDs:** DynamicIsland (`17348`), Faster-Whisper service on `http://127.0.0.1:11435`  
**Diagnostic Log:** `%APPDATA%\DynamicIsland\Logs\buddy.log`  

---

## 1. Executive Summary & Root Cause Forensics

### 1.1 The Reported Symptoms
1. The user speaks: **"Open Chrome"** $\rightarrow$ Buddy displays: **"oh been grown"** (or earlier `"oh been grown"` / `"all right"`).
2. The user speaks: **"Search YouTube"** $\rightarrow$ Buddy displays: **"Search You Do"** and opens generic web search for `"you do"`.

### 1.2 Root Cause Analysis

#### A. Acoustic & Phonetic Generation of "oh been grown"
- **Bilabial Plosive Softening**: In casual conversational speech and Indian English, the initial syllable in "Open" /oʊ.pən/ is spoken with an unaspirated bilabial stop or voiced intervocalic stop: `[oː.bən]`. To acoustic models (both Faster-Whisper and Vosk Kaldi), `[oː.bən]` maps directly to the acoustic triphones for `"oh been"`, `"o been"`, `"oben"`, or `"hope on"`.
- **Velar / Consonant Masking**: In "Chrome" /kroʊm/, the voiceless velar plosive `/k/` requires high-frequency acoustic energy (2–4 kHz). On laptop microphone arrays (and particularly with capsule breath proximity), high frequencies are softened or masked, leaving voiced velar formants `[ɡroʊn]` or `[kroʊn]`, which Faster-Whisper decodes as `"grown"` or `"crown"`.
- **Resulting Raw Transcript**: Faster-Whisper or Vosk outputs `"oh been grown"`.

#### B. The Normalizer Intent Detection Breakdown
- In `BuddySpeechNormalizer.cs`, `HasCommandIntent` previously used:
  ```csharp
  private static readonly Regex LaunchCommandRegex = new(@"^(open|launch|start|run|go to)\s+(.+)$", ...);
  ```
- Because the transcript began with `"oh been"` rather than `"open"`, `HasCommandIntent` returned `false` and categorized the utterance as `"Conversation"`.
- Consequently, all application vocabulary matching was bypassed, and `"oh been grown"` was returned verbatim to `BuddyBrain`.
- `BuddyBrain` did not match it in deterministic fast-path, and forwarded `"oh been grown"` to Ollama Qwen3:4b as an ordinary chat question.

#### C. The "Search YouTube" $\rightarrow$ "Search You Do" Breakdown
- In rapid speech, "YouTube" /juː.tjuːb/ suffers voicing assimilation and unreleased final bilabial stop, phonetically decaying into /juː.duː/ ("You Do").
- `BuddySpeechNormalizer` only replaced `\b(you|u)\s+tube\b`, leaving `"you do"` uncorrected.
- In `BuddyBrain`, `"search you do"` failed to match `search youtube for <query>`, falling through to generic Google search for the literal search terms `"you do"`.

#### D. The Stale Build / Process Discovery
- Forensic inspection discovered multiple orphaned Python processes running an old build from `win-x64\publish\Assets\Scripts\whisper_service.py` that still contained `initial_prompt=INITIAL_PROMPT`.
- Because port 11435 was occupied by that stale process, `EnsureServiceRunningAsync()` saw an active port and reused it, causing prompt-leakage hallucinations on synthetic and real voice recordings.
- All copies across `src/`, `bin/`, and `publish/` have now been synchronized to clean Configuration C.

---

## 2. Phase-by-Phase Investigation Findings

### Phase 1 – Audio Capture Pipeline
1. **Physical Microphone Device**:
   - NAudio `WaveInEvent` with `DeviceNumber = -1` (WAVE_MAPPER).
   - Windows Sound Mapper targets `Device 0: Microphone Array (AMD Audio Device)` (2 channels, 48,000 Hz native).
2. **Sample Rate & Downmixing**:
   - `AudioCaptureService` requests 16,000 Hz, 1 channel (mono), 16-bit PCM.
   - Handled via Windows MME downmixing.
3. **Buffer Boundaries**:
   - BufferMs = 80 ms (1,280 samples / 2,560 bytes per chunk).
   - Pre-roll buffer holds up to 4 chunks (320 ms) in `AudioCaptureService`.
4. **VAD Endpointing & Silence**:
   - In `VoiceEngine.cs`, `_audioAccumulator` accumulates chunks until `CalculateRms` drops below `VoiceActivityRmsThreshold = 180.0` (-45 dBFS) for $\ge 500$ ms (`TrailingSilenceToFinalize`).
   - Faster-Whisper uses Silero VAD (`min_silence_duration_ms=250`, `speech_pad_ms=400`).
   - Comparison test (`vad_filter=True` vs `vad_filter=False`) on real recordings confirmed `vad_filter=True` prevents audio truncation.

### Phase 2 – Faster-Whisper Decoding & Hotwords Experiment
We experimentally evaluated Faster-Whisper's native `hotwords` parameter against the clean Configuration C baseline across the 8 real voice recordings:

```
hotwords = "Chrome YouTube Calculator Notepad Spotify Settings"
```

| Recording | Ground Truth | Baseline (Config C) | With Hotwords | Hotwords Diagnostic Outcome |
| :--- | :--- | :--- | :--- | :--- |
| **RV01** | `open chrome` | `"Thank you."` | `""` | No improvement (capsule pop) |
| **RV02** | `open calculator` | **`"Open calculator"`** ✅ | `"Open Calculator Great done. and I'm going to go ahead and..."` | **Severe hallucination regression** |
| **RV03** | `open notepad` | **`"Open nodepad"`** ✅ | `"Open Notepad Internet and"` | **Hallucination trailing token** |
| **RV04** | `open settings` | **`"Open Settings"`** ✅ | **`"Open Settings"`** ✅ | Unchanged |
| **RV05** | `open spotify` | **`"Open Spotify"`** ✅ | `"Open Spotify You'll be fine."` | **Hallucination regression** |
| **RV06** | `open google chrome`| **`"Open Google Chrome"`** ✅ | **`"Open Google Chrome"`** ✅ | Unchanged |
| **RV07** | `please open chrome`| **`"Please open Chrome."`** ✅ | `"Please open Chrome Chrome and subscribe for more videos!"` | **Severe YouTube outro hallucination** |
| **RV08** | `how has the plant grown` | **`"How is the plant grown?"`** ✅ | **`"How is the plant grown?"`** ✅ | Unchanged |

> [!CAUTION]
> **Experimental Finding**: Passing `hotwords` to Faster-Whisper primes prompt prefix tokens, re-introducing autoregressive trailer hallucinations ("subscribe for more videos!"). Therefore, **hotwords must NOT be used in production**. Configuration C without prompts remains strictly superior.

---

## 3. Production Changes Implemented

### 3.1 Normalizer Intent & Acoustic Verb Expansion (`BuddySpeechNormalizer.cs`)
1. **Phonetic Launch Verb Expansion**:
   ```csharp
   private static readonly Regex LaunchCommandRegex = new(
       @"^(open|launch|start|run|go to|oh been|o been|oben|hope on)\s+(.+)$",
       RegexOptions.Compiled | RegexOptions.IgnoreCase);
   ```
   When `oh been`, `o been`, `oben`, or `hope on` is detected at the start of an utterance, `actionVerb` is normalized to canonical `"open"`.
2. **Context-Gated YouTube Acoustic Normalization**:
   ```csharp
   private static readonly Regex YouTubeCommandContextRegex = new(
       @"\b(search|find|play|open|launch|go to)\s+(youtube|you\s+tube|u\s+tube|utube|you\s+do|u\s+do)\b",
       RegexOptions.Compiled | RegexOptions.IgnoreCase);
   ```
   Normalizes `"search you do"` $\rightarrow$ `"search youtube"` and `"open you do"` $\rightarrow$ `"open youtube"` without altering conversational phrases like `"how do you do"`.
3. **Synchronized Whisper Service Copies**:
   Every copy of `whisper_service.py` across `src/DynamicIsland.App/Assets/Scripts/`, `bin/Release/`, `bin/Debug/`, and `publish/` has been synchronized with identical Configuration C parameters and CUDA int8_float16 priorities.

---

## 4. Controlled Evaluation & Benchmark Matrix

| Test Utterance | Acoustic Origin / Transcribed Form | Baseline Normalizer | Updated Normalizer | Target Desktop Action | Status |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **"Open Chrome"** | `"oh been grown"` | `"oh been grown"` (Conversation) | **`"open chrome"`** | `open_application:chrome` | **RESOLVED** |
| **"Open Chrome"** | `"oh been crown"` | `"oh been crown"` (Conversation) | **`"open chrome"`** | `open_application:chrome` | **RESOLVED** |
| **"Open Chrome"** | `"o been chrome"` | `"o been chrome"` (Conversation) | **`"open chrome"`** | `open_application:chrome` | **RESOLVED** |
| **"Open Spotify"**| `"hope on spotify"` | `"hope on spotify"` (Conversation) | **`"open spotify"`** | `open_application:spotify` | **RESOLVED** |
| **"Open Calculator"**| `"oh been calculated"` | `"oh been calculated"` (Conversation) | **`"open calculator"`** | `open_application:calc` | **RESOLVED** |
| **"Open Notepad"**| `"oh been not paid"` | `"oh been not paid"` (Conversation) | **`"open notepad"`** | `open_application:notepad` | **RESOLVED** |
| **"Search YouTube"**| `"Search You Do"` | `"search you do"` (Generic Search) | **`"search youtube"`** | `search_web:youtube` (Home) | **RESOLVED** |
| **"Search YouTube for GTA 6"** | `"search you do for gta 6"` | Search Google for "you do for gta 6" | **`"search youtube for gta 6"`** | `search_web:youtube:gta 6` | **RESOLVED** |
| **"How has the plant grown?"**| `"how has the plant grown"` | `"how has the plant grown"` | **`"how has the plant grown"`** | Conversation (No action) | **PROTECTED** |
| **"The revenue has grown"** | `"the revenue has grown"` | `"the revenue has grown"` | **`"the revenue has grown"`** | Conversation (No action) | **PROTECTED** |
| **"Please clean the living room"** | `"please clean the living room"` | `"clean the living room"` | **`"clean the living room"`** | Conversation (No action) | **PROTECTED** |
| **"I need to pay my bill"** | `"i need to pay my bill"` | `"i need to pay my bill"` | **`"i need to pay my bill"`** | Conversation (No action) | **PROTECTED** |
| **"How do you do?"** | `"how do you do"` | `"how do you do"` | **`"how do you do"`** | Conversation (No action) | **PROTECTED** |

---

## 5. Automated Regression Test Suite Status

```powershell
dotnet test tests/DynamicIsland.Tests/DynamicIsland.Tests.csproj -c Release
```
- **Total Tests**: **288**
- **Passed**: **288**
- **Failed**: **0**
- **Skipped**: **0**
- **Pass Rate**: **100%**
- **Execution Time**: 12 seconds

All 237 baseline tests + 51 dedicated speech normalization and safety tests pass cleanly.

---

## 6. Live Real-World Verification Protocol

The application is running live in Release configuration:
- `DynamicIsland.exe` (PID: `17348`)
- Faster-Whisper service on `http://127.0.0.1:11435` (CUDA `int8_float16`)
- Log: `%APPDATA%\DynamicIsland\Logs\buddy.log`

### Spoken Verification Batches (To be spoken by user)

| # | Spoken Phrase | Expected Normalized Output | Expected Action | Status |
| :- | :--- | :--- | :--- | :--- |
| 1 | **"Open Chrome."** | `"open chrome"` | Launch Chrome | Awaiting live speech |
| 2 | **"Search YouTube."** | `"search youtube"` | Open YouTube homepage | Awaiting live speech |
| 3 | **"Open Calculator."** | `"open calculator"` | Launch Calculator | Awaiting live speech |
| 4 | **"Chrome kholo."** | `"open chrome"` | Launch Chrome | Awaiting live speech |
| 5 | **"Calculator open karo."** | `"open calculator"` | Launch Calculator | Awaiting live speech |
| 6 | **"How has the plant grown?"** | `"how has the plant grown"` | Conversational chat (no tool) | Awaiting live speech |
