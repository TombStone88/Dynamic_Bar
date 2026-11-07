import requests

candidates = [
    "smajji/nemotron-hinglish-v4",
    "smajji/Nemotron-Hinglish-v4",
    "smajji/nemotron-hinglish",
    "smajji/Nemotron-Hinglish",
    "smajji/nemotron_hinglish_v4",
    "smajji/nemotron-3.5-asr-streaming-0.6b-zh-ja-en-v3",
    "smajji/whisper-small-en-ja",
    "addyo07/nemotron-3.5-0.6b-hinglish",
    "raccoon0016/nemotron-hinglish-asr-checkpoints",
    "nvidia/nemotron-3.5-asr-streaming-0.6b"
]

print("Testing Hugging Face repository endpoints:")
for c in candidates:
    url = f"https://huggingface.co/{c}"
    r = requests.get(url, headers={"User-Agent": "Mozilla/5.0"})
    print(f"  {c:50} -> HTTP {r.status_code}")
