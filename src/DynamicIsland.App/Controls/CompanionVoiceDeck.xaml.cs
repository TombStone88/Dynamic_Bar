using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Controls
{
    public enum AssistantVisualState
    {
        Ready,
        Listening,
        Understanding,
        Planning,
        Executing,
        Completed,
        Error,
        RecognitionFailed,
        AwaitingConfirmation,
        Dictation
    }

    public partial class CompanionVoiceDeck : UserControl
    {
        // ── Frozen Brushes ──────────────────────────────────────────────────
        private static readonly SolidColorBrush CyanBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0xF0, 0xFF));
        private static readonly SolidColorBrush PurpleBrush = CreateFrozenBrush(Color.FromRgb(0xA8, 0x55, 0xF7));
        private static readonly SolidColorBrush AmberBrush = CreateFrozenBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        private static readonly SolidColorBrush EmeraldBrush = CreateFrozenBrush(Color.FromRgb(0x10, 0xB9, 0x81));
        private static readonly SolidColorBrush InactiveBrush = CreateFrozenBrush(Color.FromRgb(0x88, 0x88, 0x88));
        private static readonly SolidColorBrush RedBrush = CreateFrozenBrush(Color.FromRgb(0xEF, 0x44, 0x44));

        public event Action? WakeWordToggleRequested;
        public event Action<string?, string?, bool>? OverflowTextChanged;

        private readonly DispatcherTimer _animTimer;
        private readonly Random _random = new();
        private AssistantVisualState _state = AssistantVisualState.Ready;
        private bool _wakeWordEnabled = true;
        private string? _activeEngineTag;

        public void SetEngineTag(string? engineName)
        {
            _activeEngineTag = string.IsNullOrWhiteSpace(engineName) ? null : engineName.Trim().ToUpperInvariant();
        }

        private string WithEngine(string header) =>
            string.IsNullOrEmpty(_activeEngineTag) ? header : $"{header} • {_activeEngineTag}";
        private int _tickCount;

        public AssistantVisualState CurrentState => _state;

        public CompanionVoiceDeck()
        {
            InitializeComponent();

            _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _animTimer.Tick += OnAnimTick;

            IsVisibleChanged += (s, e) => UpdateAnimState();
        }

        public void SetState(AssistantVisualState state, string? commandText = null, string? resultText = null)
        {
            _state = state;

            switch (state)
            {
                case AssistantVisualState.Ready:
                    _activeEngineTag = null;
                    StatusHeader.Text = "READY";
                    StatusHeader.Foreground = CyanBrush;
                    StatusDot.Fill = InactiveBrush;
                    LeftEye.Fill = CyanBrush;
                    RightEye.Fill = CyanBrush;

                    SpeechText.Text = _wakeWordEnabled
                        ? "Press Ctrl+Q or say 'Hey Buddy'"
                        : "Press Ctrl+Q (Wake word muted)";

                    ResultText.Visibility = Visibility.Collapsed;
                    break;

                case AssistantVisualState.Listening:
                    _activeEngineTag = null;
                    StatusHeader.Text = "LISTENING...";
                    StatusHeader.Foreground = CyanBrush;
                    StatusDot.Fill = CyanBrush;
                    LeftEye.Fill = CyanBrush;
                    RightEye.Fill = CyanBrush;

                    SpeechText.Text = string.IsNullOrWhiteSpace(commandText)
                        ? "Say 'Open Chrome', 'Search YouTube'..."
                        : commandText;

                    ResultText.Text = "Ctrl + Q to speak";
                    ResultText.Foreground = InactiveBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.Understanding:
                    StatusHeader.Text = WithEngine("UNDERSTANDING");
                    StatusHeader.Foreground = PurpleBrush;
                    StatusDot.Fill = PurpleBrush;
                    LeftEye.Fill = PurpleBrush;
                    RightEye.Fill = PurpleBrush;

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText.StartsWith("\"") ? commandText : $"\"{commandText}\"";

                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "Processing command..." : resultText;
                    ResultText.Foreground = PurpleBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.Planning:
                    StatusHeader.Text = WithEngine("PLANNING");
                    StatusHeader.Foreground = AmberBrush;
                    StatusDot.Fill = AmberBrush;
                    LeftEye.Fill = AmberBrush;
                    RightEye.Fill = AmberBrush;

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText;

                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "Preparing tool calls..." : resultText;
                    ResultText.Foreground = AmberBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.Executing:
                    StatusHeader.Text = WithEngine("EXECUTING");
                    StatusHeader.Foreground = AmberBrush;
                    StatusDot.Fill = AmberBrush;
                    LeftEye.Fill = AmberBrush;
                    RightEye.Fill = AmberBrush;

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText.StartsWith("\"") ? commandText : $"\"{commandText}\"";

                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "Performing action..." : resultText;
                    ResultText.Foreground = AmberBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.Completed:
                    StatusHeader.Text = WithEngine("COMPLETED");
                    StatusHeader.Foreground = EmeraldBrush;
                    StatusDot.Fill = EmeraldBrush;
                    LeftEye.Fill = EmeraldBrush;
                    RightEye.Fill = EmeraldBrush;

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText.StartsWith("\"") ? commandText : $"\"{commandText}\"";

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText;

                    if (!string.IsNullOrWhiteSpace(resultText))
                    {
                        ResultText.Text = resultText;
                        ResultText.Foreground = EmeraldBrush;
                        ResultText.Visibility = Visibility.Visible;
                    }
                    break;

                case AssistantVisualState.Error:
                    StatusHeader.Text = "ERROR";
                    StatusHeader.Foreground = RedBrush;
                    StatusDot.Fill = RedBrush;
                    LeftEye.Fill = RedBrush;
                    RightEye.Fill = RedBrush;

                    if (!string.IsNullOrWhiteSpace(commandText))
                        SpeechText.Text = commandText;

                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "An error occurred." : resultText;
                    ResultText.Foreground = RedBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.RecognitionFailed:
                    StatusHeader.Text = "NOT RECOGNIZED";
                    StatusHeader.Foreground = RedBrush;
                    StatusDot.Fill = RedBrush;
                    LeftEye.Fill = RedBrush;
                    RightEye.Fill = RedBrush;

                    SpeechText.Text = string.IsNullOrWhiteSpace(commandText) ? "Didn't understand" : commandText;
                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "Please repeat or press Ctrl+Q" : resultText;
                    ResultText.Foreground = RedBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.AwaitingConfirmation:
                    StatusHeader.Text = "CONFIRMATION NEEDED";
                    StatusHeader.Foreground = AmberBrush;
                    StatusDot.Fill = AmberBrush;
                    LeftEye.Fill = AmberBrush;
                    RightEye.Fill = AmberBrush;

                    SpeechText.Text = commandText ?? "Proceed with action?";
                    ResultText.Text = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.";
                    ResultText.Foreground = AmberBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;

                case AssistantVisualState.Dictation:
                    StatusHeader.Text = "DICTATION MODE";
                    StatusHeader.Foreground = PurpleBrush;
                    StatusDot.Fill = PurpleBrush;
                    LeftEye.Fill = PurpleBrush;
                    RightEye.Fill = PurpleBrush;

                    SpeechText.Text = string.IsNullOrWhiteSpace(commandText) ? "Listening... say 'stop dictation' to finish" : commandText;
                    ResultText.Text = string.IsNullOrWhiteSpace(resultText) ? "Typing into active window" : resultText;
                    ResultText.Foreground = PurpleBrush;
                    ResultText.Visibility = Visibility.Visible;
                    break;
            }

            UpdateAnimState();

            if (state is AssistantVisualState.Ready or AssistantVisualState.Listening)
            {
                OverflowTextChanged?.Invoke(null, null, false);
            }
            else
            {
                string? activeSpeech = SpeechText.Text;
                string? activeResult = ResultText.Visibility == Visibility.Visible ? ResultText.Text : null;
                bool showOverflow = VoiceEndpointingPolicy.ShouldShowOverflowBubble(activeSpeech, activeResult);
                OverflowTextChanged?.Invoke(activeSpeech, activeResult, showOverflow);
            }
        }

        public void SetListening(bool isListening)
        {
            SetState(isListening ? AssistantVisualState.Listening : AssistantVisualState.Ready);
        }

        public void SetWakeWordStatus(bool enabled, bool isMuted = false)
        {
            _wakeWordEnabled = enabled;

            if (isMuted)
            {
                WakeWordDot.Fill = RedBrush;
                WakeWordBadgeText.Text = "MIC MUTED";
                WakeWordBadge.Opacity = 0.95;
                WakeWordBadge.ToolTip = "Microphone is muted. Click to unmute.";
            }
            else if (enabled)
            {
                WakeWordDot.Fill = EmeraldBrush;
                WakeWordBadgeText.Text = "HEY BUDDY";
                WakeWordBadge.Opacity = 1.0;
                WakeWordBadge.ToolTip = "Hey Buddy wake-word active. Click to mute.";
            }
            else
            {
                WakeWordDot.Fill = AmberBrush;
                WakeWordBadgeText.Text = "CTRL+Q ONLY";
                WakeWordBadge.Opacity = 0.85;
                WakeWordBadge.ToolTip = "Wake-word muted (Ctrl+Q only). Click to unmute.";
            }

            if (_state == AssistantVisualState.Ready)
            {
                if (isMuted)
                {
                    SpeechText.Text = "Microphone is muted. Click badge to unmute.";
                }
                else
                {
                    SpeechText.Text = enabled
                        ? "Press Ctrl+Q or say 'Hey Buddy'"
                        : "Press Ctrl+Q (Wake word muted)";
                }
            }
        }

        public void SetMicrophoneMutedExplanation()
        {
            _state = AssistantVisualState.Ready;
            StatusHeader.Text = "MIC MUTED";
            StatusHeader.Foreground = RedBrush;
            StatusDot.Fill = RedBrush;
            LeftEye.Fill = InactiveBrush;
            RightEye.Fill = InactiveBrush;
            SpeechText.Text = "Microphone is muted.";
            ResultText.Text = "Click badge or right-click Island to unmute";
            ResultText.Foreground = AmberBrush;
            ResultText.Visibility = Visibility.Visible;
            UpdateAnimState();
            OverflowTextChanged?.Invoke(null, null, false);
        }

        public void SetRecognizedText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            SpeechText.Text = $"\"{text}\"";
        }

        public void SetPartialText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            SpeechText.Text = text;
        }

        public void SetExecutionResult(string result, bool success = true)
        {
            ResultText.Text = result;
            ResultText.Foreground = success ? EmeraldBrush : RedBrush;
            ResultText.Visibility = Visibility.Visible;
        }

        private void OnWakeWordBadgeMouseDown(object sender, MouseButtonEventArgs e)
        {
            WakeWordToggleRequested?.Invoke();
            e.Handled = true;
        }

        private void UpdateAnimState()
        {
            bool shouldAnimate = (_state is AssistantVisualState.Listening or
                                            AssistantVisualState.Understanding or
                                            AssistantVisualState.Planning or
                                            AssistantVisualState.Executing or
                                            AssistantVisualState.AwaitingConfirmation) && IsVisible;

            if (shouldAnimate)
            {
                if (!_animTimer.IsEnabled)
                    _animTimer.Start();
            }
            else
            {
                _animTimer.Stop();
                ResetVisualState();
            }
        }

        private void ResetVisualState()
        {
            Wave1.Height = 4;
            Wave2.Height = 4;
            Wave3.Height = 4;
            Wave4.Height = 4;
            Wave5.Height = 4;
            LeftEye.Height = 3.0;
            RightEye.Height = 3.0;
        }

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void OnAnimTick(object? sender, EventArgs e)
        {
            _tickCount++;

            // Waveform pulse
            if (_state == AssistantVisualState.Listening || _state == AssistantVisualState.AwaitingConfirmation)
            {
                Wave1.Height = _random.Next(5, 16);
                Wave2.Height = _random.Next(8, 22);
                Wave3.Height = _random.Next(10, 24);
                Wave4.Height = _random.Next(8, 20);
                Wave5.Height = _random.Next(4, 14);
            }
            else if (_state is AssistantVisualState.Understanding or AssistantVisualState.Planning or AssistantVisualState.Executing)
            {
                Wave1.Height = _random.Next(4, 12);
                Wave2.Height = _random.Next(6, 16);
                Wave3.Height = _random.Next(8, 18);
                Wave4.Height = _random.Next(6, 16);
                Wave5.Height = _random.Next(4, 12);
            }

            // Puppy blink logic every ~28 ticks
            if (_tickCount % 28 == 0)
            {
                LeftEye.Height = 0.5;
                RightEye.Height = 0.5;
            }
            else if (_tickCount % 28 == 1)
            {
                LeftEye.Height = 3.0;
                RightEye.Height = 3.0;
            }
        }
    }
}
