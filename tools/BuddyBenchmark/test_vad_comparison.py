import os
import sys
import wave
import numpy as np

def setup_cuda_environment():
    """Detect and register NVIDIA CUDA/cuBLAS runtime DLL directories on Windows."""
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

# Load model in CUDA int8_float16
model = WhisperModel("base.en", device="cuda", compute_type="int8_float16")

datasets_dir = "tools/BuddyBenchmark/Datasets/RealVoice"
wav_files = sorted([f for f in os.listdir(datasets_dir) if f.endswith(".wav")])

print(f"Testing {len(wav_files)} real voice files with faster-whisper base.en:")
print("=" * 80)

def read_wav(path):
    with wave.open(path, 'rb') as wf:
        n_channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        frames = wf.readframes(wf.getnframes())
        audio_np = np.frombuffer(frames, dtype=np.int16).astype(np.float32) / 32768.0
        return audio_np, framerate, n_channels, sampwidth

for f in wav_files:
    wav_path = os.path.join(datasets_dir, f)
    audio_np, rate, ch, sw = read_wav(wav_path)
    dur = len(audio_np) / rate
    
    # 1. Config C: vad_filter=True, no prompt
    segs_c, info_c = model.transcribe(
        audio_np,
        beam_size=1,
        language="en",
        initial_prompt=None,
        condition_on_previous_text=False,
        vad_filter=True,
        vad_parameters=dict(min_silence_duration_ms=250, speech_pad_ms=400),
        word_timestamps=True
    )
    text_c = " ".join([s.text.strip() for s in segs_c])
    
    # 2. Config C without VAD (vad_filter=False)
    segs_novad, info_novad = model.transcribe(
        audio_np,
        beam_size=1,
        language="en",
        initial_prompt=None,
        condition_on_previous_text=False,
        vad_filter=False,
        word_timestamps=True
    )
    text_novad = " ".join([s.text.strip() for s in segs_novad])
    
    print(f"[{f}] ({dur:.2f}s, ch={ch}, rate={rate})")
    print(f"   VAD=True:  '{text_c}'")
    print(f"   VAD=False: '{text_novad}'")
