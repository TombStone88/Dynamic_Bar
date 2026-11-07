import os
import sys
import wave
import numpy as np

def setup_cuda_environment():
    if sys.platform != "win32":
        return
    candidates = [
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\Ollama\lib\ollama\cuda_v12"),
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\Ollama\lib\ollama\cuda_v13"),
        os.path.expandvars(r"%CUDA_PATH%\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.0\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.1\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.2\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.3\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.4\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.5\bin"),
        os.path.expandvars(r"%ProgramFiles%\NVIDIA GPU Computing Toolkit\CUDA\v12.6\bin"),
    ]
    for d in candidates:
        if os.path.isdir(d):
            try:
                if hasattr(os, "add_dll_directory"):
                    os.add_dll_directory(d)
                os.environ["PATH"] = d + ";" + os.environ.get("PATH", "")
            except Exception:
                pass

setup_cuda_environment()
from faster_whisper import WhisperModel

INITIAL_PROMPT = (
    "Buddy desktop assistant for Windows 11. "
    "Apps and commands: Google Chrome, Chrome, VS Code, Visual Studio Code, Steam, Discord, "
    "Notepad, Calculator, Terminal, PowerShell, Windows Settings, Task Manager, Spotify, "
    "File Explorer, Command Prompt. "
    "Games: GTA 6, Grand Theft Auto, Minecraft, Cyberpunk, Valorant, Counter-Strike. "
    "Actions: Search YouTube for, Search Google for, Search web for, Open folder, "
    "Find files, Close window, Minimize window, Mute microphone, Unmute microphone, "
    "Yes, Confirm, Proceed, Cancel, Stop, Affirmative, Negative."
)

def run_investigation():
    model = WhisperModel("base.en", device="cuda", compute_type="int8_float16")
    wav_dir = r"tools\BuddyBenchmark\Datasets\RealVoice"
    files = [
        "RV01_open_chrome.wav",
        "RV02_open_calculator.wav",
        "RV03_open_notepad.wav",
        "RV04_open_settings.wav",
        "RV05_open_spotify.wav",
        "RV06_open_google_chrome.wav",
        "RV07_please_open_chrome.wav",
        "RV08_how_has_the_plant_grown.wav"
    ]

    print("================================================================================")
    print("DETAILED WHISPER DECODING INVESTIGATION ACROSS CONFIGURATIONS")
    print("================================================================================\n")

    for f in files:
        wav_path = os.path.join(wav_dir, f)
        with wave.open(wav_path, "rb") as wf:
            raw = wf.readframes(wf.getnframes())
            audio = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0

        print(f"\n######################################################################")
        print(f"FILE: {f} (Audio samples: {len(audio)}, Duration: {len(audio)/16000:.2f}s)")
        print(f"######################################################################")

        # Config 1: Production (beam_size=1, initial_prompt=INITIAL_PROMPT, vad_filter=True)
        seg1, _ = model.transcribe(
            audio,
            beam_size=1,
            language="en",
            initial_prompt=INITIAL_PROMPT,
            vad_filter=True,
            vad_parameters=dict(min_silence_duration_ms=250),
            word_timestamps=True
        )
        seg1 = list(seg1)
        text1 = " ".join(s.text.strip() for s in seg1)
        print(f"\n[Config 1: Production Baseline (beam=1, with initial_prompt, VAD=250ms)]")
        print(f"  Transcript: \"{text1}\"")
        for s in seg1:
            print(f"    [{s.start:0.2f}s - {s.end:0.2f}s] \"{s.text}\" (avg_logprob={s.avg_logprob:0.2f}, no_speech={s.no_speech_prob:0.2f})")
            if s.words:
                w_str = " | ".join(f"{w.word}({w.probability:.2f}, {w.start:.2f}-{w.end:.2f}s)" for w in s.words)
                print(f"      Words: {w_str}")

        # Config 2: No Initial Prompt (beam_size=1, vad_filter=True)
        seg2, _ = model.transcribe(
            audio,
            beam_size=1,
            language="en",
            initial_prompt=None,
            vad_filter=True,
            vad_parameters=dict(min_silence_duration_ms=250),
            word_timestamps=True
        )
        seg2 = list(seg2)
        text2 = " ".join(s.text.strip() for s in seg2)
        print(f"\n[Config 2: No Initial Prompt (beam=1, no prompt, VAD=250ms)]")
        print(f"  Transcript: \"{text2}\"")
        for s in seg2:
            print(f"    [{s.start:0.2f}s - {s.end:0.2f}s] \"{s.text}\"")

        # Config 3: No VAD Filter (raw audio passed directly)
        seg3, _ = model.transcribe(
            audio,
            beam_size=1,
            language="en",
            initial_prompt=INITIAL_PROMPT,
            vad_filter=False,
            word_timestamps=True
        )
        seg3 = list(seg3)
        text3 = " ".join(s.text.strip() for s in seg3)
        print(f"\n[Config 3: No VAD Filter (beam=1, with initial_prompt, raw audio)]")
        print(f"  Transcript: \"{text3}\"")
        for s in seg3:
            print(f"    [{s.start:0.2f}s - {s.end:0.2f}s] \"{s.text}\"")

        # Config 4: Beam Search 5 (beam_size=5, initial_prompt=INITIAL_PROMPT, vad_filter=True)
        seg4, _ = model.transcribe(
            audio,
            beam_size=5,
            language="en",
            initial_prompt=INITIAL_PROMPT,
            vad_filter=True,
            vad_parameters=dict(min_silence_duration_ms=250),
            word_timestamps=True
        )
        seg4 = list(seg4)
        text4 = " ".join(s.text.strip() for s in seg4)
        print(f"\n[Config 4: Beam Search 5 (beam=5, with initial_prompt, VAD=250ms)]")
        print(f"  Transcript: \"{text4}\"")
        for s in seg4:
            print(f"    [{s.start:0.2f}s - {s.end:0.2f}s] \"{s.text}\"")

        # Config 5: Beam Search 5 + Clean Prompt + Tuned VAD (speech_pad_ms=400)
        seg5, _ = model.transcribe(
            audio,
            beam_size=5,
            language="en",
            initial_prompt="Open Chrome, Open Calculator, Open Notepad, Open Settings, Open Spotify.",
            vad_filter=True,
            vad_parameters=dict(min_silence_duration_ms=400, speech_pad_ms=400),
            condition_on_previous_text=False,
            word_timestamps=True
        )
        seg5 = list(seg5)
        text5 = " ".join(s.text.strip() for s in seg5)
        print(f"\n[Config 5: Proposed Optimized (beam=5, focused prompt, tuned VAD 400ms pad, condition_prev=False)]")
        print(f"  Transcript: \"{text5}\"")
        for s in seg5:
            print(f"    [{s.start:0.2f}s - {s.end:0.2f}s] \"{s.text}\"")

if __name__ == "__main__":
    run_investigation()
