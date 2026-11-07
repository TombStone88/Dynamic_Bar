import wave
import numpy as np

def get_spectral_stats(wav_path):
    with wave.open(wav_path, "rb") as wf:
        raw = wf.readframes(wf.getnframes())
    samples = np.frombuffer(raw, dtype=np.int16).astype(np.float32)
    sr = 16000

    # FFT over speech region
    fft_vals = np.abs(np.fft.rfft(samples))
    freqs = np.fft.rfftfreq(len(samples), 1.0 / sr)

    total_energy = np.sum(fft_vals ** 2)
    # Band energies:
    # Sub-bass: 0 - 250 Hz
    # Low-mid (fundamentals/vowels): 250 - 1000 Hz
    # Mid (formants F1/F2): 1000 - 3000 Hz
    # High (fricatives/sibilance /k/, /s/, /t/): 3000 - 8000 Hz
    b_sub = np.sum(fft_vals[(freqs >= 0) & (freqs < 250)] ** 2) / total_energy
    b_low = np.sum(fft_vals[(freqs >= 250) & (freqs < 1000)] ** 2) / total_energy
    b_mid = np.sum(fft_vals[(freqs >= 1000) & (freqs < 3000)] ** 2) / total_energy
    b_high = np.sum(fft_vals[(freqs >= 3000) & (freqs <= 8000)] ** 2) / total_energy

    # Spectral centroid (brightness)
    centroid = np.sum(freqs * fft_vals) / np.sum(fft_vals)

    return {
        "file": wav_path.split("\\")[-1],
        "centroid_hz": round(centroid, 1),
        "sub_bass_pct": round(b_sub * 100, 1),
        "low_mid_pct": round(b_low * 100, 1),
        "mid_pct": round(b_mid * 100, 1),
        "high_fricative_pct": round(b_high * 100, 1)
    }

files = [
    r"tools\BuddyBenchmark\Datasets\RealVoice\RV01_open_chrome.wav",
    r"tools\BuddyBenchmark\Datasets\RealVoice\RV06_open_google_chrome.wav",
    r"tools\BuddyBenchmark\Datasets\RealVoice\RV07_please_open_chrome.wav"
]

print("=== SPECTRAL POWER DISTRIBUTION COMPARISON ===")
for f in files:
    stats = get_spectral_stats(f)
    print(f"File: {stats['file']}")
    print(f"  Spectral Centroid: {stats['centroid_hz']} Hz")
    print(f"  Sub-Bass (<250Hz): {stats['sub_bass_pct']}% | Low-Mid (250-1000Hz): {stats['low_mid_pct']}%")
    print(f"  Mid (1-3kHz): {stats['mid_pct']}% | High/Fricatives (3-8kHz): {stats['high_fricative_pct']}%")
    print()
