import inspect
from test_vad_comparison import setup_cuda_environment
setup_cuda_environment()
from faster_whisper import WhisperModel

sig = inspect.signature(WhisperModel.transcribe)
print("WhisperModel.transcribe parameters:")
for name, param in sig.parameters.items():
    print(f"  {name}: default={param.default}")
