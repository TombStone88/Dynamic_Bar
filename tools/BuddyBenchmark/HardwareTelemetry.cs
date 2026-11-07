using System;
using System.Diagnostics;

namespace BuddyBenchmark
{
    public static class HardwareTelemetry
    {
        public static double GetCurrentProcessRamMb()
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                return proc.WorkingSet64 / (1024.0 * 1024.0);
            }
            catch
            {
                return 0.0;
            }
        }

        public static (double usedVramMb, double totalVramMb, string gpuName) QueryNvidiaGpuVram()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi.exe",
                    Arguments = "--query-gpu=name,memory.used,memory.total --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return (0, 0, "Unknown");

                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1500);

                if (!string.IsNullOrWhiteSpace(output))
                {
                    var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0)
                    {
                        var parts = lines[0].Split(',');
                        if (parts.Length >= 3)
                        {
                            string gpuName = parts[0].Trim();
                            double.TryParse(parts[1].Trim(), out double used);
                            double.TryParse(parts[2].Trim(), out double total);
                            return (used, total, gpuName);
                        }
                    }
                }
            }
            catch { }
            return (0, 0, "N/A");
        }
    }
}
