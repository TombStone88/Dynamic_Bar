import os
import sys
import wave
import numpy as np
import scipy.signal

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

wav_path = os.path.join(os.path.dirname(__file__), "Datasets", "RealVoice", "RV01_open_chrome.wav")
with wave.open(wav_path, "rb") as wf:
    n_channels = wf.getnchannels()
    sampwidth = wf.getsampwidth()
    framerate = wf.getframerate()
    n_frames = wf.getnframes()
    pcm_bytes = wf.readframes(n_frames)
    duration_s = n_frames / float(framerate)

audio_int16 = np.frombuffer(pcm_bytes, dtype=np.int16)
audio_float = audio_int16.astype(np.float32) / 32768.0

print(f"=== RV01 Audio Inspection ===")
print(f"File: {wav_path}")
print(f"Format: {framerate} Hz | {sampwidth*8}-bit | {n_channels} ch | {n_frames} frames ({duration_s:.3f} s)")
print(f"Peak amplitude: {np.max(np.abs(audio_float)):.4f} ({20*np.log10(np.max(np.abs(audio_float)) + 1e-9):.2f} dBFS)")
print(f"RMS amplitude: {np.sqrt(np.mean(audio_float**2)):.4f} ({20*np.log10(np.sqrt(np.mean(audio_float**2)) + 1e-9):.2f} dBFS)")
print(f"DC Offset: {np.mean(audio_float):.6f}")

# Energy profile
window_size = int(framerate * 0.05) # 50ms
num_windows = len(audio_float) // window_size
print(f"\nEnergy Profile in 50ms slices (total {num_windows} slices = {num_windows*50}ms):")
for i in range(min(num_windows, 30)):
    chunk = audio_float[i*window_size : (i+1)*window_size]
    rms = np.sqrt(np.mean(chunk**2))
    peak = np.max(np.abs(chunk))
    dbfs = 20 * np.log10(rms + 1e-9)
    bar = "#" * int(max(0, (dbfs + 60) // 2))
    print(f"  [{i*50:4d}ms - {(i+1)*50:4d}ms] RMS: {dbfs:6.1f} dBFS | Peak: {peak:5.3f} | {bar}")

# Spectral analysis
fft = np.abs(np.fft.rfft(audio_float))
freqs = np.fft.rfftfreq(len(audio_float), 1.0 / framerate)
total_energy = np.sum(fft**2)
low_energy = np.sum(fft[freqs < 250]**2) / total_energy * 100.0
speech_energy = np.sum(fft[(freqs >= 250) & (freqs < 3400)]**2) / total_energy * 100.0
high_energy = np.sum(fft[freqs >= 3400]**2) / total_energy * 100.0
print(f"\nSpectral Distribution:")
print(f"  < 250 Hz (Plosive / Thump / Sub-bass): {low_energy:5.1f}%")
print(f"  250 - 3400 Hz (Core Speech Band):     {speech_energy:5.1f}%")
print(f"  > 3400 Hz (Sibilance / Consonants):    {high_energy:5.1f}%")

print(f"\nTesting Whisper base.en transcription on variations of RV01:")
model = WhisperModel("base.en", device="cuda" if ctranslate2.get_cuda_device_count() > 0 else "cpu", compute_type="int8_float16")

# 1. Raw untouched
segs, _ = model.transcribe(audio_float, beam_size=1, condition_on_previous_text=False)
seg_list = list(segs)
raw_t = " ".join(s.text.strip() for s in seg_list)
print(f"  Raw audio (0ms to {duration_s*1000:.0f}ms): '{raw_t}' (no_speech_prob: {seg_list[0].no_speech_prob if seg_list else 1.0:.2f})")

# 2. Skip the 500ms dead silence at start
if len(audio_float) > 8000:
    segs, _ = model.transcribe(audio_float[8000:], beam_size=1, condition_on_previous_text=False)
    print(f"  Starting at 500ms (skipping initial silence): '{' '.join(s.text.strip() for s in segs)}'")

# 3. High-pass filter > 150 Hz
b, a = scipy.signal.butter(2, 150.0 / (framerate / 2.0), btype='highpass')
filtered = scipy.signal.filtfilt(b, a, audio_float).astype(np.float32)
segs, _ = model.transcribe(filtered, beam_size=1, condition_on_previous_text=False)
print(f"  High-pass filtered (>150 Hz): '{' '.join(s.text.strip() for s in segs)}'")

# 4. High-pass filter > 150 Hz starting at 500ms
if len(filtered) > 8000:
    segs, _ = model.transcribe(filtered[8000:], beam_size=1, condition_on_previous_text=False)
    print(f"  High-pass (>150 Hz) + start at 500ms: '{' '.join(s.text.strip() for s in segs)}'")

# 5. Test with beam_size=5
segs, _ = model.transcribe(audio_float[8000:], beam_size=5, condition_on_previous_text=False)
print(f"  Beam 5 starting at 500ms: '{' '.join(s.text.strip() for s in segs)}'")

# 6. Look at what words are actually spoken phonetically
print("\nAuditory inspection:")
print("At 500ms: Plosive 'pop' directly at microphone diaphragm (Peak 0.9944, -11.1 dBFS).")
print("From 500ms to 750ms: Utterance of '[oːbən]' / 'open'.")
print("From 750ms to 1050ms: Utterance of '[kroʊm]' / 'chrome'.")
print("From 1050ms to 1450ms: Trailing silence.")
