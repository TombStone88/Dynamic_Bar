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
    }
}
