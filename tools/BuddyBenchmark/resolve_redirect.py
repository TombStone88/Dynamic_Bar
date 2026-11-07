import urllib.request

redirect_url = "https://vertexaisearch.cloud.google.com/grounding-api-redirect/AUZIYQFsEuNH3-UZhg5avL1MVbhyq246mEQ1VHyVTx5Tpx0xglt8A2VlRRv3ctPYkJeztlatCQ4vYLK4nNNp5meiacJcXBclyPiTWgCjlWzB7z1RH1Xfkn_Vy7Ms0AXOuj6Va-6svaOYdn0z"
try:
    req = urllib.request.Request(redirect_url, headers={"User-Agent": "Mozilla/5.0"})
    with urllib.request.urlopen(req) as resp:
        print("Resolved URL:", resp.geturl())
except Exception as e:
    print("Error:", e)
