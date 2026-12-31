using System;
using System.IO;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Centralized application data, settings, and diagnostic log paths for LARA.
    /// Safely migrates legacy TombBar / DynamicIsland settings and logs on first run without deleting originals.
    /// </summary>
    public static class AppPaths
    {
        public const string AppFolderName = "LARA";

        public static string LocalAppDataRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);

        public static string SettingsFilePath => Path.Combine(LocalAppDataRoot, "settings.json");
        public static string LogsDirectory => Path.Combine(LocalAppDataRoot, "Logs");
        public static string LearningDirectory => Path.Combine(LocalAppDataRoot, "Learning");
        public static string UserProfileFilePath => Path.Combine(LearningDirectory, "user_profile.json");
        public static string MemoriesFilePath => Path.Combine(LearningDirectory, "memories.json");
        public static string FeedbackHistoryFilePath => Path.Combine(LearningDirectory, "feedback_history.jsonl");
        public static string EvalDatasetFilePath => Path.Combine(LearningDirectory, "eval_dataset.json");
        public static string HeldOutEvalDatasetFilePath => Path.Combine(LearningDirectory, "held_out_eval.json");
        public static string TrainingRootDirectory => Path.Combine(LearningDirectory, "Training");
        public static string ModelRegistryFilePath => Path.Combine(LearningDirectory, "model_registry.json");
        public static string AsrCorrectionsFilePath => Path.Combine(LearningDirectory, "asr_corrections.json");
        public static string SpeakerVoiceprintFilePath => Path.Combine(LocalAppDataRoot, "speaker_voiceprint.json");
        public static string EvaluationReportsDirectory => Path.Combine(LearningDirectory, "EvalReports");
        public static string GetTrainingVersionDirectory(int version) => Path.Combine(TrainingRootDirectory, $"v{version}");
        public static string BuddyLogFilePath => Path.Combine(LogsDirectory, "buddy.log");
        public static string BrainTraceLogPath => Path.Combine(LogsDirectory, "brain_trace.log");
        public static string DebugCsvLogPath => Path.Combine(LogsDirectory, "debug_log.csv");

        public static string LegacyRoamingSettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DynamicIsland",
            "settings.json");

        public static string LegacyRoamingBuddyLogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DynamicIsland",
            "Logs",
            "buddy.log");

        public static string LegacyTombBarTraceLogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TombBar",
            "brain_trace.log");

        /// <summary>
        /// Ensures the centralized directory exists and migrates legacy settings/logs if the target files do not yet exist.
        /// Never overwrites newer target files and never deletes legacy originals.
        /// </summary>
        public static void EnsureInitializedAndMigrate()
        {
            TryCreateDirectory(LocalAppDataRoot);
            TryCreateDirectory(LogsDirectory);
            TryCreateDirectory(LearningDirectory);

            MigrateFileIfTargetMissing(LegacyRoamingSettingsPath, SettingsFilePath);
            MigrateFileIfTargetMissing(LegacyRoamingBuddyLogPath, BuddyLogFilePath);
            MigrateFileIfTargetMissing(LegacyTombBarTraceLogPath, BrainTraceLogPath);

            try
            {
                string legacyCsv = Path.GetFullPath("debug_log.csv");
                MigrateFileIfTargetMissing(legacyCsv, DebugCsvLogPath);
            }
            catch { }
        }

        public static bool MigrateFileIfTargetMissing(string sourcePath, string destinationPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationPath))
                    return false;

                if (File.Exists(destinationPath) || !File.Exists(sourcePath))
                    return false;

                string? destDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    TryCreateDirectory(destDir);
                }

                File.Copy(sourcePath, destinationPath, overwrite: false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryCreateDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
            }
            catch { }
        }
    }
}
