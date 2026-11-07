import subprocess
import base64

ps_code = """
Add-Type -AssemblyName System.Speech
$recs = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
foreach ($r in $recs) {
    Write-Host "SAPI Recognizer: $($r.Name) | Culture: $($r.Culture.Name) | Id: $($r.Id)"
}
if ($recs.Count -eq 0) {
    Write-Host "No SAPI recognizers installed."
}

# Also test Windows.Media.SpeechRecognition
try {
    Add-Type -AssemblyName "System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"
    $asType = [System.Type]::GetType("Windows.Media.SpeechRecognition.SpeechRecognizer, Windows, ContentType=WindowsRuntime")
    if ($asType) {
        Write-Host "Windows.Media.SpeechRecognition.SpeechRecognizer type found: $asType"
        $supported = [Windows.Media.SpeechRecognition.SpeechRecognizer]::SupportedTopicLanguages
        Write-Host "SupportedTopicLanguages count: $($supported.Count)"
        foreach ($lang in $supported) {
            Write-Host " - Language: $($lang.LanguageTag)"
        }
    } else {
        Write-Host "Windows.Media.SpeechRecognition type not found via WinRT."
    }
} catch {
    Write-Host "Windows.Media.SpeechRecognition check error: $($_.Exception.Message)"
}
"""

encoded = base64.b64encode(ps_code.encode("utf-16le")).decode("ascii")
res = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
                     capture_output=True, text=True)
print("STDOUT:")
print(res.stdout)
print("STDERR:")
print(res.stderr)
