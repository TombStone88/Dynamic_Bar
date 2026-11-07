import requests

redirect_url = "https://vertexaisearch.cloud.google.com/grounding-api-redirect/AUZIYQFsEuNH3-UZhg5avL1MVbhyq246mEQ1VHyVTx5Tpx0xglt8A2VlRRv3ctPYkJeztlatCQ4vYLK4nNNp5meiacJcXBclyPiTWgCjlWzB7z1RH1Xfkn_Vy7Ms0AXOuj6Va-6svaOYdn0z"
r = requests.get(redirect_url, allow_redirects=False)
print("Location:", r.headers.get("Location"))
