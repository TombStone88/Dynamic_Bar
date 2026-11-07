import sys, os, wave, requests, time, subprocess, glob

script_path = r'src\DynamicIsland.App\bin\Release\net8.0-windows10.0.22621.0\win-x64\publish\Assets\Scripts\whisper_service.py'
proc = subprocess.Popen([sys.executable, script_path, '--port', '11435', '--model', 'base.en', '--device', 'auto'])

for i in range(25):
    try:
        r = requests.get('http://127.0.0.1:11435/health', timeout=1)
        if r.status_code == 200:
            print("Faster-Whisper sidecar ready on port 11435.")
            break
    except Exception:
        pass
    time.sleep(0.5)

print('=== TESTING ALL 8 REAL VOICE RECORDINGS AGAINST PUBLISHED WHISPER SERVICE ===')
files = sorted(glob.glob(r'tools\BuddyBenchmark\Datasets\RealVoice\*.wav'))

for f in files:
    name = os.path.basename(f)
    with wave.open(f, 'rb') as wf:
        pcm = wf.readframes(wf.getnframes())
    resp = requests.post('http://127.0.0.1:11435/transcribe', data=pcm, headers={'Content-Type': 'application/octet-stream'})
    data = resp.json()
    txt = data.get("text", "")
    conf = data.get("confidence", 0.0)
    unc = data.get("is_uncertain", False)
    lat = data.get("duration_ms", 0)
    print(f"{name:32} | Text: '{txt:25}' | Conf: {conf:.2f} | Uncertain: {unc} | Latency: {lat}ms")

try:
    requests.post('http://127.0.0.1:11435/shutdown')
    proc.wait(timeout=5)
    print('Sidecar shutdown cleanly.')
except Exception as ex:
    print('Shutdown notice:', ex)
