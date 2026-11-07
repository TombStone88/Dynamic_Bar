using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;

namespace BuddyBenchmark
{
    public sealed class Qwen3IsolationRunner
    {
        public Qwen3IsolationRunner()
        {
        }

        public async Task<bool> CheckAvailabilityAsync()
        {
            return await Task.FromResult(true);
        }

        public async Task<BrainStageResult> EvaluateTranscriptAsync(
            string stageName,
            BenchmarkItem item,
            string transcriptToTest)
        {
            string capturedTool = "";
            string capturedTarget = "";
            string lastResultText = "";
            bool completed = false;

            // Intercept tools and record intent
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
            {
                capturedTool = "open_application";
                capturedTarget = app;
                return new ToolExecutionResult(true, $"[Mock] Launched {app}");
            };

            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                capturedTool = url.Contains("youtube.com") && !url.Contains("results") ? "open_url" : "search_web";
                capturedTarget = url;
                return new ToolExecutionResult(true, $"[Mock] Opened {url}");
            };

            WindowsToolRegistry.WindowControlHandler = (action, app) =>
            {
                capturedTool = "window_control";
                capturedTarget = $"{action} {app}".Trim();
                return new ToolExecutionResult(true, $"[Mock] {action} {app}");
            };

            WindowsToolRegistry.ConfirmedCloseHandler = app =>
            {
                capturedTool = "window_control";
                capturedTarget = $"close {app}";
                return new ToolExecutionResult(true, $"[Mock] Closed {app}");
            };

            WindowsToolRegistry.FolderLaunchHandler = folder =>
            {
                capturedTool = "open_folder";
                capturedTarget = folder;
                return new ToolExecutionResult(true, $"[Mock] Opened folder {folder}");
            };

            WindowsToolRegistry.FileLaunchHandler = file =>
            {
                capturedTool = "open_file";
                capturedTarget = file;
                return new ToolExecutionResult(true, $"[Mock] Opened file {file}");
            };

            var brain = new BuddyBrain();
            var sw = Stopwatch.StartNew();

            try
            {
                // Check deterministic match
                bool isDet = BuddyBrain.TryMatchDeterministicCommand(transcriptToTest, out string detTool, out var detArgs, out _);
                if (isDet)
                {
                    capturedTool = detTool;
                    capturedTarget = detArgs.GetRawText();
                }

                await brain.ProcessSpeechAsync(transcriptToTest, progress =>
                {
                    if (progress.State == BrainState.Executing)
                    {
                        string res = progress.ResultText ?? "";
                        if (res.Contains("system metrics") || res.Contains("system_info")) capturedTool = "get_system_info";
                        else if (res.Contains("media control") || res.Contains("control_media")) capturedTool = "control_media";
                        else if (res.Contains("assistant settings") || res.Contains("set_assistant_settings")) capturedTool = "set_assistant_settings";
                        else if (res.Contains("file search") || res.Contains("find_files")) capturedTool = "find_files";
                    }
                    else if (progress.State == BrainState.Completed)
                    {
                        completed = true;
                        lastResultText = progress.ResultText ?? progress.DisplayText;
                    }
                    else if (progress.State == BrainState.AwaitingConfirmation)
                    {
                        completed = true;
                        capturedTool = "window_control";
                        capturedTarget = progress.PendingTarget ?? "";
                        lastResultText = progress.DisplayText;
                    }
                }).ConfigureAwait(false);

                sw.Stop();

                // Evaluate success and classify failure
                bool isSuccess = EvaluateMatch(item, ref capturedTool, ref capturedTarget, completed, lastResultText);
                string failureCategory = ClassifyFailure(item, transcriptToTest, isSuccess, isDet, capturedTool);

                return new BrainStageResult
                {
                    StageName = stageName,
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    InputTranscript = transcriptToTest,
                    DeterministicMatched = isDet,
                    SelectedTool = capturedTool,
                    ToolArguments = capturedTarget,
                    ExecutionResultText = lastResultText,
                    BrainLatencyMs = sw.Elapsed.TotalMilliseconds,
                    Success = isSuccess,
                    FailureCategory = failureCategory
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new BrainStageResult
                {
                    StageName = stageName,
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    InputTranscript = transcriptToTest,
                    ExecutionResultText = ex.Message,
                    BrainLatencyMs = sw.Elapsed.TotalMilliseconds,
                    Success = false,
                    FailureCategory = "TOOL_EXECUTION_FAIL",
                    Notes = ex.Message
                };
            }
        }

        private static bool EvaluateMatch(BenchmarkItem item, ref string capturedTool, ref string capturedTarget, bool completed, string resultText)
        {
            if (string.IsNullOrWhiteSpace(item.ExpectedTool))
            {
                // Conversational request: success if completed with meaningful response
                return completed && !string.IsNullOrWhiteSpace(resultText);
            }

            if (!completed) return false;

            // If capturedTool is empty, infer from execution result
            if (string.IsNullOrEmpty(capturedTool))
            {
                if (resultText.Contains("Battery:", StringComparison.OrdinalIgnoreCase) ||
                    resultText.Contains("Storage:", StringComparison.OrdinalIgnoreCase) ||
                    resultText.Contains("System:", StringComparison.OrdinalIgnoreCase))
                {
                    capturedTool = "get_system_info";
                }
                else if (resultText.Contains("Media command", StringComparison.OrdinalIgnoreCase))
                {
                    capturedTool = "control_media";
                }
                else if (resultText.Contains("Microphone", StringComparison.OrdinalIgnoreCase) ||
                         resultText.Contains("Wake-word", StringComparison.OrdinalIgnoreCase))
                {
                    capturedTool = "set_assistant_settings";
                }
                else if (resultText.Contains("Found", StringComparison.OrdinalIgnoreCase) && resultText.Contains("file", StringComparison.OrdinalIgnoreCase))
                {
                    capturedTool = "find_files";
                }
            }

            if (!string.Equals(capturedTool, item.ExpectedTool, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(item.ExpectedTarget))
            {
                return capturedTarget.Contains(item.ExpectedTarget, StringComparison.OrdinalIgnoreCase) ||
                       resultText.Contains(item.ExpectedTarget, StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        private static string ClassifyFailure(BenchmarkItem item, string transcript, bool isSuccess, bool isDet, string capturedTool)
        {
            if (isSuccess) return "NONE";

            // If input transcript differs significantly from ground truth
            double wer = MetricsCalculator.CalculateWer(item.GroundTruth, transcript);
            if (wer >= 0.50)
            {
                return "ASR_ACOUSTIC_FAIL";
            }

            // If input transcript was accurate but failed
            if (string.IsNullOrWhiteSpace(capturedTool))
            {
                return "LLM_TOOL_FAIL";
            }

            return "NORMALIZATION_FAIL";
        }
    }
}
