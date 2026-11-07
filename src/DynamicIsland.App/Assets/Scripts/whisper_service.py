import os
import sys
import json
import time
import argparse
import traceback
from http.server import HTTPServer, BaseHTTPRequestHandler
import numpy as np

INITIAL_PROMPT = (
    "Buddy desktop assistant for Windows 11. "
    "Apps and commands: Google Chrome, Chrome, VS Code, Visual Studio Code, Steam, Discord, "
    "Notepad, Calculator, Terminal, PowerShell, Windows Settings, Task Manager, Spotify, "
    "File Explorer, Command Prompt. "
    "Games: GTA 6, Grand Theft Auto, Minecraft, Cyberpunk, Valorant, Counter-Strike. "
    "Actions: Search YouTube for, Search Google for, Search web for, Open folder, "
    "Find files, Close window, Minimize window, Mute microphone, Unmute microphone, "
    "Yes, Confirm, Proceed, Cancel, Stop, Affirmative, Negative."
)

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
            try:
                print(f"[WhisperService] Attempting to load '{model_name}' on CUDA (float16)...", flush=True)
                model = WhisperModel(model_name, device="cuda", compute_type="float16")
                # Warm up
                dummy = np.zeros(16000, dtype=np.float32)
                list(model.transcribe(dummy, beam_size=1)[0])
                print(f"[WhisperService] Model '{model_name}' successfully loaded on CUDA.", flush=True)
                return model, "cuda", "float16"
            except Exception as ex:
                print(f"[WhisperService] CUDA initialization failed: {ex}. Falling back to CPU...", flush=True)

    # CPU fallback
    print(f"[WhisperService] Loading '{model_name}' on CPU (int8)...", flush=True)
    model = WhisperModel(model_name, device="cpu", compute_type="int8", cpu_threads=4)
    dummy = np.zeros(16000, dtype=np.float32)
    list(model.transcribe(dummy, beam_size=1)[0])
    print(f"[WhisperService] Model '{model_name}' successfully loaded on CPU.", flush=True)
    return model, "cpu", "int8"

class WhisperRequestHandler(BaseHTTPRequestHandler):
    model = None
    device_info = {}

    def log_message(self, format, *args):
        # Suppress default noisy access logs
        pass

    def do_GET(self):
        if self.path in ("/health", "/status"):
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            resp = {
                "status": "ready",
                "engine": "faster-whisper",
                **WhisperRequestHandler.device_info
            }
            self.wfile.write(json.dumps(resp).encode("utf-8"))
        else:
            self.send_response(404)
            self.end_headers()

    def do_POST(self):
        if self.path == "/transcribe":
            content_length = int(self.headers.get("Content-Length", 0))
            if content_length == 0:
                self.send_response(400)
                self.end_headers()
                return

            audio_bytes = self.rfile.read(content_length)
            t0 = time.time()

            try:
                # Expect raw 16kHz, 16-bit Mono PCM bytes
                audio_np = np.frombuffer(audio_bytes, dtype=np.int16).astype(np.float32) / 32768.0

                if len(audio_np) < 1600: # < 100ms
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.end_headers()
                    self.wfile.write(json.dumps({
                        "text": "",
                        "confidence": 0.0,
                        "avg_logprob": 0.0,
                        "no_speech_prob": 1.0,
                        "is_uncertain": False,
                        "duration_ms": 0
                    }).encode("utf-8"))
                    return

                segments, info = WhisperRequestHandler.model.transcribe(
                    audio_np,
                    beam_size=1,
                    language="en",
                    initial_prompt=INITIAL_PROMPT,
                    vad_filter=True,
                    vad_parameters=dict(min_silence_duration_ms=250),
                    word_timestamps=True
                )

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

                    for s in seg_list:
                        text_parts.append(s.text.strip())
                        total_logprob += s.avg_logprob
                        total_no_speech += s.no_speech_prob
                        if s.words:
                            for w in s.words:
                                all_word_probs.append(w.probability)

                    full_text = " ".join(text_parts).strip()
                    avg_logprob = total_logprob / len(seg_list)
                    avg_no_speech = total_no_speech / len(seg_list)

                    if all_word_probs:
                        confidence = sum(all_word_probs) / len(all_word_probs)
                    else:
                        confidence = float(np.exp(avg_logprob))
                    confidence = max(0.0, min(1.0, confidence))

                    # Requirement 10: Uncertainty detection
                    is_uncertain = (
                        avg_logprob < -0.80 or
                        confidence < 0.60 or
                        (all_word_probs and min(all_word_probs) < 0.35)
                    )

                    resp = {
                        "text": full_text,
                        "confidence": round(confidence, 3),
                        "avg_logprob": round(avg_logprob, 3),
                        "no_speech_prob": round(avg_no_speech, 3),
                        "is_uncertain": is_uncertain,
                        "duration_ms": duration_ms
                    }

                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(json.dumps(resp).encode("utf-8"))

            except Exception as ex:
                self.send_response(500)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(json.dumps({"error": str(ex)}).encode("utf-8"))

        elif self.path == "/shutdown":
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b'{"status":"shutting_down"}')
            import threading
            threading.Thread(target=self.server.shutdown).start()
        else:
            self.send_response(404)
            self.end_headers()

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

    server_address = ("127.0.0.1", args.port)
    httpd = HTTPServer(server_address, WhisperRequestHandler)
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
