import os
import sys
import time
import json
import wave
import ctypes
import numpy as np

# ── Setup CUDA DLLs for Windows ──────────────────────────────────────────────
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

# ── Metrics Helper Functions ─────────────────────────────────────────────────

def tokenize(text):
    if not text:
        return []
    chars_to_replace = ".,!?;:\t\r\n"
    for c in chars_to_replace:
        text = text.replace(c, " ")
    return [w.lower().strip() for w in text.split() if w.strip()]

def clean_string(text):
    return " ".join(tokenize(text))

def calculate_wer(reference, hypothesis):
    ref_words = tokenize(reference)
    hyp_words = tokenize(hypothesis)
    if not ref_words:
        return 0.0 if not hyp_words else 1.0

    d = [[0] * (len(hyp_words) + 1) for _ in range(len(ref_words) + 1)]
    for i in range(len(ref_words) + 1):
        d[i][0] = i
    for j in range(len(hyp_words) + 1):
        d[0][j] = j

    for i in range(1, len(ref_words) + 1):
        for j in range(1, len(hyp_words) + 1):
            cost = 0 if ref_words[i - 1] == hyp_words[j - 1] else 1
            d[i][j] = min(
                d[i - 1][j] + 1,        # deletion
                d[i][j - 1] + 1,        # insertion
                d[i - 1][j - 1] + cost   # substitution
            )

    return float(d[len(ref_words)][len(hyp_words)]) / len(ref_words)

def calculate_cer(reference, hypothesis):
    clean_ref = clean_string(reference)
    clean_hyp = clean_string(hypothesis)
    if not clean_ref:
        return 0.0 if not clean_hyp else 1.0

    d = [[0] * (len(clean_hyp) + 1) for _ in range(len(clean_ref) + 1)]
    for i in range(len(clean_ref) + 1):
        d[i][0] = i
    for j in range(len(clean_hyp) + 1):
        d[0][j] = j

    for i in range(1, len(clean_ref) + 1):
        for j in range(1, len(clean_hyp) + 1):
            cost = 0 if clean_ref[i - 1] == clean_hyp[j - 1] else 1
            d[i][j] = min(
                d[i - 1][j] + 1,
                d[i][j - 1] + 1,
                d[i - 1][j - 1] + cost
            )

    return float(d[len(clean_ref)][len(clean_hyp)]) / len(clean_ref)

def check_command_recognition(hypothesis, expected_tool, expected_target):
    if not expected_tool:
        return True  # Conversational sentence
    clean = clean_string(hypothesis)
    clean_target = clean_string(expected_target)

    if expected_tool == "open_application":
        has_verb = any(v in clean for v in ["open", "launch", "start", "please open"])
        target_synonyms = {
            "chrome": ["chrome", "google chrome"],
            "calc": ["calc", "calculator"],
            "notepad": ["notepad", "nodepad"],
            "settings": ["settings", "setting"],
            "spotify": ["spotify"]
        }
        syns = target_synonyms.get(clean_target, [clean_target])
        has_target = any(s in clean for s in syns)
        return has_verb and has_target

    return clean_target in clean

def check_app_name_recognition(hypothesis, expected_target):
    if not expected_target:
        return True
    clean = clean_string(hypothesis)
    target_synonyms = {
        "chrome": ["chrome", "google chrome"],
        "calc": ["calc", "calculator"],
        "notepad": ["notepad", "nodepad"],
        "settings": ["settings", "setting"],
        "spotify": ["spotify"]
    }
    syns = target_synonyms.get(expected_target, [expected_target])
    return any(s in clean for s in syns)

def get_process_ram_mb():
    class PROCESS_MEMORY_COUNTERS(ctypes.Structure):
        _fields_ = [
            ("cb", ctypes.c_ulong),
            ("PageFaultCount", ctypes.c_ulong),
            ("PeakWorkingSetSize", ctypes.c_size_t),
            ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
            ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t),
            ("PeakPagefileUsage", ctypes.c_size_t),
        ]
    counters = PROCESS_MEMORY_COUNTERS()
    counters.cb = ctypes.sizeof(PROCESS_MEMORY_COUNTERS)
    handle = ctypes.windll.kernel32.GetCurrentProcess()
    if ctypes.windll.psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
        return counters.WorkingSetSize / (1024 * 1024)
    return 0.0

def get_nvml_vram_mb():
    # Use nvidia-smi via subprocess or Win32 call if available
    try:
        import subprocess
        output = subprocess.check_output(
            ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
            stderr=subprocess.DEVNULL, text=True
        )
        return float(output.strip().split("\n")[0])
    except Exception:
        return 0.0

# ── Load Audio Dataset ───────────────────────────────────────────────────────
dataset_dir = os.path.join(os.path.dirname(__file__), "Datasets", "RealVoice")
manifest_path = os.path.join(dataset_dir, "manifest.json")
with open(manifest_path, "r", encoding="utf-8") as f:
    manifest = json.load(f)

# Pre-load audio buffers to ensure 100% identical input
audio_buffers = {}
for item in manifest:
    wav_path = os.path.join(dataset_dir, item["WavFileName"])
    with wave.open(wav_path, "rb") as wf:
        n_frames = wf.getnframes()
        rate = wf.getframerate()
        pcm_bytes = wf.readframes(n_frames)
        audio_np = np.frombuffer(pcm_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        duration_s = n_frames / float(rate)
        audio_buffers[item["Id"]] = {
            "path": wav_path,
            "bytes": pcm_bytes,
            "np": audio_np,
            "duration_s": duration_s
        }

print(f"Loaded {len(audio_buffers)} real audio recordings from manifest.")

# ── Evaluation Runner ────────────────────────────────────────────────────────
results = {}

def evaluate_model(model_id_or_path, name, device, compute_type, beam_size, is_whisper_tiny=False):
    print(f"\n=======================================================")
    print(f"Evaluating: {name} ({device}, {compute_type}, beam={beam_size})")
    print(f"=======================================================")

    ram_before = get_process_ram_mb()
    vram_before = get_nvml_vram_mb()

    t_load_start = time.time()
    try:
        model = WhisperModel(model_id_or_path, device=device, compute_type=compute_type)
        # Warm-up run with 0.1s silence
        dummy = np.zeros(1600, dtype=np.float32)
        list(model.transcribe(dummy, beam_size=1)[0])
        load_time_s = time.time() - t_load_start
        load_failed = False
        load_error = ""
    except Exception as ex:
        load_time_s = time.time() - t_load_start
        load_failed = True
        load_error = str(ex)
        print(f"FAILED TO LOAD: {ex}")
        return {
            "name": name,
            "device": device,
            "compute_type": compute_type,
            "beam_size": beam_size,
            "load_time_s": load_time_s,
            "load_failed": True,
            "load_error": load_error,
            "items": []
        }

    ram_after_load = get_process_ram_mb()
    vram_after_load = get_nvml_vram_mb()
    ram_usage_mb = max(0.0, ram_after_load - ram_before)
    vram_usage_mb = max(0.0, vram_after_load - vram_before) if device == "cuda" else 0.0

    print(f"Loaded in {load_time_s:.3f}s | RAM: {ram_after_load:.1f} MB (+{ram_usage_mb:.1f} MB) | VRAM: {vram_after_load:.1f} MB (+{vram_usage_mb:.1f} MB)")

    items_results = []
    latencies = []
    exact_matches = 0
    cmd_recognized = 0
    app_recognized = 0
    wers = []
    cers = []

    for item in manifest:
        rec_id = item["Id"]
        gt = item["GroundTruth"]
        exp_tool = item.get("ExpectedTool", "")
        exp_target = item.get("ExpectedTarget", "")
        audio_np = audio_buffers[rec_id]["np"]

        t_infer_start = time.time()
        try:
            segments, info = model.transcribe(
                audio_np,
                beam_size=beam_size,
                without_timestamps=True,
                condition_on_previous_text=False
            )
            raw_text = " ".join(s.text.strip() for s in segments).strip()
            infer_ms = (time.time() - t_infer_start) * 1000.0
            infer_failed = False
            infer_error = ""
        except Exception as ex:
            raw_text = ""
            infer_ms = (time.time() - t_infer_start) * 1000.0
            infer_failed = True
            infer_error = str(ex)

        norm_text = clean_string(raw_text)
        clean_gt = clean_string(gt)

        wer = calculate_wer(clean_gt, norm_text)
        cer = calculate_cer(clean_gt, norm_text)
        is_exact = (norm_text == clean_gt)
        is_cmd = check_command_recognition(norm_text, exp_tool, exp_target)
        is_app = check_app_name_recognition(norm_text, exp_target)

        latencies.append(infer_ms)
        wers.append(wer)
        cers.append(cer)
        if is_exact: exact_matches += 1
        if is_cmd: cmd_recognized += 1
        if is_app: app_recognized += 1

        print(f"  [{rec_id}] GT: '{gt}' -> Hyp: '{raw_text}' | WER: {wer:.2f} | {infer_ms:.1f}ms | Cmd: {is_cmd} | App: {is_app}")

        items_results.append({
            "id": rec_id,
            "ground_truth": gt,
            "raw_text": raw_text,
            "norm_text": norm_text,
            "latency_ms": round(infer_ms, 1),
            "wer": round(wer, 4),
            "cer": round(cer, 4),
            "exact_match": is_exact,
            "command_recognized": is_cmd,
            "app_recognized": is_app,
            "infer_failed": infer_failed,
            "infer_error": infer_error
        })

    mean_lat = float(np.mean(latencies))
    median_lat = float(np.median(latencies))
    p95_lat = float(np.percentile(latencies, 95))
    min_lat = float(np.min(latencies))
    max_lat = float(np.max(latencies))
    avg_wer = float(np.mean(wers))
    avg_cer = float(np.mean(cers))

    summary = {
        "name": name,
        "device": device,
        "compute_type": compute_type,
        "beam_size": beam_size,
        "load_time_s": round(load_time_s, 3),
        "load_failed": False,
        "ram_usage_mb": round(ram_usage_mb, 1),
        "vram_usage_mb": round(vram_usage_mb, 1),
        "total_samples": len(manifest),
        "exact_match_count": exact_matches,
        "exact_match_rate": round(exact_matches / len(manifest), 4),
        "command_recognition_count": cmd_recognized,
        "command_recognition_rate": round(cmd_recognized / len(manifest), 4),
        "app_recognition_count": app_recognized,
        "app_recognition_rate": round(app_recognized / len(manifest), 4),
        "avg_wer": round(avg_wer, 4),
        "avg_cer": round(avg_cer, 4),
        "mean_latency_ms": round(mean_lat, 1),
        "median_latency_ms": round(median_lat, 1),
        "p95_latency_ms": round(p95_lat, 1),
        "min_latency_ms": round(min_lat, 1),
        "max_latency_ms": round(max_lat, 1),
        "items": items_results
    }
    return summary

# ── Run Candidate 2: Whisper Tiny Hinglish v2 ─────────────────────────────────
whisper_tiny_ct2_path = os.path.join(os.path.dirname(__file__), "models", "whisper-tiny-hinglish-v2", "ct2", "int8")

# 1. Whisper Tiny Hinglish v2 - CUDA INT8 (Beam 1)
results["Whisper_Tiny_Hinglish_v2_CUDA_Beam1"] = evaluate_model(
    whisper_tiny_ct2_path,
    name="Whisper Tiny Hinglish v2 (CUDA int8, Beam 1)",
    device="cuda",
    compute_type="int8",
    beam_size=1,
    is_whisper_tiny=True
)

# 2. Whisper Tiny Hinglish v2 - CUDA INT8 (Beam 5)
results["Whisper_Tiny_Hinglish_v2_CUDA_Beam5"] = evaluate_model(
    whisper_tiny_ct2_path,
    name="Whisper Tiny Hinglish v2 (CUDA int8, Beam 5)",
    device="cuda",
    compute_type="int8",
    beam_size=5,
    is_whisper_tiny=True
)

# 3. Whisper Tiny Hinglish v2 - CPU INT8 (Beam 1)
results["Whisper_Tiny_Hinglish_v2_CPU_Beam1"] = evaluate_model(
    whisper_tiny_ct2_path,
    name="Whisper Tiny Hinglish v2 (CPU int8, Beam 1)",
    device="cpu",
    compute_type="int8",
    beam_size=1,
    is_whisper_tiny=True
)

# 4. Whisper Tiny Hinglish v2 - CPU INT8 (Beam 5)
results["Whisper_Tiny_Hinglish_v2_CPU_Beam5"] = evaluate_model(
    whisper_tiny_ct2_path,
    name="Whisper Tiny Hinglish v2 (CPU int8, Beam 5)",
    device="cpu",
    compute_type="int8",
    beam_size=5,
    is_whisper_tiny=True
)

# ── Save Results JSON ────────────────────────────────────────────────────────
output_json_path = os.path.join(os.path.dirname(__file__), "asr_model_comparison_results.json")
with open(output_json_path, "w", encoding="utf-8") as f:
    json.dump(results, f, indent=2)

print(f"\nAll evaluations complete! Results saved to: {output_json_path}")
