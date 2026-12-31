import os
import sys
import json
import time
import argparse
import traceback
import threading
import wave
import csv
import inspect
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler
import numpy as np

# Configuration C: initial_prompt is strictly None; domain conditioning is handled by post-ASR BuddySpeechNormalizer.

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

def load_model(model_name="base.en", device="auto"):
    setup_cuda_environment()
    from faster_whisper import WhisperModel
    import ctranslate2

    if device in ("auto", "cuda"):
        if ctranslate2.get_cuda_device_count() > 0:
            # 1. First priority: CUDA int8_float16 (38% faster load, 37% faster inference, 50% less VRAM on RTX 3050)
            try:
                print(f"[WhisperService] Attempting to load '{model_name}' on CUDA (int8_float16)...", flush=True)
                model = WhisperModel(model_name, device="cuda", compute_type="int8_float16")
                dummy = np.zeros(16000, dtype=np.float32)
                list(model.transcribe(dummy, beam_size=1)[0])
                print(f"[WhisperService] Model '{model_name}' successfully loaded on CUDA (int8_float16).", flush=True)
                return model, "cuda", "int8_float16"
            except Exception as ex1:
                print(f"[WhisperService] CUDA int8_float16 load failed: {ex1}. Trying float16...", flush=True)
                # 2. Second priority: CUDA float16
                try:
                    model = WhisperModel(model_name, device="cuda", compute_type="float16")
                    dummy = np.zeros(16000, dtype=np.float32)
                    list(model.transcribe(dummy, beam_size=1)[0])
                    print(f"[WhisperService] Model '{model_name}' successfully loaded on CUDA (float16).", flush=True)
                    return model, "cuda", "float16"
                except Exception as ex2:
                    print(f"[WhisperService] CUDA float16 load failed: {ex2}. Falling back to CPU...", flush=True)

    # 3. Third priority: CPU fallback (int8, 4 threads)
    print(f"[WhisperService] Loading '{model_name}' on CPU (int8)...", flush=True)
    model = WhisperModel(model_name, device="cpu", compute_type="int8", cpu_threads=4)
    dummy = np.zeros(16000, dtype=np.float32)
    list(model.transcribe(dummy, beam_size=1)[0])
    print(f"[WhisperService] Model '{model_name}' successfully loaded on CPU.", flush=True)
    return model, "cpu", "int8"

class WhisperRequestHandler(BaseHTTPRequestHandler):
    model = None
    device_info = {}
    _model_lock = threading.Lock()

    def log_message(self, format, *args):
        # Suppress default noisy access logs
        pass

    def _send_json(self, status_code, data):
        try:
            payload = json.dumps(data).encode("utf-8")
            self.send_response(status_code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        except Exception:
            pass

    def _log_debug_audio(self, audio_bytes, raw_text, confidence):
        try:
            if os.environ.get("BUDDY_DEBUG_AUDIO") == "1":
                try:
                    debug_dir = os.path.abspath("debug_audio")
                    os.makedirs(debug_dir, exist_ok=True)
                    ts_str = time.strftime("%Y%m%d_%H%M%S")
                    ts_ms = int(time.time() * 1000)
                    wav_filename = f"audio_{ts_str}_{ts_ms % 1000:03d}.wav"
                    wav_path = os.path.join(debug_dir, wav_filename)
                    with wave.open(wav_path, "wb") as wf:
                        wf.setnchannels(1)
                        wf.setsampwidth(2)
                        wf.setframerate(16000)
                        wf.writeframes(audio_bytes)
                except Exception:
                    pass

            try:
                csv_path = os.path.abspath("debug_log.csv")
                file_exists = os.path.exists(csv_path)
                normalized_text = self.headers.get("X-Normalized-Text", "none")
                action = self.headers.get("X-Action", "none")
                app_heard = self.headers.get("X-App-Heard", "none")
                app_matched = self.headers.get("X-App-Matched", "none")
                match_score = self.headers.get("X-Match-Score", "none")
                timestamp_iso = time.strftime("%Y-%m-%d %H:%M:%S")
                with open(csv_path, "a", newline="", encoding="utf-8") as f:
                    writer = csv.writer(f)
                    if not file_exists:
                        writer.writerow(["timestamp", "raw_text", "confidence", "normalized_text", "action", "app_heard", "app_matched", "match_score"])
                    writer.writerow([timestamp_iso, raw_text, round(confidence, 3), normalized_text, action, app_heard, app_matched, match_score])
            except Exception:
                pass
        except Exception:
            pass

    def do_GET(self):
        if self.path in ("/health", "/status"):
            resp = {
                "status": "ready",
                "engine": "faster-whisper",
                **WhisperRequestHandler.device_info
            }
            self._send_json(200, resp)
        else:
            self._send_json(404, {"error": "Endpoint not found."})

    def do_POST(self):
        if self.path == "/transcribe":
            cl_header = self.headers.get("Content-Length", "")
            if not cl_header.isdigit() or int(cl_header) <= 0:
                self._send_json(400, {"error": "Invalid or missing Content-Length header."})
                return

            content_length = int(cl_header)
            if content_length > 10 * 1024 * 1024:
                self._send_json(400, {"error": "Audio payload exceeds maximum limit of 10MB."})
                return

            audio_bytes = self.rfile.read(content_length)
            t0 = time.time()

            try:
                # Ensure even byte count for 16-bit PCM
                if len(audio_bytes) % 2 != 0:
                    audio_bytes = audio_bytes[:len(audio_bytes) - 1]

                # Expect raw 16kHz, 16-bit Mono PCM bytes (32,000 bytes/sec)
                # At least 100ms required (1600 samples = 3200 bytes)
                if len(audio_bytes) < 3200:
                    resp = {
                        "text": "",
                        "confidence": 0.0,
                        "avg_logprob": 0.0,
                        "no_speech_prob": 1.0,
                        "is_uncertain": False,
                        "duration_ms": 0
                    }
                    self._log_debug_audio(audio_bytes, "", 0.0)
                    self._send_json(200, resp)
                    return

                audio_np = np.frombuffer(audio_bytes, dtype=np.int16).astype(np.float32) / 32768.0

                hotwords_b64 = (self.headers.get("X-Hotwords-B64") or "").strip()
                if hotwords_b64:
                    try:
                        import base64
                        hotwords_header = base64.b64decode(hotwords_b64).decode("utf-8", errors="ignore").strip()[:400]
                    except Exception:
                        hotwords_header = (self.headers.get("X-Hotwords") or "").strip()[:400]
                else:
                    hotwords_header = (self.headers.get("X-Hotwords") or "").strip()[:400]

                # Thread-safe model transcription with Configuration C (No prompt, no prev text, optional dynamic hotwords)
                with WhisperRequestHandler._model_lock:
                    transcribe_kwargs = dict(
                        beam_size=1,
                        language="en",
                        initial_prompt=None,
                        condition_on_previous_text=False,
                        temperature=0.0,
                        vad_filter=True,
                        vad_parameters=dict(min_silence_duration_ms=250, speech_pad_ms=400),
                        word_timestamps=False
                    )
                    transcribe_params = inspect.signature(WhisperRequestHandler.model.transcribe).parameters
                    if hotwords_header and "hotwords" in transcribe_params:
                        transcribe_kwargs["hotwords"] = hotwords_header
                    if "repetition_penalty" in transcribe_params:
                        transcribe_kwargs["repetition_penalty"] = 1.15
                    if "no_repeat_ngram_size" in transcribe_params:
                        transcribe_kwargs["no_repeat_ngram_size"] = 3

                    segments, info = WhisperRequestHandler.model.transcribe(audio_np, **transcribe_kwargs)
                    seg_list = list(segments)

                duration_ms = int((time.time() - t0) * 1000)

                if not seg_list:
                    resp = {
                        "text": "",
                        "confidence": 0.0,
                        "avg_logprob": 0.0,
                        "no_speech_prob": 1.0,
                        "is_uncertain": False,
                        "duration_ms": duration_ms
                    }
                else:
                    text_parts = []
                    total_logprob = 0.0
                    total_no_speech = 0.0
                    all_word_probs = []
                    words_list = []

                    for s in seg_list:
                        text_parts.append(s.text.strip())
                        total_logprob += s.avg_logprob
                        total_no_speech += s.no_speech_prob
                        if s.words:
                            for w in s.words:
                                all_word_probs.append(w.probability)
                                words_list.append({"word": w.word, "prob": round(float(w.probability), 3)})

                    full_text = " ".join(text_parts).strip()
                    avg_logprob = total_logprob / len(seg_list)
                    avg_no_speech = total_no_speech / len(seg_list)

                    if all_word_probs:
                        confidence = sum(all_word_probs) / len(all_word_probs)
                    else:
                        confidence = float(np.exp(avg_logprob))
                    confidence = max(0.0, min(1.0, confidence))

                    # Calibrated acoustic uncertainty: low logprob, very low word probability, or high silence
                    is_uncertain = bool(
                        avg_logprob < -1.1 or
                        confidence < 0.35 or
                        avg_no_speech > 0.65 or
                        (all_word_probs and min(all_word_probs) < 0.20)
                    )

                    resp = {
                        "text": full_text,
                        "confidence": round(confidence, 3),
                        "avg_logprob": round(avg_logprob, 3),
                        "no_speech_prob": round(avg_no_speech, 3),
                        "is_uncertain": is_uncertain,
                        "duration_ms": duration_ms,
                        "words": words_list
                    }

                self._log_debug_audio(audio_bytes, resp.get("text", ""), resp.get("confidence", 0.0))
                self._send_json(200, resp)

            except Exception as ex:
                traceback.print_exc()
                self._send_json(500, {
                    "error": str(ex),
                    "text": "",
                    "confidence": 0.0,
                    "avg_logprob": 0.0,
                    "no_speech_prob": 1.0,
                    "is_uncertain": False,
                    "duration_ms": 0
                })

        elif self.path == "/shutdown":
            self._send_json(200, {"status": "shutting_down"})
            def _shutdown():
                time.sleep(0.15)
                self.server.shutdown()
            threading.Thread(target=_shutdown, daemon=True).start()
        else:
            self._send_json(404, {"error": "Endpoint not found."})

def main():
    parser = argparse.ArgumentParser(description="Buddy Faster-Whisper Local Service")
    parser.add_argument("--port", type=int, default=11435, help="HTTP service port")
    parser.add_argument("--model", type=str, default="base.en", help="faster-whisper model size (base.en, small.en, tiny.en)")
    parser.add_argument("--device", type=str, default="auto", choices=["auto", "cuda", "cpu"], help="Inference device")
    args = parser.parse_args()

    model, actual_device, compute_type = load_model(args.model, args.device)
    WhisperRequestHandler.model = model
    WhisperRequestHandler.device_info = {
        "model": args.model,
        "device": actual_device,
        "compute_type": compute_type,
        "port": args.port
    }

    # Disable socket reuse on Windows to prevent multiple sidecars from silently hijacking the same port
    ThreadingHTTPServer.allow_reuse_address = False
    server_address = ("127.0.0.1", args.port)

    try:
        httpd = ThreadingHTTPServer(server_address, WhisperRequestHandler)
        httpd.daemon_threads = True
    except OSError as ex:
        print(f"[WhisperService] Fatal: Failed to bind to 127.0.0.1:{args.port}: {ex}", flush=True)
        sys.exit(1)

    print(f"[WhisperService] Faster-Whisper server ready at http://127.0.0.1:{args.port} ({actual_device}/{compute_type})", flush=True)

    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        httpd.server_close()
        print("[WhisperService] Server stopped.", flush=True)

if __name__ == "__main__":
    main()
