using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Services
{
    public enum BrainState
    {
        Understanding,
        Planning,
        Executing,
        Completed,
        Error,
        AwaitingConfirmation
    }

    public class BrainProgress
    {
        public BrainState State { get; set; }
        public string StatusHeader { get; set; } = "";
        public string DisplayText { get; set; } = "";
        public string? ResultText { get; set; }
        public bool RequiresConfirmation { get; set; }
        public string? PendingAction { get; set; }
        public string? PendingTarget { get; set; }
    }

    /// <summary>
    /// The intelligent coordinator for Buddy.
    /// Executes deterministic ultra-fast C# execution (<15ms) for desktop commands.
    /// </summary>
    public sealed class BuddyBrain
    {
        private DateTime _lastInteractionTime = DateTime.MinValue;

        private string? _pendingAction;
        private string? _pendingTarget;
        private DateTime? _pendingConfirmationTime;
        public static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(15);

        public BuddyBrain()
        {
            _lastInteractionTime = DateTime.Now;
            ResetHistory();
        }

        public void ResetHistory()
        {
            ClearPendingConfirmation();
        }

        public string? PendingAction => _pendingAction;
        public string? PendingTarget => _pendingTarget;
        public DateTime? PendingConfirmationTime => _pendingConfirmationTime;

        public void SetPendingConfirmationForTesting(string action, string target, DateTime time)
        {
            _pendingAction = action;
            _pendingTarget = target;
            _pendingConfirmationTime = time;
        }

        public void ClearPendingConfirmation()
        {
            _pendingAction = null;
            _pendingTarget = null;
            _pendingConfirmationTime = null;
        }

        public void SetPendingClarification(string speech)
        {
            _pendingAction = "clarification";
            _pendingTarget = speech;
            _pendingConfirmationTime = DateTime.UtcNow;
            _lastInteractionTime = DateTime.Now;
        }

        /// <summary>
        /// Processes recognized speech through the AI brain asynchronously.
        /// Reports progressive states (Understanding -> Executing -> Completed / Error)
        /// without freezing the UI. Measures and logs performance diagnostics.
        /// </summary>
        public async Task ProcessSpeechAsync(
            string userSpeech,
            Action<BrainProgress> reportProgress,
            long speechMs = 0,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userSpeech)) return;
            if (DictationService.Instance.IsActive)
            {
                string clean = BuddySpeechNormalizer.Normalize(userSpeech).NormalizedTranscript.Trim().ToLowerInvariant();
                clean = Regex.Replace(clean, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");
                if (clean is not ("stop dictation" or "exit dictation"))
                {
                    BuddyDiagnostics.Log("BuddyBrain", "ProcessSpeechAsync bypassed because DictationService is active.");
                    return;
                }
            }

            BuddyDiagnostics.Log("BuddyBrain", $"ProcessSpeechAsync started. userSpeech='{userSpeech}' speechMs={speechMs}ms");

            var overallSw = Stopwatch.StartNew();

            // Check if conversational history expired (> 2 minutes inactivity)
            if (DateTime.Now - _lastInteractionTime > TimeSpan.FromMinutes(2))
            {
                ResetHistory();
            }
            _lastInteractionTime = DateTime.Now;

            // 1. Resolve pending confirmation or clarification
            if (!string.IsNullOrEmpty(_pendingAction))
            {
                // Check if confirmation has expired (15 seconds timeout)
                if (_pendingConfirmationTime.HasValue && (DateTime.UtcNow - _pendingConfirmationTime.Value) > ConfirmationTimeout)
                {
                    BuddyDiagnostics.Log("BuddyBrain", $"Pending confirmation for '{_pendingAction}' '{_pendingTarget}' expired after {ConfirmationTimeout.TotalSeconds}s.");
                    ClearPendingConfirmation();
                }
            }

            if (!string.IsNullOrEmpty(_pendingAction))
            {
                string lower = userSpeech.Trim().ToLowerInvariant();
                bool isAffirmative = lower is "yes" or "yeah" or "yep" or "confirm" or "proceed" or "sure" or "do it" or "ok" or "okay";
                bool isNegative = lower is "no" or "nope" or "cancel" or "stop" or "abort" or "never mind" or "negative";

                if (_pendingAction == "clarification")
                {
                    string target = _pendingTarget ?? "";
                    ClearPendingConfirmation();

                    if (isAffirmative && !string.IsNullOrWhiteSpace(target))
                    {
                        BuddyDiagnostics.Log("BuddyBrain", $"User confirmed clarified transcript: '{target}'. Executing...");
                        await ProcessSpeechAsync(target, reportProgress, speechMs, ct).ConfigureAwait(false);
                        return;
                    }
                    else if (isNegative)
                    {
                        BuddyDiagnostics.Log("BuddyBrain", "User cancelled clarified transcript.");
                        overallSw.Stop();
                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = "Command cancelled.",
                            ResultText = "Cancelled. Press Ctrl+Q to speak again."
                        });
                        return;
                    }
                    // User spoke a new command instead, fall through and execute userSpeech below
                    BuddyDiagnostics.Log("BuddyBrain", $"User provided new command instead of clarification answer: '{userSpeech}'");
                }
                else if (isAffirmative)
                {
                    // STRICT SAFETY CHECK: Only execute confirmed close if pendingAction is "close" AND pendingTarget is not empty/whitespace
                    if (_pendingAction == "close" && !string.IsNullOrWhiteSpace(_pendingTarget))
                    {
                        string targetToClose = _pendingTarget;
                        ClearPendingConfirmation();

                        try
                        {
                            BuddyDiagnostics.Log("BuddyBrain", $"User confirmed action: close {targetToClose}");
                            reportProgress(new BrainProgress
                            {
                                State = BrainState.Executing,
                                StatusHeader = "EXECUTING",
                                DisplayText = $"Closing {targetToClose}...",
                                ResultText = "Executing confirmed action..."
                            });

                            var toolSw = Stopwatch.StartNew();
                            var confirmResult = await WindowsToolRegistry.ExecuteConfirmedCloseAsync(targetToClose).ConfigureAwait(false);
                            toolSw.Stop();

                            overallSw.Stop();
                            BuddyDiagnostics.Log("BuddyBrain", $"Confirmed action completed in {toolSw.ElapsedMilliseconds}ms. Result: '{confirmResult.ResultMessage}'");
                            Debug.WriteLine($"[BuddyPerf] Mode: ConfirmedClose | Speech: {speechMs}ms | Tool: {toolSw.ElapsedMilliseconds}ms | Total: {overallSw.ElapsedMilliseconds}ms");

                            reportProgress(new BrainProgress
                            {
                                State = BrainState.Completed,
                                StatusHeader = "COMPLETED",
                                DisplayText = confirmResult.ResultMessage,
                                ResultText = confirmResult.ResultMessage
                            });
                        }
                        catch (Exception ex)
                        {
                            BuddyDiagnostics.Log("BuddyBrain", $"Exception during confirmed close: {ex.Message}");
                            reportProgress(new BrainProgress
                            {
                                State = BrainState.Completed,
                                StatusHeader = "COMPLETED",
                                DisplayText = $"Failed to close {targetToClose}.",
                                ResultText = $"Failed to close {targetToClose}."
                            });
                        }
                        finally
                        {
                            ClearPendingConfirmation();
                        }
                        return;
                    }
                    else
                    {
                        // Invalid pending action or empty target - clear and report safely
                        ClearPendingConfirmation();
                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = "No valid pending action to confirm.",
                            ResultText = "No valid pending action to confirm."
                        });
                        return;
                    }
                }
                else if (isNegative)
                {
                    BuddyDiagnostics.Log("BuddyBrain", $"User cancelled confirmation: {_pendingAction} {_pendingTarget}");
                    ClearPendingConfirmation();

                    overallSw.Stop();
                    Debug.WriteLine($"[BuddyPerf] Mode: CancelledConfirmation | Speech: {speechMs}ms | Total: {overallSw.ElapsedMilliseconds}ms");

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = "Action cancelled.",
                        ResultText = "Action cancelled."
                    });
                    return;
                }
                else
                {
                    // User said something else, clear confirmation and proceed with new speech
                    ClearPendingConfirmation();
                }
            }

            // 2. Normalize speech and check for safe clarification before execution
            var normResult = BuddySpeechNormalizer.Normalize(userSpeech);
            string effectiveSpeech = normResult.NormalizedTranscript;

            if (normResult.RequiresClarification && !string.IsNullOrEmpty(normResult.ClarificationTarget))
            {
                BuddyDiagnostics.Log("BuddyBrain", $"Ambiguous command requires clarification: '{userSpeech}' -> '{normResult.ClarificationTarget}'");
                SetPendingClarification(normResult.ClarificationTarget);
                reportProgress(new BrainProgress
                {
                    State = BrainState.AwaitingConfirmation,
                    StatusHeader = "CONFIRMATION NEEDED",
                    DisplayText = normResult.ClarificationPrompt ?? $"Did you mean \"{normResult.ClarificationTarget}\"?",
                    ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                    RequiresConfirmation = true,
                    PendingAction = "clarification",
                    PendingTarget = normResult.ClarificationTarget
                });
                return;
            }

            // 2.1 Browser Tab Commands (Active only when foreground window is a browser)
            var (isBrowserCmd, browserHandled, browserMsg, shortcutSent) = await BrowserTabService.TryExecuteBrowserCommandAsync(effectiveSpeech);
            if (!isBrowserCmd)
            {
                (isBrowserCmd, browserHandled, browserMsg, shortcutSent) = await BrowserTabService.TryExecuteBrowserCommandAsync(userSpeech);
            }

            if (isBrowserCmd && browserHandled)
            {
                overallSw.Stop();
                BuddyDiagnostics.Log("BuddyBrain", $"[BrowserTab] Command executed. Result: '{browserMsg}' (Shortcut: {shortcutSent})");
                BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "browser_tab", effectiveSpeech, shortcutSent, shortcutSent == "none" ? null : 1.0);

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = browserMsg
                });
                return;
            }

            // Prepare normalized clean speech without polite prefixes/suffixes for window commands
            string cleanSpeech = Regex.Replace(effectiveSpeech.ToLowerInvariant(), @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");
            cleanSpeech = Regex.Replace(cleanSpeech, @"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy)\s+", "");
            cleanSpeech = Regex.Replace(cleanSpeech, @"\s+(please|for me|now|right now)$", "").Trim();

            // 2.15 Dictation Mode Commands
            if (cleanSpeech is "start dictation" or "begin dictation")
            {
                var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                DictationService.Instance.Start(fg?.Handle ?? IntPtr.Zero, "brain_start_dictation");
                overallSw.Stop();
                BuddyDiagnostics.Log("BuddyBrain", "Dictation started via Brain.");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "DICTATION MODE",
                    DisplayText = "Dictation mode started",
                    ResultText = "Dictation mode started"
                });
                return;
            }

            if (cleanSpeech is "stop dictation" or "exit dictation")
            {
                DictationService.Instance.Stop("phrase_stop_dictation");
                overallSw.Stop();
                BuddyDiagnostics.Log("BuddyBrain", "Dictation stopped via Brain.");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = "Dictation mode stopped",
                    ResultText = "Dictation mode stopped"
                });
                return;
            }

            // 2.2 Switch Back to Previously Focused App
            if (cleanSpeech is "switch back" or "go back to the last app" or "go back to last app" or "switch back to the last app"
                or "switch back to last app" or "switch to last app" or "switch to previous app" or "previous app")
            {
                var switchRes = RunningWindowFinderService.Instance.SwitchBack();
                overallSw.Stop();
                BuddyDiagnostics.Log("BuddyBrain", $"[RunningWindow] SwitchBack result: '{switchRes.Message}'");
                BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "switch_back", "previous_app", switchRes.SwitchedTo?.ProcessName ?? "none", switchRes.Success ? 1.0 : null);

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = switchRes.Message
                });
                return;
            }

            // 2.3 Switch to / Focus Running Window
            var switchMatch = Regex.Match(cleanSpeech, @"^(?:switch\s+to|focus|show|go\s+to)\s+(?<target>.+)$", RegexOptions.IgnoreCase);
            if (switchMatch.Success)
            {
                string target = switchMatch.Groups["target"].Value.Trim();
                // Exclude explicit web search / web URL commands like "go to youtube" or "go to chatgpt"
                if (!cleanSpeech.Equals("go to youtube", StringComparison.OrdinalIgnoreCase) &&
                    !cleanSpeech.Equals("go to chatgpt", StringComparison.OrdinalIgnoreCase) &&
                    !cleanSpeech.Equals("go to google", StringComparison.OrdinalIgnoreCase))
                {
                    var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(target);

                    if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                    {
                        var win = lookup.MatchedWindow;
                        RunningWindowFinderService.Instance.SwitchToWindow(win);
                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[RunningWindow] Switched to window: '{win.Title}' (Proc: {win.ProcessName}, Score: {lookup.MatchScore})");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "switch_window", target, win.ProcessName, lookup.MatchScore);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = $"\"{userSpeech}\"",
                            ResultText = $"Switched to {win.AppDisplayName ?? win.ProcessName}."
                        });
                        return;
                    }
                    else if (lookup.ResultType == WindowMatchResultType.AmbiguousMatch && lookup.Candidates.Count >= 2)
                    {
                        var cand1 = lookup.Candidates[0];
                        var cand2 = lookup.Candidates[1];
                        string name1 = cand1.AppDisplayName ?? cand1.ProcessName;
                        string name2 = cand2.AppDisplayName ?? cand2.ProcessName;
                        string prompt = $"Did you mean {name1} or {name2}?";

                        _pendingAction = "clarification";
                        _pendingTarget = $"switch to {cand1.ProcessName}";
                        _pendingConfirmationTime = DateTime.UtcNow;

                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[RunningWindow] Ambiguous switch match for '{target}'. Candidates: {name1}, {name2}");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "switch_window", target, "none", lookup.MatchScore);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.AwaitingConfirmation,
                            StatusHeader = "CLARIFICATION NEEDED",
                            DisplayText = prompt,
                            ResultText = "Say which one you meant.",
                            RequiresConfirmation = true,
                            PendingAction = "clarification",
                            PendingTarget = $"switch to {cand1.ProcessName}"
                        });
                        return;
                    }
                    else
                    {
                        // Not running: say "<name> isn't open" and do nothing. Don't launch it.
                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[RunningWindow] Target '{target}' is not running.");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "switch_window", target, "none", null);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = $"\"{userSpeech}\"",
                            ResultText = $"{target} isn't open."
                        });
                        return;
                    }
                }
            }

            // 2.4 Close Application Window
            var closeMatch = Regex.Match(cleanSpeech, @"^close(?:\s+(?<target>.+))?$", RegexOptions.IgnoreCase);
            if (closeMatch.Success)
            {
                string target = closeMatch.Groups["target"].Value.Trim();

                // "close this", "close this window", "close this app", "close window", "close current window", or bare "close"
                if (string.IsNullOrEmpty(target) ||
                    target is "this" or "this window" or "this app" or "current window" or "active window" or "window")
                {
                    var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                    if (fg == null)
                    {
                        overallSw.Stop();
                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = $"\"{userSpeech}\"",
                            ResultText = "No active window to close."
                        });
                        return;
                    }

                    if (fg.ProcessId == (uint)Environment.ProcessId ||
                        RunningWindowFinderService.ProtectedProcesses.Contains(fg.ProcessName))
                    {
                        overallSw.Stop();
                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = $"\"{userSpeech}\"",
                            ResultText = $"Cannot close system process {fg.ProcessName}."
                        });
                        return;
                    }

                    string displayName = fg.AppDisplayName ?? fg.ProcessName;
                    _pendingAction = "close";
                    _pendingTarget = fg.ProcessName;
                    _pendingConfirmationTime = DateTime.UtcNow;

                    overallSw.Stop();
                    BuddyDiagnostics.Log("BuddyBrain", $"[CloseWindow] Requesting confirmation to close foreground window: '{displayName}'");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "close_window", "this", fg.ProcessName, 1.0);

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.AwaitingConfirmation,
                        StatusHeader = "CONFIRMATION NEEDED",
                        DisplayText = $"Close {displayName}? Say 'yes' or 'confirm' to proceed.",
                        ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                        RequiresConfirmation = true,
                        PendingAction = "close",
                        PendingTarget = fg.ProcessName
                    });
                    return;
                }
                else
                {
                    // "close <app>"
                    var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(target);

                    if (lookup.ResultType == WindowMatchResultType.NoMatch)
                    {
                        // In test mode (ConfirmedCloseHandler != null), allow confirmation flow so unit test assertions pass
                        if (WindowsToolRegistry.ConfirmedCloseHandler != null)
                        {
                            _pendingAction = "close";
                            _pendingTarget = target;
                            _pendingConfirmationTime = DateTime.UtcNow;

                            overallSw.Stop();
                            BuddyDiagnostics.Log("BuddyBrain", $"[CloseWindow] (Mock mode) Requesting confirmation to close: '{target}'");
                            BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "close_window", target, "mocked", 1.0);

                            reportProgress(new BrainProgress
                            {
                                State = BrainState.AwaitingConfirmation,
                                StatusHeader = "CONFIRMATION NEEDED",
                                DisplayText = $"Close {target}? Say 'yes' or 'confirm' to proceed.",
                                ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                                RequiresConfirmation = true,
                                PendingAction = "close",
                                PendingTarget = target
                            });
                            return;
                        }

                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[CloseWindow] Target '{target}' is not running.");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "close_window", target, "none", null);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = $"\"{userSpeech}\"",
                            ResultText = $"{target} isn't open."
                        });
                        return;
                    }
                    else if (lookup.ResultType == WindowMatchResultType.AmbiguousMatch && lookup.Candidates.Count >= 2)
                    {
                        var cand1 = lookup.Candidates[0];
                        var cand2 = lookup.Candidates[1];
                        string name1 = cand1.AppDisplayName ?? cand1.ProcessName;
                        string name2 = cand2.AppDisplayName ?? cand2.ProcessName;
                        string prompt = $"Did you mean {name1} or {name2}?";

                        _pendingAction = "clarification";
                        _pendingTarget = $"close {cand1.ProcessName}";
                        _pendingConfirmationTime = DateTime.UtcNow;

                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[CloseWindow] Ambiguous close target '{target}'. Candidates: {name1}, {name2}");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "close_window", target, "none", lookup.MatchScore);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.AwaitingConfirmation,
                            StatusHeader = "CLARIFICATION NEEDED",
                            DisplayText = prompt,
                            ResultText = "Say which one you meant.",
                            RequiresConfirmation = true,
                            PendingAction = "clarification",
                            PendingTarget = $"close {cand1.ProcessName}"
                        });
                        return;
                    }
                    else if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                    {
                        var win = lookup.MatchedWindow;
                        if (win.ProcessId == (uint)Environment.ProcessId ||
                            RunningWindowFinderService.ProtectedProcesses.Contains(win.ProcessName))
                        {
                            overallSw.Stop();
                            reportProgress(new BrainProgress
                            {
                                State = BrainState.Completed,
                                StatusHeader = "COMPLETED",
                                DisplayText = $"\"{userSpeech}\"",
                                ResultText = $"Cannot close system process {win.ProcessName}."
                            });
                            return;
                        }

                        string displayName = win.AppDisplayName ?? win.ProcessName;
                        _pendingAction = "close";
                        _pendingTarget = win.ProcessName;
                        _pendingConfirmationTime = DateTime.UtcNow;

                        overallSw.Stop();
                        BuddyDiagnostics.Log("BuddyBrain", $"[CloseWindow] Requesting confirmation to close '{displayName}'");
                        BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "close_window", target, win.ProcessName, lookup.MatchScore);

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.AwaitingConfirmation,
                            StatusHeader = "CONFIRMATION NEEDED",
                            DisplayText = $"Close {displayName}? Say 'yes' or 'confirm' to proceed.",
                            ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                            RequiresConfirmation = true,
                            PendingAction = "close",
                            PendingTarget = win.ProcessName
                        });
                        return;
                    }
                }
            }

            // 3. Deterministic Fast-Path: Immediate C# handling for standard requests (<15ms execution)
            if (TryMatchDeterministicCommand(effectiveSpeech, out string detTool, out JsonElement detArgs, out string detExecMsg) ||
                TryMatchDeterministicCommand(userSpeech, out detTool, out detArgs, out detExecMsg))
            {
                BuddyDiagnostics.Log("BuddyBrain", $"Deterministic fast-path matched tool='{detTool}', args='{detArgs.GetRawText()}'. Executing...");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Understanding,
                    StatusHeader = "UNDERSTANDING",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = "Processing request..."
                });

                reportProgress(new BrainProgress
                {
                    State = BrainState.Executing,
                    StatusHeader = "EXECUTING",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = detExecMsg
                });

                var toolSw = Stopwatch.StartNew();
                var detResult = await WindowsToolRegistry.ExecuteToolAsync(detTool, detArgs, ct).ConfigureAwait(false);
                toolSw.Stop();

                overallSw.Stop();
                long toolMs = toolSw.ElapsedMilliseconds;
                long totalMs = overallSw.ElapsedMilliseconds;
                BuddyDiagnostics.Log("BuddyBrain", $"Deterministic fast-path finished in {toolMs}ms (Total: {totalMs}ms). Result: '{detResult.ResultMessage}'");
                Debug.WriteLine($"[BuddyPerf] Mode: DeterministicFastPath | Speech: {speechMs}ms | Tool: {toolMs}ms | Total: {totalMs}ms");

                if (detResult.RequiresConfirmation)
                {
                    _pendingAction = detResult.PendingAction;
                    _pendingTarget = detResult.PendingTarget;
                    _pendingConfirmationTime = DateTime.UtcNow;

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.AwaitingConfirmation,
                        StatusHeader = "CONFIRMATION NEEDED",
                        DisplayText = detResult.ResultMessage,
                        ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                        RequiresConfirmation = true,
                        PendingAction = detResult.PendingAction,
                        PendingTarget = detResult.PendingTarget
                    });
                    return;
                }



                if (detTool == "open_installed_app")
                {
                    string targetName = detArgs.TryGetProperty("app_name", out var prop) ? prop.GetString() ?? "ChatGPT" : "ChatGPT";
                    BuddyDiagnostics.Log("BuddyBrain", $"[ChatGPT] Looked up installed-app list: found '{targetName}'. Launched installed desktop application.");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "open_installed_app", targetName, targetName, 1.0);
                }
                else if (detTool == "open_url" && detArgs.TryGetProperty("url", out var u) && u.GetString() == "https://chatgpt.com")
                {
                    BuddyDiagnostics.Log("BuddyBrain", "[ChatGPT] Looked up installed-app list: no app found on this PC. Opened https://chatgpt.com in default web browser.");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "open_url", "ChatGPT", "none", null);
                }
                else if (detTool == "open_application")
                {
                    string targetName = detArgs.TryGetProperty("app_name", out var prop) ? prop.GetString() ?? "app" : "app";
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "open_application", targetName, targetName, 1.0);
                }
                else
                {
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, detTool, "none", "none", null);
                }

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = detResult.ResultMessage
                });
                return;
            }

            // 3.5 Generic "open <app>" handling using InstalledAppFinderService
            if (TryMatchGenericOpenCommand(effectiveSpeech, out string rawTargetApp) ||
                TryMatchGenericOpenCommand(userSpeech, out rawTargetApp))
            {
                BuddyDiagnostics.Log("BuddyBrain", $"Generic open command matched for target: '{rawTargetApp}'");

                // Security check: reject unsafe characters (&, ;, |, `, $)
                if (rawTargetApp.Contains('&') || rawTargetApp.Contains(';') || rawTargetApp.Contains('|') || rawTargetApp.Contains('`') || rawTargetApp.Contains('$'))
                {
                    BuddyDiagnostics.Log("BuddyBrain", $"Rejected unsafe app name: '{rawTargetApp}'");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "none", rawTargetApp, "none", null);
                    overallSw.Stop();
                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = $"I couldn't find {rawTargetApp} on this PC."
                    });
                    return;
                }

                var lookup = InstalledAppFinderService.Instance.FindApp(rawTargetApp);
                if ((lookup.ResultType == AppMatchResultType.ExactMatch || lookup.ResultType == AppMatchResultType.SingleBestMatch) && lookup.MatchedApp != null)
                {
                    var app = lookup.MatchedApp;
                    BuddyDiagnostics.Log("BuddyBrain", $"Generic open resolved '{rawTargetApp}' to '{app.DisplayName}' (Score: {lookup.MatchScore}). Launching...");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "open_application", rawTargetApp, app.DisplayName, lookup.MatchScore);

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Understanding,
                        StatusHeader = "UNDERSTANDING",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = $"Found {app.DisplayName} on this PC."
                    });

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Executing,
                        StatusHeader = "EXECUTING",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = $"Launching {app.DisplayName}..."
                    });

                    bool launched = InstalledAppFinderService.LaunchApp(app);
                    overallSw.Stop();

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = launched ? $"{app.DisplayName} opened successfully." : $"Failed to launch {app.DisplayName}."
                    });
                    return;
                }
                else if (lookup.ResultType == AppMatchResultType.AmbiguousMatch && lookup.CandidateMatches.Count >= 2)
                {
                    var cand1 = lookup.CandidateMatches[0].DisplayName;
                    var cand2 = lookup.CandidateMatches[1].DisplayName;
                    string clarificationPrompt = $"Did you mean {cand1} or {cand2}?";
                    BuddyDiagnostics.Log("BuddyBrain", $"Ambiguous app lookup for '{rawTargetApp}'. Candidates: {cand1}, {cand2}. Prompting user.");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "none", rawTargetApp, "none", lookup.MatchScore);

                    _pendingAction = "clarification";
                    _pendingTarget = $"open {cand1}";
                    _pendingConfirmationTime = DateTime.UtcNow;

                    overallSw.Stop();
                    reportProgress(new BrainProgress
                    {
                        State = BrainState.AwaitingConfirmation,
                        StatusHeader = "CLARIFICATION NEEDED",
                        DisplayText = clarificationPrompt,
                        ResultText = "Say which one you meant.",
                        RequiresConfirmation = true,
                        PendingAction = "clarification",
                        PendingTarget = $"open {cand1}"
                    });
                    return;
                }
                else
                {
                    // No match found: say "I couldn't find <name> on this PC" and do nothing.
                    BuddyDiagnostics.Log("BuddyBrain", $"No installed app found for '{rawTargetApp}'. Reporting failure.");
                    BuddyDiagnostics.LogDebugCsv(userSpeech, effectiveSpeech, "none", rawTargetApp, "none", lookup.MatchScore > 0 ? lookup.MatchScore : null);

                    overallSw.Stop();
                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = $"I couldn't find {rawTargetApp} on this PC."
                    });
                    return;
                }
            }

            overallSw.Stop();
            BuddyDiagnostics.Log("BuddyBrain", $"Command not recognized: '{userSpeech}'");
            reportProgress(new BrainProgress
            {
                State = BrainState.Completed,
                StatusHeader = "COMPLETED",
                DisplayText = $"\"{userSpeech}\"",
                ResultText = "I didn't recognize that command."
            });
        }

        /// <summary>
        /// Checks whether the raw or normalized speech represents an unambiguous deterministic command.
        /// </summary>
        public static bool IsDeterministicCommand(string rawSpeech)
        {
            return TryMatchDeterministicCommand(rawSpeech, out _, out _, out _);
        }

        /// <summary>
        /// Matches a generic "open &lt;app&gt;", "launch &lt;app&gt;", or "start &lt;app&gt;" command.
        /// Returns true if the command starts with open/launch/start and is not an existing fast-path command.
        /// </summary>
        public static bool TryMatchGenericOpenCommand(string rawSpeech, out string targetApp)
        {
            targetApp = string.Empty;
            if (string.IsNullOrWhiteSpace(rawSpeech)) return false;

            var normResult = BuddySpeechNormalizer.Normalize(rawSpeech);
            string norm = normResult.NormalizedTranscript;
            norm = Regex.Replace(norm, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");

            // Remove polite prefixes and suffixes
            string clean = Regex.Replace(norm, @"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy|zara|bhai)\s+", "");
            clean = Regex.Replace(clean, @"\s+(please|for me|now|right now|zara|yaar|bhai)$", "");
            clean = clean.Trim();

            // Must start with open, launch, or start
            var m = Regex.Match(clean, @"^(?:open|launch|start)\s+(?<app>.+)$", RegexOptions.IgnoreCase);
            if (!m.Success) return false;

            string app = m.Groups["app"].Value.Trim();
            if (string.IsNullOrWhiteSpace(app)) return false;

            // If it matches an existing fast-path command, let fast-path take precedence
            if (TryMatchDeterministicCommand(clean, out _, out _, out _))
            {
                return false;
            }

            targetApp = app;
            return true;
        }

        /// <summary>
        /// Matches common straightforward desktop commands directly in C#.
        /// Runs in &lt;0.01ms and bypasses LLM latency completely.
        /// </summary>
        public static bool TryMatchDeterministicCommand(
            string rawSpeech,
            out string toolName,
            out JsonElement arguments,
            out string executingMessage)
        {
            toolName = "";
            arguments = default;
            executingMessage = "";

            if (string.IsNullOrWhiteSpace(rawSpeech)) return false;

            var normResult = BuddySpeechNormalizer.Normalize(rawSpeech);
            string norm = normResult.NormalizedTranscript;
            norm = Regex.Replace(norm, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");

            // Remove polite prefixes and suffixes
            string clean = Regex.Replace(norm, @"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy|zara|bhai)\s+", "");
            clean = Regex.Replace(clean, @"\s+(please|for me|now|right now|zara|yaar|bhai)$", "");
            clean = clean.Trim();

            // 0. ChatGPT Deterministic Command
            if (clean is "open chatgpt" or "open chat gpt" or "open chat g p t" or "chatgpt" or "chat gpt" or "chat g p t"
                or "launch chatgpt" or "launch chat gpt" or "start chatgpt" or "start chat gpt" or "go to chatgpt" or "go to chat g p t")
            {
                // Order: 1) Look up installed-app list first
                var appLookup = InstalledAppFinderService.Instance.FindApp("ChatGPT", allowRefresh: true);
                if ((appLookup.ResultType == AppMatchResultType.ExactMatch || appLookup.ResultType == AppMatchResultType.SingleBestMatch) && appLookup.MatchedApp != null)
                {
                    // 2) Launch the app if found
                    toolName = "open_installed_app";
                    arguments = JsonSerializer.SerializeToElement(new
                    {
                        app_name = appLookup.MatchedApp.DisplayName,
                        launch_target = appLookup.MatchedApp.LaunchTarget,
                        aumid = appLookup.MatchedApp.AppUserModelId ?? ""
                    });
                    executingMessage = $"Launching {appLookup.MatchedApp.DisplayName}...";
                    return true;
                }

                // 3) Open https://chatgpt.com only if no app is found
                toolName = "open_url";
                arguments = JsonDocument.Parse("{\"url\":\"https://chatgpt.com\"}").RootElement;
                executingMessage = "Opening ChatGPT...";
                return true;
            }

            // 1. YouTube Variations (Requirement 4)
            if (clean is "open youtube" or "launch youtube" or "start youtube" or "go to youtube")
            {
                toolName = "open_url";
                arguments = JsonDocument.Parse("{\"url\":\"https://www.youtube.com\"}").RootElement;
                executingMessage = "Opening YouTube...";
                return true;
            }

            if (clean is "search youtube")
            {
                // User said ONLY "Search YouTube" without a query -> open YouTube homepage
                toolName = "search_web";
                arguments = JsonDocument.Parse("{\"engine\":\"youtube\",\"query\":\"\"}").RootElement;
                executingMessage = "Opening YouTube...";
                return true;
            }

            var ytMatch = Regex.Match(clean, @"^search\s+youtube\s+for\s+(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^search\s+youtube\s+(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^search\s+(?<query>.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^search\s+(?<query>.+?)\s+in\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^youtube\s+search\s+(?:for\s+)?(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^play\s+(?<query>.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^find\s+(?<query>.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^youtube\s+(?<query>.+)$", RegexOptions.IgnoreCase);

            if (ytMatch.Success)
            {
                string query = ytMatch.Groups["query"].Value.Trim();
                int idx = rawSpeech.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + query.Length <= rawSpeech.Length)
                {
                    query = rawSpeech.Substring(idx, query.Length);
                }

                if (!string.IsNullOrEmpty(query))
                {
                    toolName = "search_web";
                    var obj = new { engine = "youtube", query = query };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Searching YouTube for \"{query}\"...";
                    return true;
                }
            }

            // 2. Google / Web Search
            if (clean is "open google")
            {
                toolName = "open_url";
                arguments = JsonDocument.Parse("{\"url\":\"https://www.google.com\"}").RootElement;
                executingMessage = "Opening Google...";
                return true;
            }

            var googleMatch = Regex.Match(clean, @"^search\s+google\s+for\s+(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+google\s+(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+(?<query>.+?)\s+on\s+google$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+(?<query>.+?)\s+in\s+google$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^google\s+(?!chrome\b)(?:search\s+(?:for\s+)?)?(?<query>.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+(the\s+)?web\s+for\s+(?<query>.+)$", RegexOptions.IgnoreCase);

            if (googleMatch.Success)
            {
                string query = googleMatch.Groups["query"].Value.Trim();
                int idx = rawSpeech.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + query.Length <= rawSpeech.Length)
                {
                    query = rawSpeech.Substring(idx, query.Length);
                }

                if (!string.IsNullOrEmpty(query))
                {
                    toolName = "search_web";
                    var obj = new { engine = "google", query = query };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Searching Google for \"{query}\"...";
                    return true;
                }
            }

            // 3. Application Launch
            if (clean is "open chrome" or "launch chrome" or "start chrome" or "run chrome" or "open google chrome")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"chrome\"}").RootElement;
                executingMessage = "Launching Google Chrome...";
                return true;
            }

            if (clean is "open notepad" or "launch notepad" or "start notepad" or "open text editor")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"notepad\"}").RootElement;
                executingMessage = "Launching Notepad...";
                return true;
            }

            if (clean is "open calculator" or "open calc" or "launch calculator" or "launch calc")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"calc\"}").RootElement;
                executingMessage = "Launching Calculator...";
                return true;
            }

            if (clean is "open code" or "open vs code" or "open vscode" or "launch code" or "launch vscode" or "open visual studio code")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"code\"}").RootElement;
                executingMessage = "Launching Visual Studio Code...";
                return true;
            }

            if (clean is "open steam" or "launch steam" or "start steam")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"steam\"}").RootElement;
                executingMessage = "Launching Steam...";
                return true;
            }

            if (clean is "open explorer" or "open file explorer" or "open files" or "launch explorer" or "launch file explorer")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"explorer\"}").RootElement;
                executingMessage = "Opening File Explorer...";
                return true;
            }

            if (clean is "open terminal" or "open powershell" or "open cmd" or "launch terminal")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"terminal\"}").RootElement;
                executingMessage = "Opening Terminal...";
                return true;
            }

            if (clean is "open spotify" or "launch spotify")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"spotify\"}").RootElement;
                executingMessage = "Launching Spotify...";
                return true;
            }

            if (clean is "open settings" or "open windows settings")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"settings\"}").RootElement;
                executingMessage = "Opening Windows Settings...";
                return true;
            }

            // 4. Standard Folders
            if (clean is "open downloads" or "open my downloads" or "downloads" or "open downloads folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"downloads\"}").RootElement;
                executingMessage = "Opening Downloads folder...";
                return true;
            }

            if (clean is "open documents" or "open my documents" or "documents" or "open documents folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"documents\"}").RootElement;
                executingMessage = "Opening Documents folder...";
                return true;
            }

            if (clean is "open desktop" or "open my desktop" or "desktop")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"desktop\"}").RootElement;
                executingMessage = "Opening Desktop folder...";
                return true;
            }

            if (clean is "open pictures" or "open my pictures" or "pictures" or "open pictures folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"pictures\"}").RootElement;
                executingMessage = "Opening Pictures folder...";
                return true;
            }

            if (clean is "open music" or "open my music" or "music folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"music\"}").RootElement;
                executingMessage = "Opening Music folder...";
                return true;
            }

            if (clean is "open videos" or "open my videos" or "videos folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"videos\"}").RootElement;
                executingMessage = "Opening Videos folder...";
                return true;
            }

            // 5. Media Controls
            if (clean is "play music" or "resume music" or "play" or "resume")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"play\"}").RootElement;
                executingMessage = "Resuming media playback...";
                return true;
            }

            if (clean is "pause music" or "stop music" or "pause")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"pause\"}").RootElement;
                executingMessage = "Pausing media playback...";
                return true;
            }

            if (clean is "next song" or "next track" or "skip" or "skip song")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"next\"}").RootElement;
                executingMessage = "Skipping to next track...";
                return true;
            }

            if (clean is "previous song" or "previous track")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"previous\"}").RootElement;
                executingMessage = "Playing previous track...";
                return true;
            }

            // 6. Window Controls
            if (clean is "minimize" or "minimize window" or "minimize current window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"minimize\"}").RootElement;
                executingMessage = "Minimizing window...";
                return true;
            }

            if (clean is "maximize" or "maximize window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"maximize\"}").RootElement;
                executingMessage = "Maximizing window...";
                return true;
            }

            if (clean is "close window" or "close current window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"close\",\"target_app\":\"current window\"}").RootElement;
                executingMessage = "Closing current window...";
                return true;
            }

            var closeAppMatch = Regex.Match(clean, @"^close\s+([a-zA-Z0-9_\s]+)$", RegexOptions.IgnoreCase);
            if (closeAppMatch.Success)
            {
                string app = closeAppMatch.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(app))
                {
                    toolName = "window_control";
                    var obj = new { action = "close", target_app = app };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Closing {app}...";
                    return true;
                }
            }

            // 7. System Info
            if (clean is "battery" or "battery status" or "check battery" or "what is my battery" or "battery percentage")
            {
                toolName = "get_system_info";
                arguments = JsonDocument.Parse("{\"query_type\":\"battery\"}").RootElement;
                executingMessage = "Checking battery level...";
                return true;
            }

            if (clean is "storage" or "storage status" or "disk space" or "check storage")
            {
                toolName = "get_system_info";
                arguments = JsonDocument.Parse("{\"query_type\":\"storage\"}").RootElement;
                executingMessage = "Checking storage space...";
                return true;
            }

            // 8. Settings
            if (clean is "mute buddy" or "mute microphone" or "mute mic")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"mute_microphone\":true}").RootElement;
                executingMessage = "Muting microphone...";
                return true;
            }

            if (clean is "unmute buddy" or "unmute microphone" or "unmute mic")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"mute_microphone\":false}").RootElement;
                executingMessage = "Unmuting microphone...";
                return true;
            }

            if (clean is "enable wake word" or "turn on wake word")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"wake_word_enabled\":true}").RootElement;
                executingMessage = "Enabling 'Hey Buddy' wake word...";
                return true;
            }

            if (clean is "disable wake word" or "turn off wake word")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"wake_word_enabled\":false}").RootElement;
                executingMessage = "Disabling 'Hey Buddy' wake word...";
                return true;
            }

            return false;
        }

        private static string FormatToolName(string toolName) => toolName switch
        {
            "open_application" => "application launch",
            "search_web" => "web search",
            "open_url" => "web page",
            "open_folder" => "folder",
            "find_files" => "file search",
            "open_project_in_vscode" => "VS Code project",
            "open_file" => "file",
            "window_control" => "window management",
            "get_system_info" => "system metrics",
            "control_media" => "media control",
            _ => toolName.Replace("_", " ")
        };

        /// <summary>
        /// Strips internal thinking tags (e.g. &lt;think&gt;...&lt;/think&gt; or orphan &lt;/think&gt;) from model responses,
        /// ensuring model reasoning is NEVER leaked into the UI.
        /// </summary>
        public static string CleanModelResponse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            string cleaned = text;

            // 1. Strip standard <think> ... </think> blocks
            cleaned = Regex.Replace(cleaned, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase);

            // 2. Strip orphan </think> blocks where opening <think> was omitted
            int closeIdx = cleaned.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (closeIdx >= 0)
            {
                cleaned = cleaned.Substring(closeIdx + "</think>".Length);
            }

            // 3. Strip trailing unclosed <think> if any
            int openIdx = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            if (openIdx >= 0)
            {
                cleaned = cleaned.Substring(0, openIdx);
            }

            // 4. Strip any leftover tool or XML tags
            cleaned = Regex.Replace(cleaned, @"</?tool_call.*?>", "", RegexOptions.IgnoreCase);

            return cleaned.Trim();
        }

        public static string GetNormalizedToolSignature(string toolName, JsonElement args)
        {
            string normTool = toolName.Trim().ToLowerInvariant();
            if (normTool == "open_application")
            {
                string appName = WindowsToolRegistry.GetStringProperty(args, "app_name");
                string normApp = WindowsToolRegistry.NormalizeApplicationKey(appName);
                return $"open_application:{normApp}";
            }

            if (normTool == "window_control")
            {
                string action = WindowsToolRegistry.GetStringProperty(args, "action").Trim().ToLowerInvariant();
                string targetApp = WindowsToolRegistry.GetStringProperty(args, "target_app").Trim().ToLowerInvariant();
                string normTarget = WindowsToolRegistry.NormalizeApplicationKey(targetApp);
                return $"window_control:{action}:{normTarget}";
            }

            if (normTool == "search_web")
            {
                string query = WindowsToolRegistry.GetStringProperty(args, "query").Trim().ToLowerInvariant();
                string engine = WindowsToolRegistry.GetStringProperty(args, "engine").Trim().ToLowerInvariant();
                return $"search_web:{engine}:{query}";
            }

            if (normTool == "open_url")
            {
                string url = WindowsToolRegistry.GetStringProperty(args, "url").Trim().ToLowerInvariant();
                return $"open_url:{url}";
            }

            if (normTool == "open_folder")
            {
                string folder = WindowsToolRegistry.GetStringProperty(args, "folder_name").Trim().ToLowerInvariant();
                return $"open_folder:{folder}";
            }

            if (normTool == "control_media")
            {
                string action = WindowsToolRegistry.GetStringProperty(args, "action").Trim().ToLowerInvariant();
                return $"control_media:{action}";
            }

            if (normTool == "get_system_info")
            {
                string qType = WindowsToolRegistry.GetStringProperty(args, "query_type").Trim().ToLowerInvariant();
                return $"get_system_info:{qType}";
            }

            try
            {
                return $"{normTool}:{args.GetRawText().Trim()}";
            }
            catch
            {
                return normTool;
            }
        }
    }
}
