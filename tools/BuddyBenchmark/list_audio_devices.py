import subprocess
import json

ps_script = """
Get-CimInstance Win32_SoundDevice | Select-Object Name, Status, Manufacturer | ConvertTo-Json
"""
out = subprocess.check_output(["powershell", "-Command", ps_script], text=True)
print("Sound Devices:")
print(out)
