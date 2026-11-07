import os
import sys
import time
import json
import wave
import math
import ctypes
import numpy as np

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
        return True  # Conversational query
    clean = clean_string(hypothesis)
    clean_target = clean_string(expected_target)

    if expected_tool == "open_application":
        has_verb = any(clean.startswith(v) for v in ["open", "launch", "start", "please open"])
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
        "settings": ["settings"],
        "spotify": ["spotify"]
    }
    syns = target_synonyms.get(expected_target, [expected_target])
    return any(s in clean for s in syns)

def get_process_ram_mb():
    try:
        import psutil
        return psutil.Process().memory_info().rss / (1024 * 1024)
    except Exception:
        # Fallback via Win32 ctypes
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

def get_gpu_vram_mb():
    try:
        import torch
        if torch.cuda.is_available():
            return torch.cuda.memory_allocated() / (1024 * 1024)
    except Exception:
        pass
    return 0.0

print("ASR Evaluation Module loaded successfully.")
