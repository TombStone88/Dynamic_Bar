using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Phase 8, Stage B: Curates eligible, verified interactions into a durable vault
    /// and exports deterministic, versioned, leakage-checked Qwen training/validation datasets.
    /// </summary>
    public sealed class TrainingDatasetCuratorService
    {
        private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };
        private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

        private readonly FeedbackLearningService _feedbackService;
        private readonly string _trainingRootDir;
        private readonly string _heldOutEvalPath;
        private readonly string _vaultFilePath;
        private readonly string _checkpointFilePath;
        private readonly object _lock = new();

        public TrainingDatasetCuratorService(
            FeedbackLearningService? feedbackService = null,
            string? trainingRootDir = null,
            string? heldOutEvalPath = null)
        {
            _feedbackService = feedbackService ?? FeedbackLearningService.Instance;
            _trainingRootDir = trainingRootDir ?? AppPaths.TrainingRootDirectory;
            _heldOutEvalPath = heldOutEvalPath ?? AppPaths.HeldOutEvalDatasetFilePath;
            _vaultFilePath = Path.Combine(_trainingRootDir, "curated_vault.jsonl");
            _checkpointFilePath = Path.Combine(_trainingRootDir, "processed_record_ids.json");
            EnsureDirectory(_trainingRootDir);
        }

        public DatasetCurationResult GenerateNextDatasetVersion(int? explicitVersion = null)
        {
            lock (_lock)
            {
                var vault = LoadVaultLocked();
                var processedIds = LoadProcessedIdsLocked();
                var rejectionReasons = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int newlyAccepted = 0;
                int newlyRejected = 0;

                // 1. Incrementally collect new eligible records from feedback history
                // (never deletes/mutates feedback_history.jsonl; survives 500-line rotations via vault).
                var recentRecords = _feedbackService.GetRecentRecords(1000);
                var existingHashes = new HashSet<string>(vault.Select(v => v.ContentHash), StringComparer.OrdinalIgnoreCase);

                foreach (var rec in recentRecords)
                {
                    if (string.IsNullOrWhiteSpace(rec.Id) || processedIds.Contains(rec.Id))
                    {
                        continue;
                    }

                    processedIds.Add(rec.Id);

                    if (!TryConvertToTrainingExample(rec, out var candidate, out string rejectionReason))
                    {
                        newlyRejected++;
                        IncrementReason(rejectionReasons, rejectionReason);
                        continue;
                    }

                    if (!existingHashes.Add(candidate!.ContentHash))
                    {
                        newlyRejected++;
                        IncrementReason(rejectionReasons, "duplicate_example");
                        continue;
                    }

                    vault.Add(candidate);
                    AppendVaultEntryLocked(candidate);
                    newlyAccepted++;
                }

                SaveProcessedIdsLocked(processedIds);

                // 2. Held-out leakage protection (fail safely if any curated example overlaps held_out_eval.json)
                var heldOutCases = EvaluationService.LoadHeldOutDataset(_heldOutEvalPath);
                if (HasHeldOutLeakage(vault, heldOutCases, out string? leakedInput))
                {
                    return new DatasetCurationResult
                    {
                        Success = false,
                        Message = $"Held-out evaluation leakage detected for input '{leakedInput}'. Dataset generation aborted safely."
                    };
                }

                if (vault.Count == 0)
                {
                    return new DatasetCurationResult
                    {
                        Success = false,
                        Message = "No eligible verified training examples available."
                    };
                }

                // 3. Deterministic train/val split (sorted by ContentHash)
                int version = explicitVersion ?? ResolveNextVersionNumberLocked();
                string versionDir = Path.Combine(_trainingRootDir, $"v{version}");
                EnsureDirectory(versionDir);

                var ordered = vault.OrderBy(e => e.ContentHash, StringComparer.Ordinal).ToList();
                var trainList = new List<TrainingExample>();
                var valList = new List<TrainingExample>();

                for (int i = 0; i < ordered.Count; i++)
                {
                    // Deterministic 80/20 split with guaranteed val sample when >= 5 examples
                    if (ordered.Count >= 5 && (i % 5 == 4))
                    {
                        valList.Add(ordered[i]);
                    }
                    else
                    {
                        trainList.Add(ordered[i]);
                    }
                }

                string trainPath = Path.Combine(versionDir, "train.jsonl");
                string valPath = Path.Combine(versionDir, "val.jsonl");
                string manifestPath = Path.Combine(versionDir, "manifest.json");

                WriteChatMlJsonl(trainPath, trainList);
                WriteChatMlJsonl(valPath, valList);

                var manifest = new DatasetManifest
                {
                    DatasetVersion = version,
                    CreatedUtc = DateTime.UtcNow,
                    TotalEligibleExamples = ordered.Count,
                    AcceptedCount = newlyAccepted,
                    RejectedCount = newlyRejected,
                    RejectionReasons = rejectionReasons,
                    TrainCount = trainList.Count,
                    ValidationCount = valList.Count,
                    TrainSha256 = ComputeFileSha256(trainPath),
                    ValidationSha256 = ComputeFileSha256(valPath),
                    SourceRecordIds = ordered.Select(e => e.SourceRecordId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList()
                };

                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, PrettyJsonOptions));

                return new DatasetCurationResult
                {
                    Success = true,
                    Message = $"Generated dataset v{version} ({trainList.Count} train, {valList.Count} val).",
                    DatasetVersion = version,
                    VersionDirectory = versionDir,
                    Manifest = manifest
                };
            }
        }

        public IReadOnlyList<TrainingExample> GetCuratedVaultSnapshot()
        {
            lock (_lock)
            {
                return LoadVaultLocked();
            }
        }

        public static bool TryConvertToTrainingExample(
            InteractionFeedbackRecord rec,
            out TrainingExample? example,
            out string rejectionReason)
        {
            example = null;
            rejectionReason = string.Empty;

            if (rec == null || string.IsNullOrWhiteSpace(rec.OriginalInstruction))
            {
                rejectionReason = "empty_instruction";
                return false;
            }

            if (rec.FailureKind == FailureCategory.EnvironmentOrAppFailure)
            {
                rejectionReason = "environment_or_app_failure";
                return false;
            }

            string targetTool;
            string targetArgs;
            bool isVerified;
            string sourceKind;

            if (rec.IsVerifiedCorrection &&
                !string.IsNullOrWhiteSpace(rec.ExpectedTool) &&
                !string.IsNullOrWhiteSpace(rec.ExpectedArguments))
            {
                targetTool = rec.ExpectedTool.Trim();
                targetArgs = rec.ExpectedArguments.Trim();
                isVerified = true;
                sourceKind = "verified_correction";
            }
            else if (rec.Succeeded &&
                     rec.FailureKind == FailureCategory.None &&
                     string.IsNullOrWhiteSpace(rec.UserCorrection) &&
                     !string.IsNullOrWhiteSpace(rec.SelectedTool))
            {
                targetTool = rec.SelectedTool.Trim();
                targetArgs = string.IsNullOrWhiteSpace(rec.SelectedArguments) ? "{}" : rec.SelectedArguments.Trim();
                isVerified = true;
                sourceKind = "successful_execution";
            }
            else
            {
                rejectionReason = "unverified_or_ambiguous_example";
                return false;
            }

            if (!WindowsToolRegistry.AllowedIntelligenceTools.Contains(targetTool))
            {
                rejectionReason = "disallowed_or_unknown_tool";
                return false;
            }

            string canonicalArgs;
            try
            {
                using var doc = JsonDocument.Parse(targetArgs);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    rejectionReason = "invalid_arguments_json";
                    return false;
                }
                canonicalArgs = JsonSerializer.Serialize(doc.RootElement);
            }
            catch
            {
                rejectionReason = "invalid_arguments_json";
                return false;
            }

            var privacy = TrainingPrivacyFilter.Evaluate(
                rec.OriginalInstruction,
                rec.ObservationContext,
                targetTool,
                canonicalArgs);

            if (!privacy.IsSafe)
            {
                rejectionReason = privacy.RejectionReason;
                return false;
            }

            string cleanInstruction = WhitespaceRegex.Replace(rec.OriginalInstruction.Trim(), " ");
            string promptHash = ComputeSha256Hex(NormalizeForHash(cleanInstruction));
            string contentHash = ComputeSha256Hex($"{NormalizeForHash(cleanInstruction)}|{NormalizeForHash(rec.ObservationContext ?? "")}|{targetTool.ToLowerInvariant()}|{canonicalArgs}");

            example = new TrainingExample
            {
                SourceRecordId = rec.Id,
                UserInstruction = cleanInstruction,
                ObservationContext = rec.ObservationContext,
                ExpectedTool = targetTool,
                ExpectedArguments = canonicalArgs,
                ExpectedAssistantResponse = rec.Succeeded ? rec.ExecutionResult : null,
                IsVerified = isVerified,
                SourceKind = sourceKind,
                CreatedUtc = rec.TimestampUtc == default ? DateTime.UtcNow : rec.TimestampUtc,
                PromptHash = promptHash,
                ContentHash = contentHash
            };
            return true;
        }

        private static bool HasHeldOutLeakage(
            IReadOnlyList<TrainingExample> examples,
            IReadOnlyList<EvalCase> heldOutCases,
            out string? leakedInput)
        {
            leakedInput = null;
            if (heldOutCases.Count == 0 || examples.Count == 0) return false;

            var heldOutPromptHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var heldOutContentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var hc in heldOutCases)
            {
                if (string.IsNullOrWhiteSpace(hc.UserInput)) continue;
                string normPrompt = NormalizeForHash(hc.UserInput);
                heldOutPromptHashes.Add(ComputeSha256Hex(normPrompt));

                if (!string.IsNullOrWhiteSpace(hc.ExpectedTool))
                {
                    heldOutContentKeys.Add($"{normPrompt}|{hc.ExpectedTool.Trim().ToLowerInvariant()}");
                }
            }

            foreach (var ex in examples)
            {
                if (heldOutPromptHashes.Contains(ex.PromptHash))
                {
                    leakedInput = ex.UserInstruction;
                    return true;
                }

                string exKey = $"{NormalizeForHash(ex.UserInstruction)}|{ex.ExpectedTool.ToLowerInvariant()}";
                if (heldOutContentKeys.Contains(exKey))
                {
                    leakedInput = ex.UserInstruction;
                    return true;
                }
            }

            return false;
        }

        private static void WriteChatMlJsonl(string path, IReadOnlyList<TrainingExample> examples)
        {
            using var sw = new StreamWriter(path, append: false, Encoding.UTF8);
            foreach (var ex in examples)
            {
                string userContent = string.IsNullOrWhiteSpace(ex.ObservationContext)
                    ? ex.UserInstruction
                    : $"{ex.UserInstruction}\n[Observation]\n{ex.ObservationContext}";

                using var argsDoc = JsonDocument.Parse(ex.ExpectedArguments);
                var row = new
                {
                    example_id = ex.ExampleId,
                    source_record_id = ex.SourceRecordId,
                    source_kind = ex.SourceKind,
                    content_hash = ex.ContentHash,
                    messages = new object[]
                    {
                        new { role = "user", content = userContent },
                        new
                        {
                            role = "assistant",
                            content = string.Empty,
                            tool_calls = new[]
                            {
                                new
                                {
                                    function = new
                                    {
                                        name = ex.ExpectedTool,
                                        arguments = argsDoc.RootElement.Clone()
                                    }
                                }
                            }
                        }
                    }
                };

                sw.WriteLine(JsonSerializer.Serialize(row));
            }
        }

        private List<TrainingExample> LoadVaultLocked()
        {
            var list = new List<TrainingExample>();
            if (!File.Exists(_vaultFilePath)) return list;
            foreach (var line in File.ReadLines(_vaultFilePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var ex = JsonSerializer.Deserialize<TrainingExample>(line);
                    if (ex != null) list.Add(ex);
                }
                catch { }
            }
            return list;
        }

        private void AppendVaultEntryLocked(TrainingExample example)
        {
            EnsureDirectory(_trainingRootDir);
            File.AppendAllText(_vaultFilePath, JsonSerializer.Serialize(example) + Environment.NewLine);
        }

        private HashSet<string> LoadProcessedIdsLocked()
        {
            if (!File.Exists(_checkpointFilePath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_checkpointFilePath));
                return ids != null
                    ? new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void SaveProcessedIdsLocked(HashSet<string> ids)
        {
            EnsureDirectory(_trainingRootDir);
            File.WriteAllText(_checkpointFilePath, JsonSerializer.Serialize(ids.ToList()));
        }

        private int ResolveNextVersionNumberLocked()
        {
            if (!Directory.Exists(_trainingRootDir)) return 1;
            int max = 0;
            foreach (var dir in Directory.GetDirectories(_trainingRootDir, "v*"))
            {
                string name = Path.GetFileName(dir);
                if (name.Length > 1 && int.TryParse(name[1..], out int v) && v > max)
                {
                    max = v;
                }
            }
            return max + 1;
        }

        private static string NormalizeForHash(string text)
            => WhitespaceRegex.Replace(text.Trim().ToLowerInvariant(), " ");

        private static string ComputeSha256Hex(string input)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string ComputeFileSha256(string path)
        {
            if (!File.Exists(path)) return string.Empty;
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        private static void IncrementReason(Dictionary<string, int> dict, string reason)
        {
            dict.TryGetValue(reason, out int count);
            dict[reason] = count + 1;
        }

        private static void EnsureDirectory(string dir)
        {
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }
}
