import os
import glob
import wave
import json
import math
import numpy as np

def analyze_wav(wav_path):
    with wave.open(wav_path, "rb") as wf:
        n_channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        n_frames = wf.getnframes()
        raw_bytes = wf.readframes(n_frames)

    duration = n_frames / float(framerate)
    bit_depth = sampwidth * 8

    # Convert to 16-bit PCM numpy array
    if sampwidth == 2:
        samples = np.frombuffer(raw_bytes, dtype=np.int16).astype(np.float32)
    elif sampwidth == 1:
        samples = (np.frombuffer(raw_bytes, dtype=np.uint8).astype(np.float32) - 128) * 256
    elif sampwidth == 4:
        samples = np.frombuffer(raw_bytes, dtype=np.int32).astype(np.float32) / 65536.0
    else:
        raise ValueError(f"Unsupported sample width: {sampwidth}")

    if n_channels > 1:
        samples = samples.reshape(-1, n_channels)[:, 0] # Take channel 0 if stereo

    total_samples = len(samples)
    zero_samples = int(np.sum(samples == 0))
    zero_percentage = round((zero_samples / total_samples) * 100.0, 2)

    # Peak amplitude
    peak_sample = int(np.max(np.abs(samples)))
    peak_dbfs = round(20 * math.log10(peak_sample / 32768.0), 2) if peak_sample > 0 else -100.0

    # RMS amplitude
    rms = math.sqrt(np.mean(samples ** 2))
    rms_dbfs = round(20 * math.log10(rms / 32768.0), 2) if rms > 0 else -100.0

    # DC offset
    dc_offset = round(float(np.mean(samples)), 2)

    # Clipping detection (int16 limits: -32768 to 32767)
    # Check both hard clipping (>= 32760) and near clipping (>= 32000)
    hard_clipped = int(np.sum(np.abs(samples) >= 32760))
    near_clipped = int(np.sum(np.abs(samples) >= 32000))

    # Frame analysis (25ms window = 400 samples, 10ms hop = 160 samples for 16kHz)
    frame_len = int(framerate * 0.025)
    hop_len = int(framerate * 0.010)

    num_frames = (len(samples) - frame_len) // hop_len
    frame_rms = []
    for i in range(num_frames):
        start = i * hop_len
        end = start + frame_len
        frame = samples[start:end]
        f_rms = math.sqrt(np.mean(frame ** 2))
        frame_rms.append(f_rms)

    frame_rms = np.array(frame_rms)

    # Active speech vs background
    # Non-zero frames
    nonzero_frames = frame_rms[frame_rms > 5.0]
    if len(nonzero_frames) > 0:
        noise_floor_rms = float(np.percentile(nonzero_frames, 10))
    else:
        noise_floor_rms = 1.0
    noise_floor_dbfs = round(20 * math.log10(noise_floor_rms / 32768.0), 2) if noise_floor_rms > 0 else -100.0

    # Speech threshold: 2.5x noise floor or at least 400.0 (-38 dBFS)
    speech_thresh = max(noise_floor_rms * 2.5, 400.0)

    speech_indices = np.where(frame_rms > speech_thresh)[0]
    if len(speech_indices) > 0:
        leading_silence_sec = round((speech_indices[0] * hop_len) / float(framerate), 3)
        trailing_silence_sec = round(((num_frames - speech_indices[-1]) * hop_len) / float(framerate), 3)
        speech_duration_sec = round(duration - leading_silence_sec - trailing_silence_sec, 3)

        speech_frames = frame_rms[speech_indices]
        speech_rms = float(math.sqrt(np.mean(speech_frames ** 2)))
        speech_rms_dbfs = round(20 * math.log10(speech_rms / 32768.0), 2) if speech_rms > 0 else -100.0
        speech_rms_std = round(float(np.std(speech_frames)), 1)
        speech_snr_db = round(speech_rms_dbfs - noise_floor_dbfs, 2)

        # Dynamic range (Peak to Noise Floor)
        dynamic_range_db = round(peak_dbfs - noise_floor_dbfs, 2)
        # Crest Factor (Peak to RMS in dB)
        crest_factor_db = round(peak_dbfs - speech_rms_dbfs, 2)
    else:
        leading_silence_sec = duration
        trailing_silence_sec = 0.0
        speech_duration_sec = 0.0
        speech_rms = rms
        speech_rms_dbfs = rms_dbfs
        speech_rms_std = 0.0
        speech_snr_db = 0.0
        dynamic_range_db = 0.0
        crest_factor_db = 0.0

    return {
        "file": os.path.basename(wav_path),
        "channels": n_channels,
        "sample_rate": framerate,
        "bit_depth": bit_depth,
        "duration_sec": round(duration, 3),
        "total_samples": total_samples,
        "zero_samples": zero_samples,
        "zero_percentage": zero_percentage,
        "peak_sample": peak_sample,
        "peak_dbfs": peak_dbfs,
        "rms_sample": round(rms, 1),
        "rms_dbfs": rms_dbfs,
        "noise_floor_rms": round(noise_floor_rms, 1),
        "noise_floor_dbfs": noise_floor_dbfs,
        "speech_rms_dbfs": speech_rms_dbfs,
        "speech_snr_db": speech_snr_db,
        "dynamic_range_db": dynamic_range_db,
        "crest_factor_db": crest_factor_db,
        "leading_silence_sec": leading_silence_sec,
        "trailing_silence_sec": trailing_silence_sec,
        "speech_duration_sec": speech_duration_sec,
        "hard_clipped_samples": hard_clipped,
        "near_clipped_samples": near_clipped,
        "dc_offset": dc_offset,
        "speech_rms_std": speech_rms_std
    }

def main():
    real_voice_dir = r"tools\BuddyBenchmark\Datasets\RealVoice"
    wav_files = sorted(glob.glob(os.path.join(real_voice_dir, "RV*.wav")))
    
    results = []
    print(f"Analyzing {len(wav_files)} WAV files in {real_voice_dir}...\n")
    for wf in wav_files:
        info = analyze_wav(wf)
        results.append(info)
        print(f"=== {info['file']} ===")
        print(f"  Duration: {info['duration_sec']}s (Speech: {info['speech_duration_sec']}s, Leading: {info['leading_silence_sec']}s, Trailing: {info['trailing_silence_sec']}s)")
        print(f"  Format: {info['sample_rate']}Hz, {info['bit_depth']}-bit, {info['channels']} channel(s)")
        print(f"  Levels: Peak {info['peak_dbfs']} dBFS ({info['peak_sample']}) | Speech RMS {info['speech_rms_dbfs']} dBFS | Noise Floor {info['noise_floor_dbfs']} dBFS")
        print(f"  Acoustics: SNR {info['speech_snr_db']} dB | Dynamic Range {info['dynamic_range_db']} dB | Crest Factor {info['crest_factor_db']} dB")
        print(f"  Quality: Hard Clipped {info['hard_clipped_samples']} | Near Clipped (>32000) {info['near_clipped_samples']} | DC Offset {info['dc_offset']}")
        print(f"  Zeros: {info['zero_samples']} ({info['zero_percentage']}%)")
        print()

    out_json = os.path.join(real_voice_dir, "audio_analysis.json")
    with open(out_json, "w") as f:
        json.dump(results, f, indent=2)
    print(f"Wrote full audio analysis to {out_json}")

if __name__ == "__main__":
    main()
