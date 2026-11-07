from huggingface_hub import HfApi

api = HfApi()
for repo in ["addyo07/nemotron-3.5-0.6b-hinglish", "raccoon0016/nemotron-hinglish-asr-checkpoints", "smajji/nemotron-3.5-asr-streaming-0.6b-zh-ja-en-v3"]:
    try:
        files = list(api.list_repo_files(repo))
        print(f"=== {repo} ===")
        for f in files[:10]:
            print(" ", f)
    except Exception as e:
        print(f"Error {repo}: {e}")
