import os
import wave
import json
import numpy as np
from test_vad_comparison import setup_cuda_environment
setup_cuda_environment()
from faster_whisper import WhisperModel
import vosk

model_fw = WhisperModel("base.en", device="cuda", compute_type="int8_float16")
vosk_model_path = r"src\DynamicIsland.App\Assets\Models\vosk-model-small-en-us"
vosk_model = vosk.Model(vosk_model_path)

files = [
    r"tools/BuddyBenchmark/Datasets/Synthetic/TC10_open_youtube.wav",
    r"tools/BuddyBenchmark/Datasets/Synthetic/TC11_search_youtube_for_lofi_hip_hop.wav"
]

for f in files:
    with wave.open(f, 'rb') as wf:
        audio_bytes = wf.readframes(wf.getnframes())
        rate = wf.getframerate()
        audio_np = np.frombuffer(audio_bytes, dtype=np.int16).astype(np.float32) / 32768.0

    # Faster Whisper Config C
    segs, _ = model_fw.transcribe(
        audio_np,
        beam_size=1,
        language="en",
        initial_prompt=None,
        condition_on_previous_text=False,
        vad_filter=True,
        vad_parameters=dict(min_silence_duration_ms=250, speech_pad_ms=400),
        word_timestamps=True
    )
    fw_text = " ".join([s.text.strip() for s in segs])

    # Vosk
    rec = vosk.KaldiRecognizer(vosk_model, rate)
    rec.AcceptWaveform(audio_bytes)
    vosk_res = json.loads(rec.FinalResult()).get("text", "")

    print(f"[{os.path.basename(f)}]")
    print(f"  Faster-Whisper: '{fw_text}'")
    print(f"  Vosk:           '{vosk_res}'")
