import wave
import numpy as np
import os, sys

def setup_cuda():
    candidates = [
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\Ollama\lib\ollama\cuda_v12"),
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\Ollama\lib\ollama\cuda_v13"),
    ]
    for d in candidates:
        if os.path.isdir(d):
            if hasattr(os, "add_dll_directory"):
                os.add_dll_directory(d)
            os.environ["PATH"] = d + ";" + os.environ.get("PATH", "")

setup_cuda()
from faster_whisper import WhisperModel

def test_rv01():
    model = WhisperModel("base.en", device="cuda", compute_type="int8_float16")
    wav_path = r"tools\BuddyBenchmark\Datasets\RealVoice\RV01_open_chrome.wav"
    with wave.open(wav_path, "rb") as wf:
        raw = wf.readframes(wf.getnframes())
    audio = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0

    print("--- Original RV01 ---")
    seg, _ = model.transcribe(audio, beam_size=5, language="en")
    print("Default (beam=5):", " ".join(s.text.strip() for s in seg))

    # Slice strictly the active speech (0.45s to 1.15s)
    speech_slice = audio[int(0.45 * 16000):int(1.15 * 16000)]
    print("\n--- Speech Slice Only (0.45s - 1.15s) ---")
    seg, _ = model.transcribe(speech_slice, beam_size=5, language="en")
    print("Speech slice (beam=5):", " ".join(s.text.strip() for s in seg))

    # Try small.en instead of base.en to see if model capacity makes a difference
    print("\n--- Testing with 'small.en' model ---")
    model_small = WhisperModel("small.en", device="cuda", compute_type="int8_float16")
    seg, _ = model_small.transcribe(audio, beam_size=5, language="en")
    print("small.en (beam=5):", " ".join(s.text.strip() for s in seg))

    seg, _ = model_small.transcribe(speech_slice, beam_size=5, language="en")
    print("small.en on speech slice (beam=5):", " ".join(s.text.strip() for s in seg))

if __name__ == "__main__":
    test_rv01()
