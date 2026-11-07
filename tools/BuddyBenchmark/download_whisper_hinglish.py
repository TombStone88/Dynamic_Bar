import os
import sys
from huggingface_hub import snapshot_download

model_id = "abhishekgautamm/whisper-tiny-hinglish-v2"
target_dir = os.path.join(os.path.dirname(__file__), "models", "whisper-tiny-hinglish-v2")

print(f"Downloading {model_id} (ct2/int8) into {target_dir}...")
local_path = snapshot_download(
    repo_id=model_id,
    allow_patterns=["ct2/int8/*"],
    local_dir=target_dir
)
print(f"Successfully downloaded to: {local_path}")
