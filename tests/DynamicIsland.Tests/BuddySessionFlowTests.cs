using System;
using DynamicIsland.App.Controls;
using DynamicIsland.App.Models;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class BuddySessionFlowTests
    {
        [Fact]
        public void VoiceCompanionDimensions_Are200x42WithRadius21()
        {
            var dims = IslandDimensions.ForState(IslandState.VoiceCompanion);
            Assert.Equal(200, dims.Width);
            Assert.Equal(42, dims.Height);
            Assert.Equal(21, dims.CornerRadius);
        }

        [Fact]
        public void SilenceAndSleepTimeouts_Are10sSleepAnd20sClose()
        {
            Assert.Equal(TimeSpan.FromSeconds(10), VoiceEndpointingPolicy.SleepIdleDelay);
            Assert.Equal(TimeSpan.FromSeconds(20), VoiceEndpointingPolicy.DefaultNoSpeechTimeout);
            Assert.Equal(TimeSpan.FromSeconds(20), VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
        }

        [Fact]
        public void SilenceTimeout_DoesNotCountWhileWorkingOrWaitingForAnswer()
        {
            Assert.False(VoiceEndpointingPolicy.ShouldCountSilenceTimeout(isBrainWorking: true, isWaitingForAnswer: false));
            Assert.False(VoiceEndpointingPolicy.ShouldCountSilenceTimeout(isBrainWorking: false, isWaitingForAnswer: true));
            Assert.True(VoiceEndpointingPolicy.ShouldCountSilenceTimeout(isBrainWorking: false, isWaitingForAnswer: false));
        }

        [Fact]
        public void StopDictation_EndsOnlyDictation_NotSessionExit()
        {
            Assert.True(VoiceEndpointingPolicy.IsStopDictationPhrase("stop dictation"));
            Assert.True(VoiceEndpointingPolicy.IsStopDictationPhrase("Stop dictation."));
            Assert.True(VoiceEndpointingPolicy.IsStopDictationPhrase("exit dictation"));
            Assert.False(VoiceEndpointingPolicy.IsSessionExitPhrase("stop dictation"));
        }

        [Theory]
        [InlineData("stop")]
        [InlineData("Stop.")]
        [InlineData("done")]
        [InlineData("hey done")]
        [InlineData("thanks")]
        [InlineData("thank you")]
        [InlineData("done lara")]
        [InlineData("Done Lara.")]
        [InlineData("done laura")]
        [InlineData("done lora")]
        [InlineData("stop buddy")]
        [InlineData("close buddy")]
        public void ExitPhrases_IncludingDoneThanksAndDoneLara_TriggerSessionExit(string phrase)
        {
            Assert.True(VoiceEndpointingPolicy.IsSessionExitPhrase(phrase));
            Assert.False(VoiceEndpointingPolicy.IsStopDictationPhrase(phrase));
        }

        [Theory]
        [InlineData("mark it done")]
        [InlineData("thanks for opening chrome")]
        [InlineData("stop the music")]
        public void ExitPhrases_OnlyMatchWholeSentence(string phrase)
        {
            Assert.False(VoiceEndpointingPolicy.IsSessionExitPhrase(phrase));
        }

        [Theory]
        [InlineData("go to sleep")]
        [InlineData("Go to sleep.")]
        [InlineData("sleep mode")]
        public void ManualSleepPhrases_MatchWholeSentenceOnly(string phrase)
        {
            Assert.True(VoiceEndpointingPolicy.IsManualSleepPhrase(phrase));
            Assert.False(VoiceEndpointingPolicy.IsManualWakePhrase(phrase));
        }

        [Theory]
        [InlineData("wake up")]
        [InlineData("hey wake up")]
        [InlineData("Hey wake up!")]
        public void ManualWakePhrases_MatchWholeSentenceOnly(string phrase)
        {
            Assert.True(VoiceEndpointingPolicy.IsManualWakePhrase(phrase));
            Assert.False(VoiceEndpointingPolicy.IsManualSleepPhrase(phrase));
        }

        [Theory]
        [InlineData("open chrome")]
        [InlineData("volume up")]
        [InlineData("what time is it")]
        public void ShortCompleteCommand_Uses600MsSilence(string transcript)
        {
            Assert.False(VoiceEndpointingPolicy.IsUnfinishedSpeech(transcript));
            var silence = VoiceEndpointingPolicy.ResolveAdaptiveSilenceAfterSpeech(
                transcript, TimeSpan.FromMilliseconds(600));
            Assert.Equal(TimeSpan.FromMilliseconds(600), silence);
        }

        [Theory]
        [InlineData("open chrome and")]
        [InlineData("search youtube then")]
        [InlineData("send a message to")]
        [InlineData("open notepad,")]
        [InlineData("open chrome and search for the weather in")]
        public void LongOrUnfinishedSpeech_Uses1500MsSilence(string transcript)
        {
            Assert.True(VoiceEndpointingPolicy.IsUnfinishedSpeech(transcript));
            var silence = VoiceEndpointingPolicy.ResolveAdaptiveSilenceAfterSpeech(transcript);
            Assert.Equal(TimeSpan.FromMilliseconds(1500), silence);
        }

        [Fact]
        public void LearnedPauseDuration_IsClampedBetween600MsAnd1500Ms()
        {
            VoiceEndpointingPolicy.ResetLearnedPause();
            for (int i = 0; i < 12; i++)
            {
                VoiceEndpointingPolicy.RecordObservedPause(TimeSpan.FromMilliseconds(1300));
            }
            var learned = VoiceEndpointingPolicy.LearnedPauseDuration;
            Assert.InRange(learned.TotalMilliseconds, 600.0, 1500.0);
            Assert.True(learned.TotalMilliseconds > 1000.0);

            VoiceEndpointingPolicy.ResetLearnedPause();
            Assert.Equal(TimeSpan.FromMilliseconds(600), VoiceEndpointingPolicy.LearnedPauseDuration);
        }

        [Fact]
        public void AssistantVisualState_IncludesAllRequiredReference2States()
        {
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Ready));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Sleeping));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Listening));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Understanding));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Planning));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Executing));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Completed));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.Error));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.RecognitionFailed));
            Assert.True(Enum.IsDefined(typeof(AssistantVisualState), AssistantVisualState.AwaitingConfirmation));
        }
    }
}
