using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DynamicIsland.App.Controls
{
    public enum AssistantVisualState
    {
        Ready,
        Sleeping,
        Listening,
        Understanding,
        Planning,
        Executing,
        Completed,
        Error,
        RecognitionFailed,
        Dictation,
        AwaitingConfirmation
    }

    public partial class CompanionVoiceDeck : UserControl
    {
#pragma warning disable CS0067
        public event Action? WakeWordToggleRequested;
#pragma warning restore CS0067
        public event Action? StopRequested;
        public event Action<string, string, bool>? OverflowTextChanged;
        public event Action<AssistantVisualState>? VisualStateChanged;

        private bool _wakeWordEnabled = true;
        private bool _isMicMuted;
        private AssistantVisualState _currentState = AssistantVisualState.Ready;
        private string _currentCommandText = "";
        private string _currentResultText = "";

        private Storyboard? _activeEyeStoryboard;
        private DispatcherTimer? _idleBehaviorTimer;
        private readonly Random _idleRandom = new();
        private double _smoothedAudioLevel;
        private int _lastTrickIndex = -1;

        public AssistantVisualState CurrentState => _currentState;

        public CompanionVoiceDeck()
        {
            InitializeComponent();
            IsVisibleChanged += OnIsVisibleChanged;
            SetState(AssistantVisualState.Ready);
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                UpdateEyeAnimations(_currentState);
            }
            else
            {
                StopAllAnimations();
            }
        }

        public void SetEngineTag(string? engineName) { }

        public void SetAudioLevel(double rms)
        {
            if (_currentState != AssistantVisualState.Listening &&
                _currentState != AssistantVisualState.Dictation)
            {
                return;
            }

            double norm = Math.Clamp((rms - 40.0) / 850.0, 0.0, 1.0);
            _smoothedAudioLevel = _smoothedAudioLevel * 0.45 + norm * 0.55;

            // Flow sound bars smoothly with mic level
            double inner = 0.60 + _smoothedAudioLevel * 1.10;
            double mid = 0.68 + _smoothedAudioLevel * 1.25;
            double outer = 0.72 + _smoothedAudioLevel * 0.90;

            LBar0Scale.ScaleY = outer;
            LBar1Scale.ScaleY = mid;
            LBar2Scale.ScaleY = inner;
            LBar3Scale.ScaleY = mid * 0.92;

            RBar0Scale.ScaleY = mid * 0.92;
            RBar1Scale.ScaleY = inner;
            RBar2Scale.ScaleY = mid;
            RBar3Scale.ScaleY = outer;

            // Stretch & bounce eyes smoothly with mic level in Hearing
            if (_currentState == AssistantVisualState.Listening)
            {
                double eyeY = 0.92 + _smoothedAudioLevel * 0.30;
                double eyeX = 0.78 - _smoothedAudioLevel * 0.06;
                LeftEyeScale.ScaleY = eyeY;
                RightEyeScale.ScaleY = eyeY;
                LeftEyeScale.ScaleX = eyeX;
                RightEyeScale.ScaleX = eyeX;
            }
        }

        /// <summary>
        /// Small hop for each completed step while doing an action.
        /// </summary>
        public void TriggerStepHop()
        {
            if (_currentState != AssistantVisualState.Executing || !IsVisible) return;

            var hop = new DoubleAnimationUsingKeyFrames();
            hop.KeyFrames.Add(new EasingDoubleKeyFrame(-4.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            hop.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
            EyesGroupShift.BeginAnimation(TranslateTransform.YProperty, hop);
        }

        /// <summary>
        /// Plays the waking eye pop-open with slight overshoot when opening from the normal pill.
        /// </summary>
        public void PlayWakeOvershoot()
        {
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 };
            LeftEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.10, 0.62, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
            RightEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.10, 0.62, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        }

        /// <summary>
        /// Plays a random short double-click trick (wink, spin, bounce, or happy squint),
        /// never repeating the same trick twice in a row, without changing state or starting listening.
        /// </summary>
        public void PlayDoubleClickTrick()
        {
            if (!IsVisible) return;

            int next = _idleRandom.Next(0, 3);
            if (next >= _lastTrickIndex && _lastTrickIndex >= 0) next = (next + 1) % 4;
            _lastTrickIndex = next;

            switch (next)
            {
                case 0: // Wink
                {
                    double openY = RightEyeScale.ScaleY > 0.2 ? RightEyeScale.ScaleY : 0.62;
                    var wink = new DoubleAnimationUsingKeyFrames();
                    wink.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
                    wink.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210))));
                    wink.KeyFrames.Add(new LinearDoubleKeyFrame(openY, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320))));
                    RightEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, wink);
                    break;
                }
                case 1: // Eye spin
                {
                    var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(400))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
                    };
                    spin.Completed += (_, _) =>
                    {
                        LeftEyeRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                        RightEyeRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                        LeftEyeRotate.Angle = 0;
                        RightEyeRotate.Angle = 0;
                    };
                    LeftEyeRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
                    RightEyeRotate.BeginAnimation(RotateTransform.AngleProperty, spin.Clone());
                    break;
                }
                case 2: // Bounce
                {
                    var bounce = new DoubleAnimationUsingKeyFrames();
                    bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-6.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(230)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
                    bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    EyesGroupShift.BeginAnimation(TranslateTransform.YProperty, bounce);
                    break;
                }
                default: // Happy squint (^ ^ briefly, then back to current state)
                {
                    var prevState = _currentState;
                    AnimateOpacity(LeftEye, 0.0, TimeSpan.FromMilliseconds(100));
                    AnimateOpacity(RightEye, 0.0, TimeSpan.FromMilliseconds(100));
                    AnimateOpacity(LeftDoneArc, 1.0, TimeSpan.FromMilliseconds(100));
                    AnimateOpacity(RightDoneArc, 1.0, TimeSpan.FromMilliseconds(100));

                    var restoreTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
                    restoreTimer.Tick += (_, _) =>
                    {
                        restoreTimer.Stop();
                        if (_currentState == prevState)
                        {
                            ApplyVisualStateGeometry(_currentState, isWaking: false);
                        }
                    };
                    restoreTimer.Start();
                    break;
                }
            }
        }

        public void ClearCaption()
        {
            _currentCommandText = "";
            _currentResultText = "";
            OverflowTextChanged?.Invoke("", "", false);
        }

        public void SetState(AssistantVisualState state, string? commandText = null, string? resultText = null)
        {
            var previousState = _currentState;
            bool stateChanged = previousState != state;
            _currentState = state;

            if (commandText != null) _currentCommandText = CleanCaptionText(commandText);
            if (resultText != null) _currentResultText = CleanCaptionText(resultText);

            if (state is AssistantVisualState.Ready or AssistantVisualState.Sleeping)
            {
                if (commandText == null) _currentCommandText = "";
                if (resultText == null) _currentResultText = "";
                _smoothedAudioLevel = 0;
            }

            StopActionButton.Visibility = state == AssistantVisualState.Executing
                ? Visibility.Visible
                : Visibility.Collapsed;

            bool isWaking = previousState == AssistantVisualState.Sleeping &&
                            state is AssistantVisualState.Listening or AssistantVisualState.Ready;

            ApplyVisualStateGeometry(state, isWaking);
            UpdateEyeAnimations(state);

            if (stateChanged)
            {
                VisualStateChanged?.Invoke(state);
            }

            bool show = !string.IsNullOrWhiteSpace(_currentCommandText) || !string.IsNullOrWhiteSpace(_currentResultText);
            OverflowTextChanged?.Invoke(_currentCommandText, _currentResultText, show);
        }

        public void SetListening(bool isListening)
        {
            if (isListening)
                SetState(AssistantVisualState.Listening, "", "");
            else if (_currentState == AssistantVisualState.Listening)
                SetState(AssistantVisualState.Ready);
        }

        public void SetWakeWordStatus(bool enabled, bool isMuted = false)
        {
            _wakeWordEnabled = enabled;
            _isMicMuted = isMuted;
            LeftDot.Fill = isMuted
                ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                : new SolidColorBrush(Color.FromRgb(0x4A, 0x55, 0x60));
        }

        public void SetMicrophoneMutedExplanation()
        {
            SetState(AssistantVisualState.Error, "", "Microphone is muted");
        }

        public void SetRecognizedText(string text)
        {
            _currentCommandText = CleanCaptionText(text);
            bool show = !string.IsNullOrWhiteSpace(_currentCommandText) || !string.IsNullOrWhiteSpace(_currentResultText);
            OverflowTextChanged?.Invoke(_currentCommandText, _currentResultText, show);
        }

        public void SetPartialText(string text)
        {
            string cleaned = CleanCaptionText(text);
            if (string.IsNullOrWhiteSpace(cleaned)) return;
            _currentCommandText = cleaned;
            OverflowTextChanged?.Invoke(_currentCommandText, _currentResultText, true);
        }

        public void SetExecutionResult(string result, bool success = true)
        {
            var next = success ? AssistantVisualState.Completed : AssistantVisualState.Error;
            SetState(next, null, result);
        }

        private static string CleanCaptionText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string s = text.Trim();
            if (s.Length >= 2 && s.StartsWith('"') && s.EndsWith('"'))
                s = s[1..^1].Trim();
            return s;
        }

        private void ApplyVisualStateGeometry(AssistantVisualState state, bool isWaking)
        {
            var morphEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(200);

            bool isDone = state == AssistantVisualState.Completed;
            bool isSleep = state == AssistantVisualState.Sleeping;
            bool isFailed = state is AssistantVisualState.Error or AssistantVisualState.RecognitionFailed;
            bool isHearing = state == AssistantVisualState.Listening;
            bool isReacting = state is AssistantVisualState.Understanding or
                              AssistantVisualState.Planning or
                              AssistantVisualState.Executing or
                              AssistantVisualState.Dictation;

            AnimateOpacity(LeftEye, (isDone || isSleep) ? 0.0 : 1.0, dur);
            AnimateOpacity(RightEye, (isDone || isSleep) ? 0.0 : 1.0, dur);
            AnimateOpacity(LeftDoneArc, isDone ? 1.0 : 0.0, dur);
            AnimateOpacity(RightDoneArc, isDone ? 1.0 : 0.0, dur);
            AnimateOpacity(LeftSleepArc, isSleep ? 1.0 : 0.0, dur);
            AnimateOpacity(RightSleepArc, isSleep ? 1.0 : 0.0, dur);
            AnimateOpacity(ReactLeftBrow, isReacting ? 1.0 : 0.0, dur);
            AnimateOpacity(ReactRightBrow, isReacting ? 1.0 : 0.0, dur);
            AnimateOpacity(LeftBrow, isFailed ? 1.0 : 0.0, dur);
            AnimateOpacity(RightBrow, isFailed ? 1.0 : 0.0, dur);

            AnimateOpacity(LeftSoundBars, isHearing ? 1.0 : 0.0, dur);
            AnimateOpacity(RightSoundBars, isHearing ? 1.0 : 0.0, dur);

            if (!isHearing)
            {
                ResetSoundBars();
            }

            (double lx, double ly, double lAngle, double lOffY, double rx, double ry, double rAngle, double rOffY) = state switch
            {
                AssistantVisualState.Ready => (0.68, 0.62, 0.0, 0.0, 0.68, 0.62, 0.0, 0.0),
                AssistantVisualState.Sleeping => (0.68, 0.14, 0.0, 2.0, 0.68, 0.14, 0.0, 2.0),
                AssistantVisualState.Listening => (0.78, 0.92, 0.0, 0.0, 0.78, 0.92, 0.0, 0.0),
                AssistantVisualState.Understanding or
                AssistantVisualState.Planning or
                AssistantVisualState.Executing or
                AssistantVisualState.Dictation => (0.88, 0.95, 0.0, 0.0, 0.88, 0.95, 0.0, 0.0),
                AssistantVisualState.Completed => (0.85, 0.85, 0.0, 0.0, 0.85, 0.85, 0.0, 0.0),
                AssistantVisualState.Error or
                AssistantVisualState.RecognitionFailed => (0.68, 0.68, 0.0, 2.5, 0.60, 0.56, 0.0, -2.0),
                AssistantVisualState.AwaitingConfirmation => (1.22, 1.04, 0.0, 0.0, 1.22, 1.04, 0.0, 0.0),
                _ => (0.68, 0.62, 0.0, 0.0, 0.68, 0.62, 0.0, 0.0)
            };

            if (isWaking)
            {
                var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 };
                LeftEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.10, ly, TimeSpan.FromMilliseconds(260)) { EasingFunction = popEase });
                RightEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.10, ry, TimeSpan.FromMilliseconds(260)) { EasingFunction = popEase });
            }
            else
            {
                LeftEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(ly, dur) { EasingFunction = morphEase });
                RightEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(ry, dur) { EasingFunction = morphEase });
            }

            LeftEyeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(lx, dur) { EasingFunction = morphEase });
            LeftEyeRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(lAngle, dur) { EasingFunction = morphEase });
            LeftEyeOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(lOffY, dur) { EasingFunction = morphEase });

            RightEyeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(rx, dur) { EasingFunction = morphEase });
            RightEyeRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(rAngle, dur) { EasingFunction = morphEase });
            RightEyeOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rOffY, dur) { EasingFunction = morphEase });
        }

        private void UpdateEyeAnimations(AssistantVisualState state)
        {
            StopAllAnimations();
            if (!IsVisible) return;

            var sb = new Storyboard();

            switch (state)
            {
                case AssistantVisualState.Ready:
                    // Idle: gentle breathing + natural blinks (sometimes double) + glances
                    var idleBreathX = new DoubleAnimation(0.985, 1.03, TimeSpan.FromSeconds(2.2))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    Storyboard.SetTarget(idleBreathX, EyesGroupScale);
                    Storyboard.SetTargetProperty(idleBreathX, new PropertyPath(ScaleTransform.ScaleXProperty));
                    sb.Children.Add(idleBreathX);

                    var idleBreathY = idleBreathX.Clone();
                    Storyboard.SetTarget(idleBreathY, EyesGroupScale);
                    Storyboard.SetTargetProperty(idleBreathY, new PropertyPath(ScaleTransform.ScaleYProperty));
                    sb.Children.Add(idleBreathY);

                    ScheduleNextIdleAction(isReacting: false);
                    break;

                case AssistantVisualState.Sleeping:
                    // Sleep: slow breathing + small floating "z"s
                    var breathX = new DoubleAnimation(0.96, 1.04, TimeSpan.FromSeconds(2.0))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    Storyboard.SetTarget(breathX, EyesGroupScale);
                    Storyboard.SetTargetProperty(breathX, new PropertyPath(ScaleTransform.ScaleXProperty));
                    sb.Children.Add(breathX);

                    var breathY = breathX.Clone();
                    Storyboard.SetTarget(breathY, EyesGroupScale);
                    Storyboard.SetTargetProperty(breathY, new PropertyPath(ScaleTransform.ScaleYProperty));
                    sb.Children.Add(breathY);

                    AddFloatingZAnimation(sb, SleepZ1, SleepZ1Shift, TimeSpan.Zero);
                    AddFloatingZAnimation(sb, SleepZ2, SleepZ2Shift, TimeSpan.FromSeconds(1.1));
                    break;

                case AssistantVisualState.Understanding:
                case AssistantVisualState.Planning:
                    // Reacting: eyes dart left and right + brow movement + occasional blink
                    var dart = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                    dart.KeyFrames.Add(new EasingDoubleKeyFrame(-7.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.28)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    dart.KeyFrames.Add(new EasingDoubleKeyFrame(-7.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.65))));
                    dart.KeyFrames.Add(new EasingDoubleKeyFrame(7.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.95)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    dart.KeyFrames.Add(new EasingDoubleKeyFrame(7.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.30))));
                    dart.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.60)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
                    Storyboard.SetTarget(dart, EyesGroupShift);
                    Storyboard.SetTargetProperty(dart, new PropertyPath(TranslateTransform.XProperty));
                    sb.Children.Add(dart);

                    var browMove = new DoubleAnimation(-1.5, 1.5, TimeSpan.FromSeconds(0.75))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    Storyboard.SetTarget(browMove, ReactLeftBrowOffset);
                    Storyboard.SetTargetProperty(browMove, new PropertyPath(TranslateTransform.YProperty));
                    sb.Children.Add(browMove);

                    var browMoveR = browMove.Clone();
                    Storyboard.SetTarget(browMoveR, ReactRightBrowOffset);
                    Storyboard.SetTargetProperty(browMoveR, new PropertyPath(TranslateTransform.YProperty));
                    sb.Children.Add(browMoveR);

                    ScheduleNextIdleAction(isReacting: true);
                    break;

                case AssistantVisualState.Executing:
                case AssistantVisualState.Dictation:
                    ScheduleNextIdleAction(isReacting: true);
                    return;

                case AssistantVisualState.Completed:
                    // Done: happy bounce
                    var bounceY = new DoubleAnimationUsingKeyFrames();
                    bounceY.KeyFrames.Add(new EasingDoubleKeyFrame(-5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    bounceY.KeyFrames.Add(new EasingDoubleKeyFrame(1.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
                    bounceY.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    Storyboard.SetTarget(bounceY, EyesGroupShift);
                    Storyboard.SetTargetProperty(bounceY, new PropertyPath(TranslateTransform.YProperty));
                    sb.Children.Add(bounceY);

                    var bounceScale = new DoubleAnimationUsingKeyFrames();
                    bounceScale.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                    bounceScale.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300)), new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
                    Storyboard.SetTarget(bounceScale, EyesGroupScale);
                    Storyboard.SetTargetProperty(bounceScale, new PropertyPath(ScaleTransform.ScaleYProperty));
                    sb.Children.Add(bounceScale);
                    break;

                case AssistantVisualState.Error:
                case AssistantVisualState.RecognitionFailed:
                    // Not understand: head shake
                    var shake = new DoubleAnimationUsingKeyFrames();
                    shake.KeyFrames.Add(new EasingDoubleKeyFrame(-5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
                    shake.KeyFrames.Add(new EasingDoubleKeyFrame(5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130))));
                    shake.KeyFrames.Add(new EasingDoubleKeyFrame(-3.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
                    shake.KeyFrames.Add(new EasingDoubleKeyFrame(2.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
                    shake.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(330))));
                    Storyboard.SetTarget(shake, EyesGroupShift);
                    Storyboard.SetTargetProperty(shake, new PropertyPath(TranslateTransform.XProperty));
                    sb.Children.Add(shake);
                    break;

                default:
                    return;
            }

            _activeEyeStoryboard = sb;
            sb.Begin(this, true);
        }

        private static void AddFloatingZAnimation(Storyboard sb, TextBlock zBlock, TranslateTransform shift, TimeSpan beginTime)
        {
            var floatY = new DoubleAnimation(0.0, -13.0, TimeSpan.FromSeconds(2.2))
            {
                BeginTime = beginTime,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(floatY, shift);
            Storyboard.SetTargetProperty(floatY, new PropertyPath(TranslateTransform.YProperty));
            sb.Children.Add(floatY);

            var fade = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = beginTime,
                RepeatBehavior = RepeatBehavior.Forever
            };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.0))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.45))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.2))));
            Storyboard.SetTarget(fade, zBlock);
            Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
            sb.Children.Add(fade);
        }

        private void ScheduleNextIdleAction(bool isReacting)
        {
            _idleBehaviorTimer?.Stop();
            _idleBehaviorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(_idleRandom.Next(1800, 3400))
            };
            _idleBehaviorTimer.Tick += (_, _) =>
            {
                _idleBehaviorTimer?.Stop();
                if (!IsVisible) return;

                bool stillValid = isReacting
                    ? _currentState is AssistantVisualState.Understanding or AssistantVisualState.Planning or AssistantVisualState.Executing or AssistantVisualState.Dictation
                    : _currentState == AssistantVisualState.Ready;

                if (!stillValid) return;

                double openScaleY = isReacting ? 0.95 : 0.62;
                double roll = _idleRandom.NextDouble();

                if (isReacting || roll < 0.65)
                {
                    // Natural blink (sometimes double-blink in Idle)
                    bool doubleBlink = !isReacting && _idleRandom.NextDouble() < 0.35;
                    var blink = new DoubleAnimationUsingKeyFrames();
                    blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
                    blink.KeyFrames.Add(new LinearDoubleKeyFrame(openScaleY, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
                    if (doubleBlink)
                    {
                        blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
                        blink.KeyFrames.Add(new LinearDoubleKeyFrame(openScaleY, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(350))));
                    }
                    LeftEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, blink);
                    RightEyeScale.BeginAnimation(ScaleTransform.ScaleYProperty, blink.Clone());

                    if (isReacting)
                    {
                        var browDip = new DoubleAnimationUsingKeyFrames();
                        browDip.KeyFrames.Add(new EasingDoubleKeyFrame(1.8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75)), new SineEase { EasingMode = EasingMode.EaseOut }));
                        browDip.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                        ReactLeftBrowOffset.BeginAnimation(TranslateTransform.YProperty, browDip);
                        ReactRightBrowOffset.BeginAnimation(TranslateTransform.YProperty, browDip.Clone());
                    }
                }
                else
                {
                    // Glance left or right every few seconds in Idle
                    double dx = _idleRandom.NextDouble() < 0.5 ? -4.5 : 4.5;
                    var glance = new DoubleAnimationUsingKeyFrames();
                    glance.KeyFrames.Add(new EasingDoubleKeyFrame(dx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                    glance.KeyFrames.Add(new EasingDoubleKeyFrame(dx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650))));
                    glance.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(850)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                    EyesGroupShift.BeginAnimation(TranslateTransform.XProperty, glance);
                }

                ScheduleNextIdleAction(isReacting);
            };
            _idleBehaviorTimer.Start();
        }

        private void StopAllAnimations()
        {
            _idleBehaviorTimer?.Stop();
            _idleBehaviorTimer = null;

            if (_activeEyeStoryboard != null)
            {
                _activeEyeStoryboard.Stop(this);
                _activeEyeStoryboard = null;
            }

            EyesGroupShift.BeginAnimation(TranslateTransform.XProperty, null);
            EyesGroupShift.BeginAnimation(TranslateTransform.YProperty, null);
            EyesGroupShift.X = 0;
            EyesGroupShift.Y = 0;
            EyesGroupScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            EyesGroupScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            EyesGroupScale.ScaleX = 1;
            EyesGroupScale.ScaleY = 1;
            ReactLeftBrowOffset.BeginAnimation(TranslateTransform.YProperty, null);
            ReactRightBrowOffset.BeginAnimation(TranslateTransform.YProperty, null);
            ReactLeftBrowOffset.Y = 0;
            ReactRightBrowOffset.Y = 0;

            SleepZ1.BeginAnimation(OpacityProperty, null);
            SleepZ2.BeginAnimation(OpacityProperty, null);
            SleepZ1.Opacity = 0;
            SleepZ2.Opacity = 0;
        }

        private void ResetSoundBars()
        {
            LBar0Scale.ScaleY = 1;
            LBar1Scale.ScaleY = 1;
            LBar2Scale.ScaleY = 1;
            LBar3Scale.ScaleY = 1;
            RBar0Scale.ScaleY = 1;
            RBar1Scale.ScaleY = 1;
            RBar2Scale.ScaleY = 1;
            RBar3Scale.ScaleY = 1;
        }

        private static void AnimateOpacity(UIElement target, double to, TimeSpan duration)
        {
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(to, duration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }

        private void OnStopButtonClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            StopRequested?.Invoke();
        }
    }
}
