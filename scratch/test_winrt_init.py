import subprocess
import base64

ps_code = """
try {
    $recognizer = [Windows.Media.SpeechRecognition.SpeechRecognizer]::new()
    Write-Host "Instantiated SpeechRecognizer: CurrentLanguage = $($recognizer.CurrentLanguage.LanguageTag)"
    $compileTask = $recognizer.CompileConstraintsAsync().AsTask()
    $compileTask.Wait()
    Write-Host "CompileConstraints status: $($compileTask.Status), Result: $($compileTask.Result.Status)"
    $recognizer.Dispose()
    Write-Host "SpeechRecognizer initialized and disposed successfully."
} catch {
    Write-Host "SpeechRecognizer error: $($_.Exception.ToString())"
}
"""

encoded = base64.b64encode(ps_code.encode("utf-16le")).decode("ascii")
res = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
                     capture_output=True, text=True)
print("STDOUT:")
print(res.stdout)
print("STDERR:")
print(res.stderr)
