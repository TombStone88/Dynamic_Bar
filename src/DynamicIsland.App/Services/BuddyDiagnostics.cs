using System;
using System.Diagnostics;
using System.IO;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Thread-safe diagnostic logging service for Buddy.
    /// Writes timestamped diagnostic traces to debug output and a local log file:
    /// %APPDATA%\DynamicIsland\Logs\buddy.log
    /// Never logs raw audio or sensitive recording data.
    /// </summary>
    public static class BuddyDiagnostics
    {
        private static readonly object _fileLock = new();
        private static readonly string _logDir;
        private static readonly string _logFilePath;

        static BuddyDiagnostics()
        {
            AppPaths.EnsureInitializedAndMigrate();
            _logDir = AppPaths.LogsDirectory;
            _logFilePath = AppPaths.BuddyLogFilePath;
        }

        public static string LogFilePath => _logFilePath;

        public static void Log(string component, string message)
        {
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string line = $"[{timestamp}] [{component}] {message}";

            Debug.WriteLine(line);

            lock (_fileLock)
            {
                try
                {
                    File.AppendAllText(_logFilePath, line + Environment.NewLine);
                }
                catch { }
            }
        }

        private static readonly object _csvLock = new();
        private static readonly object _traceLock = new();

        public static string BrainTraceLogPath => AppPaths.BrainTraceLogPath;

        public static void LogBrainTrace(string component, string message, string? logPathOverride = null)
        {
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string line = $"[{timestamp}] [{component}] {message}";

            Debug.WriteLine(line);

            lock (_traceLock)
            {
                try
                {
                    string targetPath = string.IsNullOrWhiteSpace(logPathOverride) ? BrainTraceLogPath : logPathOverride;
                    string? dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.AppendAllText(targetPath, line + Environment.NewLine);
                }
                catch
                {
                    // Non-fatal: logging can never break a request
                }
            }
        }

        public static void LogDebugCsv(string rawText, string normalizedText, string action, string appHeard, string appMatched, double? matchScore)
        {
            try
            {
                string csvPath = AppPaths.DebugCsvLogPath;
                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string scoreStr = matchScore.HasValue ? matchScore.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "none";

                lock (_csvLock)
                {
                    try
                    {
                        bool exists = File.Exists(csvPath);
                        using var sw = new StreamWriter(csvPath, append: true, System.Text.Encoding.UTF8);
                        if (!exists)
                        {
                            sw.WriteLine("timestamp,raw_text,confidence,normalized_text,action,app_heard,app_matched,match_score");
                        }
                        sw.WriteLine($"{timestamp},\"{rawText.Replace("\"", "\"\"")}\",1.0,\"{normalizedText.Replace("\"", "\"\"")}\",\"{action.Replace("\"", "\"\"")}\",\"{appHeard.Replace("\"", "\"\"")}\",\"{appMatched.Replace("\"", "\"\"")}\",{scoreStr}");
                    }
                    catch
                    {
                        // Non-fatal: ignore write failures if file is open in another program
                    }
                }
            }
            catch
            {
                // Non-fatal: logging can never break a request
            }
        }
    }
}
