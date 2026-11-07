using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class BuddySafetyRegressionTests
    {
        // ══════════════════════════════════════════════════════════════════════
        // BUG 1: Close-App Bug Regression Tests
        // ══════════════════════════════════════════════════════════════════════

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t\n")]
        public void ExecuteConfirmedClose_EmptyOrWhitespace_FailsSafelyAndClosesNothing(string emptyInput)
        {
            var result = WindowsToolRegistry.ExecuteConfirmedClose(emptyInput);

            Assert.False(result.Success);
            Assert.Contains("Cannot close application without a valid application name", result.ResultMessage);
        }

        [Theory]
        [InlineData("svchost")]
        [InlineData("explorer")]
        [InlineData("system")]
        [InlineData("idle")]
        [InlineData("csrss")]
        public void ExecuteConfirmedClose_ProtectedSystemProcesses_AreNeverClosed(string systemProc)
        {
            var result = WindowsToolRegistry.ExecuteConfirmedClose(systemProc);

            Assert.False(result.Success);
        }

        [Fact]
        public void ExecuteConfirmedClose_DoesNotUsePartialMatching()
        {
            // "note" should NOT match "notepad", "window" should NOT match "windowsterminal"
            var candidates = WindowsToolRegistry.GetCandidateProcessNames("note");
            Assert.DoesNotContain("notepad", candidates);
            Assert.Contains("note", candidates);

            var candidatesWindow = WindowsToolRegistry.GetCandidateProcessNames("window");
            Assert.DoesNotContain("windowsterminal", candidatesWindow);
        }

        [Theory]
        [InlineData("notepad.exe", "notepad")]
        [InlineData("Notepad", "notepad")]
        [InlineData("  notepad  ", "notepad")]
        [InlineData("note pad", "notepad")]
        [InlineData("Google Chrome", "chrome")]
        [InlineData("chrome.exe", "chrome")]
        [InlineData("calc.exe", "calc")]
        [InlineData("calculator", "calc")]
        [InlineData("VS Code", "vscode")]
        [InlineData("code.exe", "vscode")]
        public void NormalizeApplicationKey_NormalizesCorrectly(string input, string expected)
        {
            string actual = WindowsToolRegistry.NormalizeApplicationKey(input);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public async Task ExecuteWindowControl_CloseWithEmptyTarget_FailsWithoutRequestingConfirmation()
        {
            using var doc = JsonDocument.Parse("{\"action\": \"close\", \"target_app\": \"   \"}");
            var result = await WindowsToolRegistry.ExecuteToolAsync("window_control", doc.RootElement);

            Assert.False(result.Success);
            Assert.False(result.RequiresConfirmation);
            Assert.Contains("Please specify which application to close", result.ResultMessage);
        }

        [Fact]
        public async Task BuddyBrain_ConfirmationExpiresAfter15Seconds()
        {
            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // Simulate a pending close confirmation initiated 16 seconds ago
            brain.SetPendingConfirmationForTesting("close", "notepad", DateTime.UtcNow.AddSeconds(-16));
            Assert.NotNull(brain.PendingAction);
            Assert.NotNull(brain.PendingConfirmationTime);

            // User says "yes" after expiration
            await brain.ProcessSpeechAsync("yes", p => states.Add(p));

            // Must NOT have executed close; pending confirmation should have been cleared and ignored
            Assert.Null(brain.PendingAction);
            Assert.Null(brain.PendingConfirmationTime);
            Assert.DoesNotContain(states, s => s.State == BrainState.Executing && s.DisplayText.Contains("Closing notepad"));
        }

        [Fact]
        public async Task BuddyBrain_ConfirmationWithin15Seconds_IsAccepted()
        {
            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // Simulate a pending close confirmation initiated 5 seconds ago
            brain.SetPendingConfirmationForTesting("close", "non_existent_dummy_app_xyz", DateTime.UtcNow.AddSeconds(-5));
            Assert.NotNull(brain.PendingAction);

            // User says "yes" within valid window
            await brain.ProcessSpeechAsync("yes", p => states.Add(p));

            // Action was attempted and confirmed (even if process was not running)
            Assert.Null(brain.PendingAction);
            Assert.Contains(states, s => s.State == BrainState.Executing);
            Assert.Contains(states, s => s.State == BrainState.Completed);
        }

        [Fact]
        public void BuddyBrain_ResetHistory_ClearsPendingConfirmation()
        {
            var brain = new BuddyBrain();
            brain.SetPendingConfirmationForTesting("close", "notepad", DateTime.UtcNow);

            Assert.NotNull(brain.PendingAction);
            Assert.NotNull(brain.PendingTarget);
            Assert.NotNull(brain.PendingConfirmationTime);

            brain.ResetHistory();

            Assert.Null(brain.PendingAction);
            Assert.Null(brain.PendingTarget);
            Assert.Null(brain.PendingConfirmationTime);
        }

        [Theory]
        [InlineData("yes")]
        [InlineData("confirm")]
        [InlineData("ok")]
        public async Task BuddyBrain_AffirmativeSpeech_WithoutPendingAction_NeverClosesAnything(string speech)
        {
            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // Ensure no pending action
            brain.ClearPendingConfirmation();

            await brain.ProcessSpeechAsync(speech, p => states.Add(p));

            // Must not execute any confirmed close
            Assert.DoesNotContain(states, s => s.State == BrainState.Executing && s.DisplayText.Contains("Closing"));
        }

        // ══════════════════════════════════════════════════════════════════════
        // BUG 2: Repeated Application Launch Regression Tests
        // ══════════════════════════════════════════════════════════════════════

        [Fact]
        public void GetNormalizedToolSignature_DeduplicatesApplicationCallsIdentically()
        {
            using var doc1 = JsonDocument.Parse("{\"app_name\": \"notepad\"}");
            using var doc2 = JsonDocument.Parse("{\"app_name\": \"Notepad\"}");
            using var doc3 = JsonDocument.Parse("{\"app_name\": \"notepad.exe\"}");
            using var doc4 = JsonDocument.Parse("{\"app_name\": \"  note pad  \"}");

            string sig1 = BuddyBrain.GetNormalizedToolSignature("open_application", doc1.RootElement);
            string sig2 = BuddyBrain.GetNormalizedToolSignature("open_application", doc2.RootElement);
            string sig3 = BuddyBrain.GetNormalizedToolSignature("open_application", doc3.RootElement);
            string sig4 = BuddyBrain.GetNormalizedToolSignature("open_application", doc4.RootElement);

            Assert.Equal("open_application:notepad", sig1);
            Assert.Equal(sig1, sig2);
            Assert.Equal(sig1, sig3);
            Assert.Equal(sig1, sig4);
        }

        [Fact]
        public async Task ExecuteOpenApplication_RejectsEmptyAppName()
        {
            using var doc = JsonDocument.Parse("{\"app_name\": \"   \"}");
            var result = await WindowsToolRegistry.ExecuteToolAsync("open_application", doc.RootElement);

            Assert.False(result.Success);
            Assert.Contains("Application name was not specified", result.ResultMessage);
        }

        [Fact]
        public async Task ExecuteOpenApplication_EnforcesLaunchCooldown()
        {
            WindowsToolRegistry.ResetLaunchCooldowns();

            // First call launches application
            using var doc1 = JsonDocument.Parse("{\"app_name\": \"calc\"}");
            var result1 = await WindowsToolRegistry.ExecuteToolAsync("open_application", doc1.RootElement);
            Assert.True(result1.Success);

            // Immediate second call for calc.exe within 3s must be throttled
            using var doc2 = JsonDocument.Parse("{\"app_name\": \"calc.exe\"}");
            var result2 = await WindowsToolRegistry.ExecuteToolAsync("open_application", doc2.RootElement);

            Assert.True(result2.Success);
            Assert.Contains("just launched", result2.ResultMessage, StringComparison.OrdinalIgnoreCase);

            WindowsToolRegistry.ResetLaunchCooldowns();
        }

        [Fact]
        public async Task WindowsToolRegistry_AutomatedTestsUseMockedAppExecution_NeverLaunchesOrForegroundsRealProcesses()
        {
            bool mockWasCalled = false;
            string? invokedApp = null;

            var prevHandler = WindowsToolRegistry.ApplicationExecutionHandler;
            try
            {
                WindowsToolRegistry.ApplicationExecutionHandler = app =>
                {
                    mockWasCalled = true;
                    invokedApp = app;
                    return new ToolExecutionResult(true, $"Mock launched {app}");
                };

                using var doc = JsonDocument.Parse("{\"app_name\": \"calculator\"}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("open_application", doc.RootElement);

                Assert.True(result.Success);
                Assert.True(mockWasCalled);
                Assert.Equal("calculator", invokedApp);
                Assert.Equal("Mock launched calculator", result.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevHandler;
            }
        }

        [Fact]
        public async Task BuddyBrain_RejectsMalformedToolArgumentsSafely()
        {
            var brain = new BuddyBrain();
            using var malformedDoc = JsonDocument.Parse("\"not an object\"");

            var result = await WindowsToolRegistry.ExecuteToolAsync("open_application", malformedDoc.RootElement);
            Assert.False(result.Success);
            Assert.Contains("not specified", result.ResultMessage);
        }

        [Fact]
        public void GetCandidateProcessNames_ReturnsExactCandidateNames()
        {
            var chromeCandidates = WindowsToolRegistry.GetCandidateProcessNames("Google Chrome");
            Assert.Contains("chrome", chromeCandidates);

            var calcCandidates = WindowsToolRegistry.GetCandidateProcessNames("calc.exe");
            Assert.Contains("calc", calcCandidates);

            var vsCodeCandidates = WindowsToolRegistry.GetCandidateProcessNames("VS Code");
            Assert.Contains("code", vsCodeCandidates);
        }

    }
}
