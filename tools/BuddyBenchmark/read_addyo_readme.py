import urllib.request

try:
    url = "https://huggingface.co/addyo07/nemotron-3.5-0.6b-hinglish/raw/main/README.md"
    req = urllib.request.Request(url, headers={"User-Agent": "curl/7.68.0"})
    with urllib.request.urlopen(req) as resp:
        print(resp.read().decode("utf-8")[:1500])
except Exception as e:
    print(e)
