import sys
import os

print(f"Python: {sys.version}")
print(f"Platform: {sys.platform}")

# Check faster-whisper
try:
    import faster_whisper
    print(f"faster-whisper version: {faster_whisper.__version__}")
except Exception as e:
    print(f"faster-whisper not available: {e}")

# Check ctranslate2 and CUDA
try:
    import ctranslate2
    print(f"ctranslate2 version: {ctranslate2.__version__}")
    print(f"CUDA device count: {ctranslate2.get_cuda_device_count()}")
except Exception as e:
    print(f"ctranslate2 check failed: {e}")

# Check Vosk
try:
    import vosk
    print(f"Vosk module: {vosk}")
except Exception as e:
    print(f"Vosk not available in python: {e}")
