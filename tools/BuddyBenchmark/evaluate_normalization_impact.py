import json

with open("tools/BuddyBenchmark/whisper_ab_results.json", "r") as f:
    ab_data = json.load(f)

c_items = ab_data["Config_C"]["items"]

print("Evaluation of Configuration C Raw Whisper vs BuddySpeechNormalizer:")
print("-" * 75)
for item in c_items:
    file_id = item["id"]
    gt = item["ground_truth"]
    raw = item["raw_text"]
    norm = item["norm_text"]
    latency = item["latency_ms"]
    print(f"[{file_id}] Ground Truth: '{gt}'")
    print(f"       Whisper Raw:   '{raw}' ({latency:.1f} ms)")
    print(f"       Whisper Norm:  '{norm}'")
