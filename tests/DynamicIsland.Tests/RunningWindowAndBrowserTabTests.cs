using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DynamicIsland.App.Models;
using DynamicIsland.App.Native;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class RunningWindowAndBrowserTabTests : IDisposable
    {
        public RunningWindowAndBrowserTabTests()
        {
            ResetTestState();
        }

        public void Dispose()
        {
            ResetTestState();
        }

        private static void ResetTestState()
        {
            RunningWindowFinderService.Instance.ResetForTesting();
            BrowserTabService.ResetForTesting();
            User32.KeyCombinationHandler = null;
            WindowsToolRegistry.ConfirmedCloseHandler = app =>
                new ToolExecutionResult(true, $"Closed {app} (mocked).");
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
                new ToolExecutionResult(true, $"{app} opened successfully (mocked).");
        }

        // ────────────────────────────────────────────────────────────────────
        // 1. Running Window Finder - Matching & MRU
        // ────────────────────────────────────────────────────────────────────

        [Fact]
        public void FindMatchingWindows_PrefixMatch_MatchesCorrectWindow()
        {
            // "anti" should match "Antigravity"
            var mockWindows = new List<RunningWindowInfo>
            {
                new()
                {
                    Handle = new IntPtr(1001),
                    Title = "Antigravity Workspace",
                    ProcessName = "antigravity",
                    ProcessId = 1234,
                    ZOrderIndex = 0
                },
                new()
                {
                    Handle = new IntPtr(1002),
                    Title = "Calculator",
                    ProcessName = "calc",
                    ProcessId = 5678,
                    ZOrderIndex = 1
                }
            };

            RunningWindowFinderService.MockWindowsHandler = () => mockWindows;

            var lookup = RunningWindowFinderService.Instance.FindMatchingWindows("anti");

            Assert.Equal(WindowMatchResultType.SingleBestMatch, lookup.ResultType);
            Assert.NotNull(lookup.MatchedWindow);
            Assert.Equal("antigravity", lookup.MatchedWindow.ProcessName);
            Assert.True(lookup.MatchScore >= 0.90);
        }

        [Fact]
        public void FindMatchingWindows_SeveralWindowsOfOneApp_PicksMostRecentlyUsed()
        {
            // Two Chrome windows: lowest ZOrderIndex = 0 is MRU
            var mockWindows = new List<RunningWindowInfo>
            {
                new()
                {
                    Handle = new IntPtr(2001),
                    Title = "GitHub - PR #42",
                    ProcessName = "chrome",
                    ProcessId = 3301,
                    ZOrderIndex = 2 // older window
                },
                new()
                {
                    Handle = new IntPtr(2002),
                    Title = "Google Search",
                    ProcessName = "chrome",
                    ProcessId = 3302,
                    ZOrderIndex = 0 // most recently used
                }
            };

            RunningWindowFinderService.MockWindowsHandler = () => mockWindows;

            var lookup = RunningWindowFinderService.Instance.FindMatchingWindows("chrome");

            Assert.Equal(WindowMatchResultType.SingleBestMatch, lookup.ResultType);
            Assert.NotNull(lookup.MatchedWindow);
            Assert.Equal(new IntPtr(2002), lookup.MatchedWindow.Handle);
            Assert.Equal("Google Search", lookup.MatchedWindow.Title);
        }

        [Fact]
        public void FindMatchingWindows_AmbiguousMatch_AsksClarificationAndOpensNothing()
        {
            // Two different apps with similar scores: "NotesApp" and "NotesReader"
            var mockWindows = new List<RunningWindowInfo>
            {
                new()
                {
                    Handle = new IntPtr(3001),
                    Title = "NotesApp - Document 1",
                    ProcessName = "notesapp",
                    ProcessId = 4001,
                    ZOrderIndex = 0
                },
                new()
                {
                    Handle = new IntPtr(3002),
                    Title = "NotesReader - Document 2",
                    ProcessName = "notesreader",
                    ProcessId = 4002,
                    ZOrderIndex = 1
                }
            };

            RunningWindowFinderService.MockWindowsHandler = () => mockWindows;

            var lookup = RunningWindowFinderService.Instance.FindMatchingWindows("notes");

            Assert.Equal(WindowMatchResultType.AmbiguousMatch, lookup.ResultType);
            Assert.Null(lookup.MatchedWindow);
            Assert.Equal(2, lookup.Candidates.Count);
        }

        [Fact]
        public async Task SwitchToApp_SingleBestMatch_SwitchesToWindow()
        {
            var switched = false;
            RunningWindowInfo? targetWin = null;

            var mockWindows = new List<RunningWindowInfo>
            {
                new()
                {
                    Handle = new IntPtr(4001),
                    Title = "Antigravity Workspace",
                    ProcessName = "antigravity",
                    ProcessId = 9999,
                    ZOrderIndex = 0
                }
            };

            RunningWindowFinderService.MockWindowsHandler = () => mockWindows;
            RunningWindowFinderService.MockSwitchWindowHandler = win =>
            {
                switched = true;
                targetWin = win;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("switch to anti", p => states.Add(p));

            Assert.True(switched);
            Assert.NotNull(targetWin);
            Assert.Equal("antigravity", targetWin.ProcessName);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.Contains("Switched to antigravity"));
        }

        [Fact]
        public async Task SwitchToApp_NotRunning_SaysNotOpenAndDoesNotLaunch()
        {
            var launched = false;
            var switched = false;

            RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo>();
            RunningWindowFinderService.MockSwitchWindowHandler = _ => switched = true;
            WindowsToolRegistry.ApplicationExecutionHandler = _ =>
            {
                launched = true;
                return new ToolExecutionResult(true, "Launched");
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("switch to slack", p => states.Add(p));

            Assert.False(switched);
            Assert.False(launched);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "slack isn't open.");
        }

        [Fact]
        public async Task SwitchToApp_AmbiguousMatch_AsksClarificationInBrain()
        {
            var switched = false;
            var mockWindows = new List<RunningWindowInfo>
            {
                new()
                {
                    Handle = new IntPtr(5001),
                    Title = "NotesApp",
                    ProcessName = "notesapp",
                    ProcessId = 5001,
                    ZOrderIndex = 0
                },
                new()
                {
                    Handle = new IntPtr(5002),
                    Title = "NotesReader",
                    ProcessName = "notesreader",
                    ProcessId = 5002,
                    ZOrderIndex = 1
                }
            };

            RunningWindowFinderService.MockWindowsHandler = () => mockWindows;
            RunningWindowFinderService.MockSwitchWindowHandler = _ => switched = true;

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("focus notes", p => states.Add(p));

            Assert.False(switched);
            Assert.Contains(states, s => s.State == BrainState.AwaitingConfirmation && s.DisplayText.Contains("Did you mean notesapp or notesreader?"));
        }

        // ────────────────────────────────────────────────────────────────────
        // 2. Switch Back / App Toggling
        // ────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task SwitchBack_TogglesBetweenPreviouslyFocusedAndCurrentApp()
        {
            var switchHistory = new List<string>();

            var winA = new RunningWindowInfo
            {
                Handle = new IntPtr(6001),
                Title = "App Alpha",
                ProcessName = "alpha",
                ProcessId = 6001,
                ZOrderIndex = 0
            };

            var winB = new RunningWindowInfo
            {
                Handle = new IntPtr(6002),
                Title = "App Beta",
                ProcessName = "beta",
                ProcessId = 6002,
                ZOrderIndex = 1
            };

            RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { winA, winB };
            RunningWindowFinderService.MockSwitchWindowHandler = win => switchHistory.Add(win.ProcessName);

            // Step 1: Simulate user currently having Alpha in foreground
            RunningWindowInfo? activeFg = winA;
            RunningWindowFinderService.MockForegroundWindowHandler = () => activeFg;

            // Step 2: User switches to Beta -> Alpha should become previously focused window
            RunningWindowFinderService.Instance.SwitchToWindow(winB);
            activeFg = winB;

            // Step 3: User says "switch back" -> should switch back to Alpha
            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();
            await brain.ProcessSpeechAsync("switch back", p => states.Add(p));

            Assert.Contains("alpha", switchHistory);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.Contains("Switched back to alpha"));
        }

        // ────────────────────────────────────────────────────────────────────
        // 3. Close Window & Close This (Confirmation & Graceful WM_CLOSE)
        // ────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task CloseApp_RequiresConfirmation_SendsWMCloseWhenConfirmed()
        {
            WindowsToolRegistry.ConfirmedCloseHandler = null;
            try
            {
                var closedWindowHandle = IntPtr.Zero;

                var win = new RunningWindowInfo
                {
                    Handle = new IntPtr(7001),
                    Title = "Slack - General",
                    ProcessName = "slack",
                    ProcessId = 7001,
                    ZOrderIndex = 0
                };

                RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { win };
                RunningWindowFinderService.MockCloseWindowHandler = w =>
                {
                    closedWindowHandle = w.Handle;
                    return true;
                };

                var brain = new BuddyBrain();
                var states = new List<BrainProgress>();

                // Step 1: Ask to close
                await brain.ProcessSpeechAsync("close slack", p => states.Add(p));

                Assert.Equal(IntPtr.Zero, closedWindowHandle); // Not closed yet
                Assert.Contains(states, s => s.State == BrainState.AwaitingConfirmation && s.RequiresConfirmation);

                // Step 2: Confirm with "yes"
                states.Clear();
                await brain.ProcessSpeechAsync("yes", p => states.Add(p));

                Assert.Equal(new IntPtr(7001), closedWindowHandle); // Gracefully closed via WM_CLOSE
                Assert.Contains(states, s => s.State == BrainState.Completed);
            }
            finally
            {
                WindowsToolRegistry.ConfirmedCloseHandler = app => new ToolExecutionResult(true, $"Closed {app} (mocked).");
            }
        }

        [Fact]
        public async Task CloseThis_ClosesForegroundWindowWithConfirmation()
        {
            WindowsToolRegistry.ConfirmedCloseHandler = null;
            try
            {
                var closedWindowHandle = IntPtr.Zero;

                var fgWin = new RunningWindowInfo
                {
                    Handle = new IntPtr(8001),
                    Title = "Document - WordPad",
                    ProcessName = "wordpad",
                    ProcessId = 8001,
                    ZOrderIndex = 0
                };

                RunningWindowFinderService.MockForegroundWindowHandler = () => fgWin;
                RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { fgWin };
                RunningWindowFinderService.MockCloseWindowHandler = w =>
                {
                    closedWindowHandle = w.Handle;
                    return true;
                };

                var brain = new BuddyBrain();
                var states = new List<BrainProgress>();

                // Step 1: Ask "close this"
                await brain.ProcessSpeechAsync("close this", p => states.Add(p));

                Assert.Equal(IntPtr.Zero, closedWindowHandle);
                Assert.Contains(states, s => s.State == BrainState.AwaitingConfirmation);

                // Step 2: Confirm with "confirm"
                states.Clear();
                await brain.ProcessSpeechAsync("confirm", p => states.Add(p));

                Assert.Equal(new IntPtr(8001), closedWindowHandle);
                Assert.Contains(states, s => s.State == BrainState.Completed);
            }
            finally
            {
                WindowsToolRegistry.ConfirmedCloseHandler = app => new ToolExecutionResult(true, $"Closed {app} (mocked).");
            }
        }

        [Theory]
        [InlineData("explorer")]
        [InlineData("svchost")]
        [InlineData("system")]
        [InlineData("idle")]
        [InlineData("csrss")]
        [InlineData("dwm")]
        public async Task CloseApp_ProtectedProcesses_CannotBeClosed(string proc)
        {
            var closed = false;
            var win = new RunningWindowInfo
            {
                Handle = new IntPtr(9001),
                Title = proc,
                ProcessName = proc,
                ProcessId = 9001,
                ZOrderIndex = 0
            };

            RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { win };
            RunningWindowFinderService.MockCloseWindowHandler = _ =>
            {
                closed = true;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync($"close {proc}", p => states.Add(p));

            Assert.False(closed);
            // Must complete with error/protection message and never ask confirmation
            Assert.DoesNotContain(states, s => s.State == BrainState.AwaitingConfirmation);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.Contains("Cannot close system process"));
        }

        [Fact]
        public async Task CloseApp_WhenWindowStillOpen_SaysAppIsAskingToSave()
        {
            WindowsToolRegistry.ConfirmedCloseHandler = null;
            RunningWindowFinderService.CloseDelayHandler = ms => Task.CompletedTask;
            try
            {
                var win = new RunningWindowInfo
                {
                    Handle = new IntPtr(7777),
                    Title = "Untitled - Notepad",
                    ProcessName = "notepad",
                    ProcessId = 7777,
                    ZOrderIndex = 0
                };

                RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { win };
                // Simulate window remaining open (e.g. asking to save)
                RunningWindowFinderService.MockCloseWindowHandler = _ => false;

                var brain = new BuddyBrain();
                var states = new List<BrainProgress>();

                await brain.ProcessSpeechAsync("close notepad", p => states.Add(p));
                states.Clear();
                await brain.ProcessSpeechAsync("yes", p => states.Add(p));

                Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "notepad is asking to save");
            }
            finally
            {
                WindowsToolRegistry.ConfirmedCloseHandler = app => new ToolExecutionResult(true, $"Closed {app} (mocked).");
                RunningWindowFinderService.CloseDelayHandler = null;
            }
        }

        [Fact]
        public async Task CloseApp_WhenWindowClosed_SaysClosed()
        {
            WindowsToolRegistry.ConfirmedCloseHandler = null;
            RunningWindowFinderService.CloseDelayHandler = ms => Task.CompletedTask;
            try
            {
                var win = new RunningWindowInfo
                {
                    Handle = new IntPtr(7778),
                    Title = "Calculator",
                    ProcessName = "calculator",
                    ProcessId = 7778,
                    ZOrderIndex = 0
                };

                RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { win };
                RunningWindowFinderService.MockCloseWindowHandler = _ => true;

                var brain = new BuddyBrain();
                var states = new List<BrainProgress>();

                await brain.ProcessSpeechAsync("close calculator", p => states.Add(p));
                states.Clear();
                await brain.ProcessSpeechAsync("yes", p => states.Add(p));

                Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Closed");
            }
            finally
            {
                WindowsToolRegistry.ConfirmedCloseHandler = app => new ToolExecutionResult(true, $"Closed {app} (mocked).");
                RunningWindowFinderService.CloseDelayHandler = null;
            }
        }

        [Fact]
        public async Task CloseApp_BuddyProcessItself_CannotBeClosed()
        {
            var myPid = (uint)Environment.ProcessId;
            var myProc = Process.GetCurrentProcess().ProcessName;

            var win = new RunningWindowInfo
            {
                Handle = new IntPtr(9999),
                Title = "Buddy",
                ProcessName = myProc,
                ProcessId = myPid,
                ZOrderIndex = 0
            };

            RunningWindowFinderService.MockWindowsHandler = () => new List<RunningWindowInfo> { win };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync($"close {myProc}", p => states.Add(p));

            Assert.DoesNotContain(states, s => s.State == BrainState.AwaitingConfirmation);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.Contains($"Cannot close system process {myProc}"));
        }

        // ────────────────────────────────────────────────────────────────────
        // 4. Browser Tab Commands & Shortcuts
        // ────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("new tab", new ushort[] { User32.VK_CONTROL, User32.VK_T })]
        [InlineData("close tab", new ushort[] { User32.VK_CONTROL, User32.VK_W })]
        [InlineData("reopen tab", new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_T })]
        [InlineData("next tab", new ushort[] { User32.VK_CONTROL, User32.VK_TAB })]
        [InlineData("previous tab", new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_TAB })]
        [InlineData("tab 3", new ushort[] { User32.VK_CONTROL, User32.VK_3 })]
        [InlineData("tab 1", new ushort[] { User32.VK_CONTROL, User32.VK_1 })]
        [InlineData("new window", new ushort[] { User32.VK_CONTROL, User32.VK_N })]
        [InlineData("incognito", new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_N })]
        [InlineData("refresh", new ushort[] { User32.VK_F5 })]
        [InlineData("go back", new ushort[] { User32.VK_MENU, User32.VK_LEFT })]
        [InlineData("go forward", new ushort[] { User32.VK_MENU, User32.VK_RIGHT })]
        public void BrowserTab_WhenBrowserInFront_SendsCorrectKeyCombination(string command, ushort[] expectedKeys)
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "chrome";

            ushort[]? sentKeys = null;
            User32.KeyCombinationHandler = keys => sentKeys = keys;

            bool isCmd = BrowserTabService.TryExecuteBrowserCommand(command, out bool wasHandled, out string message, out string shortcut);

            Assert.True(isCmd);
            Assert.True(wasHandled);
            Assert.NotNull(sentKeys);
            Assert.Equal(expectedKeys, sentKeys);
        }

        [Fact]
        public void BrowserTab_FirefoxIncognito_UsesCtrlShiftP()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "firefox";

            ushort[]? sentKeys = null;
            User32.KeyCombinationHandler = keys => sentKeys = keys;

            bool isCmd = BrowserTabService.TryExecuteBrowserCommand("private window", out bool wasHandled, out string message, out string shortcut);

            Assert.True(isCmd);
            Assert.True(wasHandled);
            Assert.NotNull(sentKeys);
            Assert.Equal(new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_P }, sentKeys);
        }

        [Theory]
        [InlineData("new tab")]
        [InlineData("close tab")]
        [InlineData("next tab")]
        [InlineData("refresh")]
        public async Task BrowserTab_WhenNonBrowserInFront_ReportsBrowserNotInFront(string command)
        {
            // Foreground window is Notepad, NOT a browser
            BrowserTabService.ForegroundBrowserProcessHandler = () => null;

            ushort[]? sentKeys = null;
            User32.KeyCombinationHandler = keys => sentKeys = keys;

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync(command, p => states.Add(p));

            Assert.Null(sentKeys); // No shortcut keys sent!
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.StartsWith("A browser isn't in front"));
        }

        [Fact]
        public async Task BrowserTab_CloseTab_DoesNotRequireConfirmation()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "msedge";

            ushort[]? sentKeys = null;
            User32.KeyCombinationHandler = keys => sentKeys = keys;

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("close tab", p => states.Add(p));

            Assert.NotNull(sentKeys);
            Assert.Equal(new ushort[] { User32.VK_CONTROL, User32.VK_W }, sentKeys);
            // No confirmation prompt for "close tab"
            Assert.DoesNotContain(states, s => s.State == BrainState.AwaitingConfirmation);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Done");
        }

        [Fact]
        public async Task BrowserTab_WhenSendInputAcceptsAllEvents_SaysDone()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "chrome";
            User32.KeyCombinationResultHandler = keys => ((uint)(keys.Length * 2), 0);

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("new tab", p => states.Add(p));

            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Done");
        }

        [Fact]
        public async Task BrowserTab_WhenBrowserProcessElevated_SaysBrowserRunningAsAdministrator()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "chrome";
            BrowserTabService.IsBrowserElevatedHandler = () => true;

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("new tab", p => states.Add(p));

            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Browser is running as administrator, can't send keys");
        }

        [Fact]
        public async Task BrowserTab_WhenSendInputFails_DoesNotSayDone()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "chrome";
            // Simulate SendInput failure (returns 0 events sent)
            User32.KeyCombinationResultHandler = keys => (0, 5);

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("close tab", p => states.Add(p));

            Assert.DoesNotContain(states, s => s.State == BrainState.Completed && s.ResultText == "Done");
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Failed to send keys to browser.");
        }

        // ────────────────────────────────────────────────────────────────────
        // 5. Logging to debug_log.csv
        // ────────────────────────────────────────────────────────────────────

        [Fact]
        public void DebugCsvLogging_AppendsRecordWithExpectedColumns()
        {
            string csvPath = Path.GetFullPath("debug_log.csv");
            long initialLength = File.Exists(csvPath) ? new FileInfo(csvPath).Length : 0;

            BuddyDiagnostics.LogDebugCsv("switch to antigravity", "switch to antigravity", "switch_window", "antigravity", "antigravity", 0.95);

            Assert.True(File.Exists(csvPath));
            var newLength = new FileInfo(csvPath).Length;
            Assert.True(newLength > initialLength);

            var lastLine = File.ReadLines(csvPath).Last();
            Assert.Contains("switch_window", lastLine);
            Assert.Contains("antigravity", lastLine);
            Assert.Contains("0.95", lastLine);
        }
    }
}
