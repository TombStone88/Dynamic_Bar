import os
import sys
import time
import wave
import numpy as np

def setup_cuda_environment():
    if sys.platform != "win32":
        return
    candidates = [
        os.path.expandvars(r"%LOCALAPPDATA%\Programs\Ollama\lib\ollama\cuda_v12"),
        os.path.expandvars(r"%CUDA_PATH%\bin"),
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
import ctranslate2
from faster_whisper import WhisperModel

model_dir = os.path.join(os.path.dirname(__file__), "models", "whisper-tiny-hinglish-v2", "ct2", "int8")
print(f"Loading model from: {model_dir}")
print("ctranslate2 cuda count:", ctranslate2.get_cuda_device_count())

device = "cuda" if ctranslate2.get_cuda_device_count() > 0 else "cpu"
compute_type = "int8"
t0 = time.time()
model = WhisperModel(model_dir, device=device, compute_type=compute_type)
load_time = time.time() - t0
print(f"Model loaded on {device} ({compute_type}) in {load_time:.3f}s")

# Load WAV using python standard wave module (exact 16kHz mono PCM float32)
audio_file = os.path.join(os.path.dirname(__file__), "Datasets", "RealVoice", "RV01_open_chrome.wav")
with wave.open(audio_file, "rb") as wf:
    pcm_bytes = wf.readframes(wf.getnframes())
    audio_np = np.frombuffer(pcm_bytes, dtype=np.int16).astype(np.float32) / 32768.0

t1 = time.time()
segments, info = model.transcribe(audio_np, beam_size=1, without_timestamps=True)
text = " ".join(s.text.strip() for s in segments)
infer_time = time.time() - t1
print(f"Inference result: '{text}' (took {infer_time*1000:.1f}ms, lang: {info.language}, lang_prob: {info.language_probability:.2f})")
