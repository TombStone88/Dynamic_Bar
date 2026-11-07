import os
import wave
import numpy as np
from test_vad_comparison import setup_cuda_environment
setup_cuda_environment()
from faster_whisper import WhisperModel

model = WhisperModel("base.en", device="cuda", compute_type="int8_float16")

datasets_dir = "tools/BuddyBenchmark/Datasets/RealVoice"
wav_files = sorted([f for f in os.listdir(datasets_dir) if f.endswith(".wav")])

hotwords_str = "Chrome YouTube Calculator Notepad Spotify Settings"

print("Evaluating Faster-Whisper: Config C Baseline vs Config C + Hotwords:")
print("=" * 80)

def read_wav(path):
    with wave.open(path, 'rb') as wf:
        audio_np = np.frombuffer(wf.readframes(wf.getnframes()), dtype=np.int16).astype(np.float32) / 32768.0
        return audio_np, wf.getframerate()

for f in wav_files:
    wav_path = os.path.join(datasets_dir, f)
    audio_np, rate = read_wav(wav_path)
    
    # Baseline Config C
    segs_base, _ = model.transcribe(
        audio_np,
        beam_size=1,
        language="en",
        initial_prompt=None,
        condition_on_previous_text=False,
        vad_filter=True,
        vad_parameters=dict(min_silence_duration_ms=250, speech_pad_ms=400),
        word_timestamps=True
    )
    text_base = " ".join([s.text.strip() for s in segs_base])
    
    # Config C + Hotwords
    segs_hw, _ = model.transcribe(
        audio_np,
        beam_size=1,
        language="en",
        initial_prompt=None,
        condition_on_previous_text=False,
        vad_filter=True,
        vad_parameters=dict(min_silence_duration_ms=250, speech_pad_ms=400),
        hotwords=hotwords_str,
        word_timestamps=True
    )
    text_hw = " ".join([s.text.strip() for s in segs_hw])
    
    print(f"[{f}]")
    print(f"   Baseline: '{text_base}'")
    print(f"   Hotwords: '{text_hw}'")
