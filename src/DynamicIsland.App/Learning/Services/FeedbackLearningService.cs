using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Records structured task execution outcomes, distinguishes environment failures from
    /// LLM reasoning errors, and learns from explicit user corrections into LongTermMemoryService.
    /// </summary>
    public sealed class FeedbackLearningService
    {
        private static readonly Lazy<FeedbackLearningService> _lazy = new(() =>
            new FeedbackLearningService(AppPaths.FeedbackHistoryFilePath, LongTermMemoryService.Instance));
        public static FeedbackLearningService Instance => _lazy.Value;

        private const int MaxStoredLines = 500;

        private static readonly Regex OpenAppCorrectionRegex = new(
            @"^(?:no,?\s+|wrong,?\s+|actually,?\s+)?i\s+(?:asked|told|wanted)\s+you\s+to\s+open\s+(?<app>[a-zA-Z0-9][a-zA-Z0-9\s\.\-]{1,40}?)(?:,\s*not\s+.+|\s+not\s+.+)?[\.\!\?]?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly string _feedbackFilePath;
        private readonly LongTermMemoryService _memoryService;
        private readonly object _lock = new();
        private InteractionFeedbackRecord? _lastRecord;

        public FeedbackLearningService(string feedbackFilePath, LongTermMemoryService memoryService)
        {
            _feedbackFilePath = feedbackFilePath;
            _memoryService = memoryService;
            EnsureDirectory();
        }

        private static readonly Regex LegacyCorrectionRegex = new(
            @"^(?:no,?\s+|wrong,?\s+|actually,?\s+)?(?:i\s+(?:asked|told|wanted)\s+you\s+to\s+|not\s+.+?,?\s+(?:i\s+meant|open|use|do|search)\s+|use\s+|open\s+.+?\s+not\s+)(?<expected>.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public InteractionFeedbackRecord RecordInteraction(
            string originalInstruction,
            string interpretedIntent,
            string selectedTool,
            string selectedArguments,
            string executionResult,
            bool succeeded,
            FailureCategory? explicitFailureCategory = null,
            string? observationContext = null,
            string? observationSourceTool = null)
        {
            var failureKind = succeeded
                ? FailureCategory.None
                : explicitFailureCategory ?? ClassifyFailure(selectedTool, executionResult);

            string? sanitizedObs = SanitizeObservationContext(observationContext, observationSourceTool);

            var record = new InteractionFeedbackRecord
            {
                OriginalInstruction = LearningSafetyGuard.RedactSensitiveData(originalInstruction?.Trim() ?? string.Empty),
                InterpretedIntent = LearningSafetyGuard.RedactSensitiveData(interpretedIntent?.Trim() ?? string.Empty),
                SelectedTool = selectedTool?.Trim() ?? string.Empty,
                SelectedArguments = string.IsNullOrWhiteSpace(selectedArguments)
                    ? "{}"
                    : LearningSafetyGuard.RedactSensitiveData(selectedArguments.Trim()),
                ExecutionResult = LearningSafetyGuard.RedactSensitiveData(executionResult?.Trim() ?? string.Empty),
                Succeeded = succeeded,
                FailureKind = failureKind,
                ObservationContext = sanitizedObs
            };

            lock (_lock)
            {
                _lastRecord = record;
                AppendRecordLocked(record);
            }

            return record;
        }

        /// <summary>
        /// Checks if the user utterance is an explicit correction of the immediately preceding action.
        /// Populates ExpectedTool/ExpectedArguments and IsVerifiedCorrection only when unambiguous.
        /// </summary>
        public bool TryDetectAndRecordCorrection(string userSpeech, out InteractionFeedbackRecord? updatedRecord)
        {
            updatedRecord = null;
            if (string.IsNullOrWhiteSpace(userSpeech)) return false;

            string clean = userSpeech.Trim();
            bool looksLikeCorrection =
                (clean.Contains("not ", StringComparison.OrdinalIgnoreCase) &&
                 (clean.StartsWith("i asked", StringComparison.OrdinalIgnoreCase) ||
                  clean.StartsWith("i told", StringComparison.OrdinalIgnoreCase) ||
                  clean.StartsWith("i meant", StringComparison.OrdinalIgnoreCase) ||
                  clean.StartsWith("no,", StringComparison.OrdinalIgnoreCase) ||
                  clean.StartsWith("no ", StringComparison.OrdinalIgnoreCase) ||
                  clean.StartsWith("wrong", StringComparison.OrdinalIgnoreCase))) ||
                clean.StartsWith("wrong,", StringComparison.OrdinalIgnoreCase) ||
                clean.StartsWith("no, that's not", StringComparison.OrdinalIgnoreCase) ||
                clean.StartsWith("no that's not", StringComparison.OrdinalIgnoreCase);

            if (!looksLikeCorrection)
            {
                var m = LegacyCorrectionRegex.Match(clean);
                if (!m.Success) return false;
            }

            lock (_lock)
            {
                if (_lastRecord == null) return false;

                _lastRecord.UserCorrection = LearningSafetyGuard.RedactSensitiveData(clean);
                _lastRecord.ExpectedBehavior = _lastRecord.UserCorrection;
                if (_lastRecord.FailureKind == FailureCategory.None ||
                    _lastRecord.FailureKind == FailureCategory.ExecutionFailure)
                {
                    _lastRecord.FailureKind = FailureCategory.ToolSelectionError;
                }

                // Only infer structured ExpectedTool/ExpectedArguments when completely unambiguous.
                var openMatch = OpenAppCorrectionRegex.Match(clean);
                if (openMatch.Success &&
                    string.Equals(_lastRecord.SelectedTool, "open_application", StringComparison.OrdinalIgnoreCase))
                {
                    string correctedApp = openMatch.Groups["app"].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(correctedApp) &&
                        !correctedApp.Contains("this", StringComparison.OrdinalIgnoreCase) &&
                        !correctedApp.Contains("that", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastRecord.ExpectedTool = "open_application";
                        _lastRecord.ExpectedArguments = JsonSerializer.Serialize(new { app_name = correctedApp });
                        _lastRecord.IsVerifiedCorrection = true;
                    }
                }

                ReplaceLastOrAppendRecordLocked(_lastRecord);
                PromoteCorrectionToMemory(_lastRecord);
                updatedRecord = _lastRecord;
                return true;
            }
        }

        public InteractionFeedbackRecord RecordExplicitCorrection(
            string originalInstruction,
            string selectedTool,
            string selectedArguments,
            string executionResult,
            string userCorrection,
            string expectedBehavior,
            FailureCategory failureKind = FailureCategory.ToolSelectionError,
            string? expectedTool = null,
            string? expectedArguments = null,
            bool? isVerified = null,
            string? observationContext = null,
            string? observationSourceTool = null)
        {
            string? cleanExpectedTool = string.IsNullOrWhiteSpace(expectedTool) ? null : expectedTool.Trim();
            string? cleanExpectedArgs = string.IsNullOrWhiteSpace(expectedArguments)
                ? null
                : LearningSafetyGuard.RedactSensitiveData(expectedArguments.Trim());
            bool verified = isVerified ?? (!string.IsNullOrWhiteSpace(cleanExpectedTool) && !string.IsNullOrWhiteSpace(cleanExpectedArgs));

            var record = new InteractionFeedbackRecord
            {
                OriginalInstruction = LearningSafetyGuard.RedactSensitiveData(originalInstruction.Trim()),
                InterpretedIntent = LearningSafetyGuard.RedactSensitiveData(originalInstruction.Trim()),
                SelectedTool = selectedTool.Trim(),
                SelectedArguments = LearningSafetyGuard.RedactSensitiveData(selectedArguments),
                ExecutionResult = LearningSafetyGuard.RedactSensitiveData(executionResult),
                Succeeded = false,
                FailureKind = failureKind,
                UserCorrection = LearningSafetyGuard.RedactSensitiveData(userCorrection.Trim()),
                ExpectedBehavior = LearningSafetyGuard.RedactSensitiveData(expectedBehavior.Trim()),
                ExpectedTool = cleanExpectedTool,
                ExpectedArguments = cleanExpectedArgs,
                IsVerifiedCorrection = verified,
                ObservationContext = SanitizeObservationContext(observationContext, observationSourceTool)
            };

            lock (_lock)
            {
                _lastRecord = record;
                AppendRecordLocked(record);
                PromoteCorrectionToMemory(record);
            }

            return record;
        }

        /// <summary>
        /// Sanitizes and bounds tool observation context for feedback storage:
        /// excludes screenshots, raw clipboard contents, and credentials, and caps length.
        /// </summary>
        public static string? SanitizeObservationContext(string? rawObservation, string? sourceTool = null, int maxChars = 600)
        {
            if (string.IsNullOrWhiteSpace(rawObservation)) return null;
            if (string.Equals(sourceTool, "capture_screen", StringComparison.OrdinalIgnoreCase)) return null;
            if (rawObservation.Contains("data:image/", StringComparison.OrdinalIgnoreCase)) return null;

            string working = rawObservation.Trim();

            if (string.Equals(sourceTool, "get_active_context", StringComparison.OrdinalIgnoreCase) &&
                working.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(working);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var filtered = new Dictionary<string, object?>();
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, "clipboardPreview", StringComparison.OrdinalIgnoreCase))
                                continue;
                            filtered[prop.Name] = prop.Value.Clone();
                        }
                        working = JsonSerializer.Serialize(filtered);
                    }
                }
                catch { }
            }

            working = LearningSafetyGuard.RedactSensitiveData(working);
            if (working.Length > maxChars)
            {
                working = working[..maxChars] + "...";
            }

            return string.IsNullOrWhiteSpace(working) ? null : working;
        }

        public IReadOnlyList<InteractionFeedbackRecord> GetRecentRecords(int maxCount = 50)
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_feedbackFilePath)) return Array.Empty<InteractionFeedbackRecord>();
                    var lines = File.ReadAllLines(_feedbackFilePath);
                    var list = new List<InteractionFeedbackRecord>();
                    foreach (var line in lines.Reverse())
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var rec = JsonSerializer.Deserialize<InteractionFeedbackRecord>(line);
                            if (rec != null)
                            {
                                list.Add(rec);
                                if (list.Count >= maxCount) break;
                            }
                        }
                        catch { }
                    }
                    list.Reverse();
                    return list;
                }
                catch
                {
                    return Array.Empty<InteractionFeedbackRecord>();
                }
            }
        }

        private static readonly HashSet<string> SafeFamiliarTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "open_application", "open_installed_app", "open_url", "open_folder",
            "control_media", "scroll_screen", "get_system_info", "manage_timer", "type_text"
        };

        /// <summary>
        /// Finds a past successful single-step command with high similarity (>= 0.90) to the spoken request
        /// without relying on hardcoded phrase lists. Returns false when unsure or if a newer correction exists.
        /// </summary>
        public bool TryFindFamiliarSuccessfulCommand(
            string userSpeech,
            out string toolName,
            out string argsJson,
            out double similarity)
        {
            toolName = string.Empty;
            argsJson = "{}";
            similarity = 0.0;

            string normInput = NormalizeForFamiliarMatch(userSpeech);
            if (string.IsNullOrWhiteSpace(normInput) || normInput.Length < 3)
                return false;

            var inputTokens = normInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (inputTokens.Length == 0 || inputTokens.Length > 8)
                return false;

            var records = GetRecentRecords(300);
            if (records.Count == 0) return false;

            InteractionFeedbackRecord? bestMatch = null;
            double bestScore = 0.0;
            bool ambiguousConflict = false;

            foreach (var rec in records)
            {
                if (string.IsNullOrWhiteSpace(rec.OriginalInstruction) ||
                    string.IsNullOrWhiteSpace(rec.SelectedTool))
                {
                    continue;
                }

                string normRec = NormalizeForFamiliarMatch(rec.OriginalInstruction);
                if (string.IsNullOrWhiteSpace(normRec)) continue;

                var recTokens = normRec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                double sim = ComputeStrictCommandSimilarity(normInput, inputTokens, normRec, recTokens);
                if (sim < 0.90) continue;

                // If a newer record for this same phrasing failed or was corrected, do NOT fast-path it
                if (!rec.Succeeded || !string.IsNullOrWhiteSpace(rec.UserCorrection) || rec.FailureKind != FailureCategory.None)
                {
                    if (bestMatch != null && rec.TimestampUtc >= bestMatch.TimestampUtc)
                    {
                        bestMatch = null;
                        bestScore = 0.0;
                    }
                    continue;
                }

                if (!SafeFamiliarTools.Contains(rec.SelectedTool))
                    continue;

                if (bestMatch != null &&
                    (!string.Equals(bestMatch.SelectedTool, rec.SelectedTool, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(bestMatch.SelectedArguments, rec.SelectedArguments, StringComparison.OrdinalIgnoreCase)) &&
                    Math.Abs(sim - bestScore) < 0.05)
                {
                    ambiguousConflict = true;
                }
                else
                {
                    ambiguousConflict = false;
                }

                if (sim > bestScore || (Math.Abs(sim - bestScore) < 0.001 && bestMatch != null && rec.TimestampUtc > bestMatch.TimestampUtc))
                {
                    bestScore = sim;
                    bestMatch = rec;
                }
            }

            if (bestMatch == null || ambiguousConflict || bestScore < 0.90)
                return false;

            toolName = bestMatch.SelectedTool;
            argsJson = string.IsNullOrWhiteSpace(bestMatch.SelectedArguments) ? "{}" : bestMatch.SelectedArguments;
            similarity = bestScore;
            return true;
        }

        private static string NormalizeForFamiliarMatch(string text)
        {
            string s = (text ?? string.Empty).Trim().ToLowerInvariant();
            s = Regex.Replace(s, @"[,\.\?!]+", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            s = Regex.Replace(s, @"^(?:can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy)\s+", "");
            s = Regex.Replace(s, @"\s+(?:please|for me|now|right now)$", "");
            return s.Trim();
        }

        private static double ComputeStrictCommandSimilarity(string s1, string[] t1, string s2, string[] t2)
        {
            if (string.Equals(s1, s2, StringComparison.Ordinal)) return 1.0;
            if (t1.Length != t2.Length) return 0.0;

            int exactTokens = 0;
            for (int i = 0; i < t1.Length; i++)
            {
                if (string.Equals(t1[i], t2[i], StringComparison.Ordinal))
                    exactTokens++;
                else if (InstalledAppFinderService.CalculateSimilarity(t1[i], t2[i]) < 0.85)
                    return 0.0; // Never conflate different targets like "chrome" vs "edge"
            }

            double tokenRatio = (double)exactTokens / t1.Length;
            double charSim = InstalledAppFinderService.CalculateSimilarity(s1, s2);
            return Math.Min(charSim, 0.5 + 0.5 * tokenRatio);
        }

        public static FailureCategory ClassifyFailure(string selectedTool, string executionResult)
        {
            string res = (executionResult ?? string.Empty).ToLowerInvariant();

            if (res.Contains("could not locate") ||
                res.Contains("isn't open") ||
                res.Contains("not installed") ||
                res.Contains("timed out") ||
                res.Contains("not reachable") ||
                res.Contains("running as administrator"))
            {
                return FailureCategory.EnvironmentOrAppFailure;
            }

            if (res.Contains("invalid argument") ||
                res.Contains("expected string") ||
                res.Contains("expected boolean") ||
                res.Contains("expected number") ||
                res.Contains("please specify") ||
                res.Contains("missing or invalid"))
            {
                return FailureCategory.IncorrectArguments;
            }

            if (res.Contains("unknown tool") || res.Contains("not allowed"))
            {
                return FailureCategory.ToolSelectionError;
            }

            return FailureCategory.ExecutionFailure;
        }

        private void PromoteCorrectionToMemory(InteractionFeedbackRecord rec)
        {
            if (string.IsNullOrWhiteSpace(rec.UserCorrection) && string.IsNullOrWhiteSpace(rec.ExpectedBehavior))
                return;

            string expected = !string.IsNullOrWhiteSpace(rec.ExpectedBehavior)
                ? rec.ExpectedBehavior!
                : rec.UserCorrection!;

            var interp = InterpretFreeTextCorrection(
                rec.OriginalInstruction,
                rec.SelectedTool,
                rec.SelectedArguments,
                expected);

            string content = !string.IsNullOrWhiteSpace(interp.MemoryContent)
                ? interp.MemoryContent
                : $"Correction for '{rec.OriginalInstruction}': user meant '{expected}'.";

            var keywords = ExtractKeywords(rec.OriginalInstruction + " " + expected);
            string key = $"corr_{string.Join("_", keywords.Take(3))}";

            _memoryService.UpsertMemory(
                MemoryCategory.PreviousCorrection,
                content,
                keywords,
                key: key,
                confidence: rec.IsVerifiedCorrection ? 0.90 : 0.65,
                isVerified: rec.IsVerifiedCorrection);
        }

        public enum CorrectionInterpretationKind
        {
            Clarification,
            CorrectedText,
            CorrectedIntent
        }

        public sealed record CorrectionInterpretation(
            CorrectionInterpretationKind Kind,
            string? ExpectedTool,
            string? ExpectedArguments,
            bool IsVerified,
            string MemoryContent);

        /// <summary>
        /// Interprets free-text UI corrections into CorrectedText, CorrectedIntent, or Clarification.
        /// Populates ExpectedTool/ExpectedArguments and IsVerified=true ONLY when unambiguous.
        /// </summary>
        public static CorrectionInterpretation InterpretFreeTextCorrection(
            string originalInstruction,
            string selectedTool,
            string selectedArgs,
            string userCorrection)
        {
            string orig = (originalInstruction ?? string.Empty).Trim();
            string corr = (userCorrection ?? string.Empty).Trim();
            string lower = corr.ToLowerInvariant().TrimEnd('.', '!', '?');

            // 1. Ambiguous clarification phrases -> never guess tool/args, never mark verified
            if (string.IsNullOrWhiteSpace(lower) ||
                lower is "no" or "wrong" or "nope" or "cancel" or "fix it" or "try again" ||
                lower.Contains("not what i meant", StringComparison.OrdinalIgnoreCase) ||
                lower.StartsWith("no,", StringComparison.OrdinalIgnoreCase) ||
                lower.StartsWith("wrong,", StringComparison.OrdinalIgnoreCase))
            {
                return new CorrectionInterpretation(
                    CorrectionInterpretationKind.Clarification,
                    null,
                    null,
                    false,
                    $"User clarified that '{orig}' did not match intent: '{corr}'.");
            }

            bool isTextContext = string.Equals(selectedTool, "type_text", StringComparison.OrdinalIgnoreCase) ||
                                 orig.StartsWith("type ", StringComparison.OrdinalIgnoreCase) ||
                                 orig.StartsWith("write ", StringComparison.OrdinalIgnoreCase) ||
                                 orig.StartsWith("can you type ", StringComparison.OrdinalIgnoreCase);

            // 2. Unambiguous single-step intent: "open/launch/start <app>" (without compound chaining)
            var openMatch = Regex.Match(lower, @"^(?:open|launch|start)\s+(?<app>[a-z0-9][a-z0-9\s\.\-]{1,40})$", RegexOptions.IgnoreCase);
            if (openMatch.Success &&
                !lower.Contains(" and ", StringComparison.Ordinal) &&
                !lower.Contains(" then ", StringComparison.Ordinal))
            {
                string appName = openMatch.Groups["app"].Value.Trim();
                if (appName is not ("this" or "that" or "it" or "this app" or "this application"))
                {
                    return new CorrectionInterpretation(
                        CorrectionInterpretationKind.CorrectedIntent,
                        "open_application",
                        JsonSerializer.Serialize(new { app_name = appName }),
                        true,
                        $"When user says '{orig}', open '{appName}' (open_application).");
                }
            }

            // 3. Unambiguous scroll intent
            if (lower is "scroll down" or "scroll up")
            {
                string dir = lower.EndsWith("up", StringComparison.Ordinal) ? "up" : "down";
                return new CorrectionInterpretation(
                    CorrectionInterpretationKind.CorrectedIntent,
                    "scroll_screen",
                    JsonSerializer.Serialize(new { direction = dir }),
                    true,
                    $"When user says '{orig}', scroll {dir} (scroll_screen).");
            }

            // 4. Explicit "type <text>" correction
            var typeMatch = Regex.Match(corr, @"^type\s+(?<txt>.+)$", RegexOptions.IgnoreCase);
            if (typeMatch.Success && !lower.Contains(" and ", StringComparison.Ordinal))
            {
                string txt = typeMatch.Groups["txt"].Value.Trim();
                return new CorrectionInterpretation(
                    CorrectionInterpretationKind.CorrectedText,
                    "type_text",
                    JsonSerializer.Serialize(new { text = txt }),
                    true,
                    $"Text correction for '{orig}': type '{txt}'.");
            }

            // 5. Text / ASR word replacement in a typing context (e.g. "nirav" for "type my name is niro")
            if (isTextContext)
            {
                return new CorrectionInterpretation(
                    CorrectionInterpretationKind.CorrectedText,
                    null,
                    null,
                    false,
                    $"ASR/text correction for '{orig}': user meant '{corr}'.");
            }

            // 6. General or multi-step corrected intent (e.g. "open notepad and type hello") -> unverified, no guessed tool
            return new CorrectionInterpretation(
                CorrectionInterpretationKind.CorrectedIntent,
                null,
                null,
                false,
                $"Intent correction for '{orig}': user meant '{corr}'.");
        }

        private static List<string> ExtractKeywords(string text)
        {
            return Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+")
                .Where(t => t.Length >= 3 && t is not ("the" or "and" or "you" or "not" or "for" or "asked" or "open" or "this"))
                .Distinct()
                .Take(8)
                .ToList();
        }

        private void EnsureDirectory()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_feedbackFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch { }
        }

        private void ReplaceLastOrAppendRecordLocked(InteractionFeedbackRecord record)
        {
            try
            {
                EnsureDirectory();
                string json = JsonSerializer.Serialize(record);
                if (File.Exists(_feedbackFilePath))
                {
                    var lines = File.ReadAllLines(_feedbackFilePath).ToList();
                    if (lines.Count > 0 && lines[^1].Contains($"\"{record.Id}\"", StringComparison.Ordinal))
                    {
                        lines[^1] = json;
                        File.WriteAllLines(_feedbackFilePath, lines);
                        return;
                    }
                }
                AppendRecordLocked(record);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FeedbackLearningService", $"Failed to update feedback record: {ex.Message}");
            }
        }

        private void AppendRecordLocked(InteractionFeedbackRecord record)
        {
            try
            {
                EnsureDirectory();
                string json = JsonSerializer.Serialize(record);
                File.AppendAllText(_feedbackFilePath, json + Environment.NewLine);

                var lines = File.ReadAllLines(_feedbackFilePath);
                if (lines.Length > MaxStoredLines)
                {
                    File.WriteAllLines(_feedbackFilePath, lines.Skip(lines.Length - MaxStoredLines));
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FeedbackLearningService", $"Failed to append feedback record: {ex.Message}");
            }
        }

        public static FeedbackSubmissionResult SubmitCorrection(
            FeedbackSubmissionRequest request,
            FeedbackLearningService? feedbackService = null,
            AsrCorrectionService? asrCorrectionService = null)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.OriginalInstruction) ||
                string.IsNullOrWhiteSpace(request.UserCorrection))
            {
                return new FeedbackSubmissionResult(false, null, false, "Correction cannot be empty.");
            }

            var svc = feedbackService ?? Instance;
            var asrSvc = asrCorrectionService ?? AsrCorrectionService.Instance;
            string tool = string.IsNullOrWhiteSpace(request.SelectedTool) ? "unknown" : request.SelectedTool;
            string args = string.IsNullOrWhiteSpace(request.SelectedArguments) ? "{}" : request.SelectedArguments;
            var interp = InterpretFreeTextCorrection(
                request.OriginalInstruction,
                tool,
                args,
                request.UserCorrection.Trim());

            if (interp.Kind == CorrectionInterpretationKind.CorrectedText ||
                interp.Kind == CorrectionInterpretationKind.CorrectedIntent)
            {
                asrSvc.TryRegisterFromUiCorrection(request.OriginalInstruction, request.UserCorrection.Trim(), out _);
            }

            var failureKind = interp.Kind == CorrectionInterpretationKind.CorrectedText
                ? FailureCategory.IntentInterpretationError
                : (interp.IsVerified ? FailureCategory.ToolSelectionError : FailureCategory.IntentInterpretationError);

            var record = svc.RecordExplicitCorrection(
                originalInstruction: request.OriginalInstruction,
                selectedTool: tool,
                selectedArguments: args,
                executionResult: string.IsNullOrWhiteSpace(request.ExecutionResult) ? request.InterpretedSummary : request.ExecutionResult,
                userCorrection: request.UserCorrection.Trim(),
                expectedBehavior: request.UserCorrection.Trim(),
                failureKind: failureKind,
                expectedTool: interp.ExpectedTool,
                expectedArguments: interp.ExpectedArguments,
                isVerified: interp.IsVerified);

            bool datasetEligible = TrainingDatasetCuratorService.TryConvertToTrainingExample(record, out _, out _);
            return new FeedbackSubmissionResult(true, record, datasetEligible, "✓ Correction saved");
        }
    }

    public sealed record FeedbackSubmissionRequest(
        string OriginalInstruction,
        string InterpretedSummary,
        string SelectedTool,
        string SelectedArguments,
        string ExecutionResult,
        bool Succeeded,
        string UserCorrection
    );

    public sealed record FeedbackSubmissionResult(
        bool Submitted,
        InteractionFeedbackRecord? Record,
        bool EligibleForTrainingDataset,
        string StatusMessage
    );
}
