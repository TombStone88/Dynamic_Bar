using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DynamicIsland.App.Models;
using DynamicIsland.App.Native;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class DictationModeTests : IDisposable
    {
        public DictationModeTests()
        {
            ResetTestState();
        }

        public void Dispose()
        {
            ResetTestState();
        }

        private static void ResetTestState()
        {
            DictationService.Instance.ResetForTesting();
            RunningWindowFinderService.Instance.ResetForTesting();
            User32.UnicodeStringHandler = null;
        }

        [Fact]
        public void DictationService_StartAndStop_TogglesStateCorrectly()
        {
            var targetHwnd = new IntPtr(12345);
            Assert.False(DictationService.Instance.IsActive);
            Assert.Equal(IntPtr.Zero, DictationService.Instance.TargetWindowHandle);

            DictationService.Instance.Start(targetHwnd);
            Assert.True(DictationService.Instance.IsActive);
            Assert.Equal(targetHwnd, DictationService.Instance.TargetWindowHandle);

            DictationService.Instance.Stop();
            Assert.False(DictationService.Instance.IsActive);
            Assert.Equal(IntPtr.Zero, DictationService.Instance.TargetWindowHandle);
        }

        [Fact]
        public void DictationService_StartAndStop_LogsReasonToDebugCsv()
        {
            string csvPath = System.IO.Path.GetFullPath("debug_log.csv");
            var targetHwnd = new IntPtr(54321);

            DictationService.Instance.Start(targetHwnd, "unit_test_start");
            DictationService.Instance.Stop("unit_test_stop");

            Assert.True(System.IO.File.Exists(csvPath));
            string[] lines = System.IO.File.ReadAllLines(csvPath);
            Assert.Contains(lines, l => l.Contains("dictation_on") && l.Contains("unit_test_start"));
            Assert.Contains(lines, l => l.Contains("dictation_off") && l.Contains("unit_test_stop"));
        }

        [Fact]
        public void FormatUtterance_WrapsLowConfidenceWords_InDoubleSquareBrackets()
        {
            // Named constant DictationLowConfidenceThreshold is 0.5
            Assert.Equal(0.5, DictationService.DictationLowConfidenceThreshold);
            DictationService.DictationMarkLowConfidence = true;

            var words = new List<WhisperWordInfo>
            {
                new() { Word = "open", Probability = 0.95 },
                new() { Word = " chrome", Probability = 0.42 }, // below 0.5
                new() { Word = " today", Probability = 0.88 }
            };

            string formatted = DictationService.FormatUtterance("open chrome today", words);

            Assert.Equal("open [[chrome]] today", formatted);
        }

        [Fact]
        public void FormatUtterance_WithPunctuation_WrapsWordOnly()
        {
            DictationService.DictationMarkLowConfidence = true;

            var words = new List<WhisperWordInfo>
            {
                new() { Word = "search", Probability = 0.90 },
                new() { Word = " youtube,", Probability = 0.35 } // below 0.5 with comma
            };

            string formatted = DictationService.FormatUtterance("search youtube,", words);

            Assert.Equal("search [[youtube]],", formatted);
        }

        [Fact]
        public void FormatUtterance_WhenMarkLowConfidenceDisabled_DoesNotWrap()
        {
            DictationService.DictationMarkLowConfidence = false;

            var words = new List<WhisperWordInfo>
            {
                new() { Word = "open", Probability = 0.95 },
                new() { Word = " chrome", Probability = 0.30 }
            };

            string formatted = DictationService.FormatUtterance("open chrome", words);

            Assert.Equal("open chrome", formatted);
        }

        [Fact]
        public async Task TypeUtteranceAsync_RefocusesTargetWindowAndSendsUnicode()
        {
            var targetHwnd = new IntPtr(9999);
            DictationService.Instance.Start(targetHwnd);

            IntPtr focusedWindow = IntPtr.Zero;
            bool delayCalled = false;
            string? typedText = null;

            DictationService.FocusWindowHandler = hwnd => focusedWindow = hwnd;
            DictationService.DelayHandler = () =>
            {
                delayCalled = true;
                return Task.CompletedTask;
            };
            User32.UnicodeStringHandler = text => typedText = text;

            // Space added after utterance
            string textToType = "hello world ";
            uint sent = await DictationService.Instance.TypeUtteranceAsync(textToType);

            Assert.Equal(targetHwnd, focusedWindow);
            Assert.True(delayCalled);
            Assert.Equal("hello world ", typedText);
            Assert.True(sent > 0);

            // Verify logging to debug_log.csv
            string csvPath = System.IO.Path.GetFullPath("debug_log.csv");
            Assert.True(System.IO.File.Exists(csvPath));
            string[] lines = System.IO.File.ReadAllLines(csvPath);
            Assert.Contains(lines, l => l.Contains("dictation_typed") && l.Contains("target_hwnd:9999"));
        }

        [Fact]
        public void InputStruct_SizeIs40BytesOn64Bit()
        {
            if (IntPtr.Size == 8)
            {
                Assert.Equal(40, System.Runtime.InteropServices.Marshal.SizeOf<User32.INPUT>());
            }
        }

        [Fact]
        public void ShowWindow_WhenDictationActive_BlocksMinimizeAndLogs()
        {
            var targetHwnd = new IntPtr(7777);
            DictationService.Instance.Start(targetHwnd);

            bool res = User32.ShowWindow(targetHwnd, User32.SW_MINIMIZE);
            Assert.False(res); // Blocked during dictation

            string csvPath = System.IO.Path.GetFullPath("debug_log.csv");
            Assert.True(System.IO.File.Exists(csvPath));
            string[] lines = System.IO.File.ReadAllLines(csvPath);
            Assert.Contains(lines, l => l.Contains("window_minimized") && l.Contains("7777"));
        }

        [Fact]
        public async Task BuddyBrain_StartAndStopDictation_DeterministicCommands()
        {
            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // Start dictation command
            await brain.ProcessSpeechAsync("start dictation", p => states.Add(p));

            Assert.True(DictationService.Instance.IsActive);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Dictation mode started");

            // Stop dictation command
            states.Clear();
            await brain.ProcessSpeechAsync("stop dictation", p => states.Add(p));

            Assert.False(DictationService.Instance.IsActive);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText == "Dictation mode stopped");
        }
    }
}
