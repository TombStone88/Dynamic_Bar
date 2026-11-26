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
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            _logDir = Path.Combine(appData, "DynamicIsland", "Logs");
            _logFilePath = Path.Combine(_logDir, "buddy.log");

            try
            {
                if (!Directory.Exists(_logDir))
                {
                    Directory.CreateDirectory(_logDir);
                }
            }
            catch { }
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

        public static void LogDebugCsv(string rawText, string normalizedText, string action, string appHeard, string appMatched, double? matchScore)
        {
            try
            {
                string csvPath = Path.GetFullPath("debug_log.csv");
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
