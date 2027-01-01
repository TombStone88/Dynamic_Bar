using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using DynamicIsland.App.Controls;
using DynamicIsland.App.Models;
using DynamicIsland.App.Native;
using DynamicIsland.App.Services;

namespace DynamicIsland.App
{
    public partial class MainWindow : Window
    {
        // ── Services ──────────────────────────────────────────
        private WindowManager _windowManager = null!;
        private MediaManager _mediaManager = null!;
        private AudioCaptureService _audioCaptureService = null!;
        private VoiceEngine _voiceEngine = null!;
        private OpenWakeWordEngine _wakeWordEngine = null!;
        private GameDetector _gameDetector = null!;
        private PerformanceMonitor _perfMonitor = null!;
        private SettingsService _settingsService = null!;
        private BuddyBrain _buddyBrain = null!;

        // ── Auto-Hide & Inactivity State ──────────────────────
        private DispatcherTimer _autoHideTimer = null!;
        private bool _isIslandHidden;
        private bool _suppressHoverDwell;

        // ── Buddy Assistant State ─────────────────────────────
        private DispatcherTimer? _assistantCollapseTimer;
        private DispatcherTimer? _captionFadeTimer;
        private SystemAlertMonitorService? _alertMonitor;
        private readonly Queue<string> _pendingQuietAlerts = new();
        private IntPtr _foregroundWinEventHook;
        private User32.WinEventDelegate? _foregroundWinEventDelegate;
        private DispatcherTimer? _sleepIdleTimer;
        private DispatcherTimer? _failedReturnTimer;
        private DispatcherTimer? _captionDotsTimer;
        private DispatcherTimer? _statePreviewTimer;
        private DispatcherTimer? _timerCountdownTick;
        private DispatcherTimer? _timerCompletedDismissTimer;
        private bool _isManualSleep;
        private bool _isShowingTimerCompletion;
        private volatile bool _isLlmWarmedUp;
        private volatile bool _isSpeechWarmedUp;
        private int _captionDotCount;
        private volatile bool _isShowingBuddyResult;
        private readonly Stopwatch _speechStopwatch = new();
        private CancellationTokenSource? _activeBrainCts;
        private long _currentVoiceSessionId;
        private volatile bool _isBrainExecuting;
        private int _consecutiveRepeatPrompts;
        private DateTime _lastEscapePressUtc = DateTime.MinValue;
        private string? _lastExecutedToolName;
        private string? _lastExecutedToolArgs;
        private OverlayWindow? _overlayWindow;
        private IntPtr _lastNonBuddyHwnd = IntPtr.Zero;

        // ── State Machine ─────────────────────────────────────
        private IslandState _currentState = IslandState.Resting;
        private IslandState _previousState = IslandState.Resting;
        private bool _isAnimating;
        private IslandState? _pendingState;
        private bool _isGameActive;
        private bool _isMediaPlaying;

        // ── Hover timers for dwell detection ──────────────────
        private DispatcherTimer _hoverDwellTimer = null!;     // 150ms for calendar
        private DispatcherTimer _longHoverTimer = null!;       // 1.5s for voice
        private DispatcherTimer _clockTimer = null!;           // 1s clock update
        private bool _isHovering;
        private DateTime _hoverStartTime;

        // ── Animation durations (matching HTML reference) ─────
        private static readonly Duration ExpandDuration = new(TimeSpan.FromMilliseconds(320));
        private static readonly Duration CollapseDuration = new(TimeSpan.FromMilliseconds(240));
        private static readonly Duration ContentFadeOutDuration = new(TimeSpan.FromMilliseconds(80));
        private static readonly Duration ContentFadeInDuration = new(TimeSpan.FromMilliseconds(220));
        private static readonly TimeSpan ContentFadeInDelay = TimeSpan.FromMilliseconds(50);

        // ── Spring key splines: cubic-bezier(0.16, 1, 0.3, 1) and (0.25, 1, 0.5, 1) ─
        private static readonly KeySpline ExpansionSpline = new(0.16, 1.0, 0.3, 1.0);
        private static readonly KeySpline CollapseSpline = new(0.25, 1.0, 0.5, 1.0);

        // ── Smooth cursor tracking for red gradient ────────────
        private double _currentMouseX = 84;
        private double _currentMouseY = 18;
        private double _targetMouseX = 84;
        private double _targetMouseY = 18;
        private bool _isTrackingActive;

        private VolumeService? _volumeService;
        private IslandState _preVolumeState = IslandState.Resting;

        private LocalSendTransferManager? _transferManager;
        private IslandState _preTransferState = IslandState.Resting;

        private bool IsGlowState(IslandState state) => state == IslandState.ExpandedMusic && _isMediaPlaying;

        // ── Expanded deck page index (0=Calendar, 1=Music) ────
        private int _expandedPageIndex;

        public MainWindow()
        {
            InitializeComponent();

            // Set window position
            Width = WindowManager.MasterWindowWidth;
            Height = WindowManager.MasterWindowHeight;

            Loaded += OnLoaded;
            Closing += OnClosing;
            PreviewKeyDown += OnMainWindowPreviewKeyDown;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            _windowManager = new WindowManager(this);
            _windowManager.Initialize();

            // Register Ctrl+Q hotkey for voice companion
            _windowManager.RegisterVoiceHotkey();

            // Hook WndProc for hotkey messages
            _windowManager.AddHook(WndProc);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Position window
            _windowManager.CenterOnPrimaryMonitor();

            // Load settings
            _settingsService = SettingsService.Instance;

            // Initialize auto-hide inactivity timer
            _autoHideTimer = new DispatcherTimer();
            _autoHideTimer.Tick += OnAutoHideTimerTick;
            UpdateAutoHideInterval();

            // Monitor display resolution changes
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            // Wire mute badge in resting pill
            RestingSlot.MuteBadgeClicked += OnMuteBadgeClicked;

            // Initialize hover dwell timers
            _hoverDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _hoverDwellTimer.Tick += OnHoverDwellElapsed;

            _longHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _longHoverTimer.Tick += OnLongHoverElapsed;

            // Clock timer — updates every second
            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clockTimer.Tick += (s, args) => RestingSlot.UpdateClock();
            _clockTimer.Start();
            RestingSlot.UpdateClock();

            // Hook mouse events on the island shell
            IslandShell.MouseEnter += OnIslandMouseEnter;
            IslandShell.MouseLeave += OnIslandMouseLeave;
            IslandShell.MouseLeftButtonDown += OnIslandClick;

            // Wire up calendar/music deck pagination
            CalendarSlot.PageRequested += OnPageRequested;
            ExpandedMusicSlot.PageRequested += OnPageRequested;

            // Wire up volume service & HUD
            _volumeService = new VolumeService();
            _volumeService.VolumeChanged += OnSystemVolumeChanged;
            VolumeSlot.DismissRequested += OnVolumeHudDismissRequested;

            // Wire up LocalSend file transfer deck
            FileTransferSlot.DismissRequested += OnFileTransferDismissRequested;

            // Wire media controls
            ExpandedMusicSlot.PlayPauseRequested += OnPlayPauseRequested;
            ExpandedMusicSlot.SkipNextRequested += OnSkipNextRequested;
            ExpandedMusicSlot.SkipPreviousRequested += OnSkipPreviousRequested;
            ExpandedMusicSlot.SeekRequested += async (pos) =>
            {
                if (_mediaManager != null)
                    await _mediaManager.SeekTo(pos);
            };
            CompactMusicSlot.Clicked += () => TransitionTo(IslandState.ExpandedMusic);

            // Initialize services
            InitializeServicesAsync();

            // Start in configured visibility state
            if (_settingsService.Settings.VisibilityMode == IslandVisibilityMode.SmartAutoHide)
            {
                ResetAutoHideTimer();
            }
            else if (_settingsService.Settings.VisibilityMode == IslandVisibilityMode.Hidden)
            {
                HideIsland();
            }
        }

        private async void InitializeServicesAsync()
        {
            try
            {
                // Media Manager
                _mediaManager = new MediaManager();
                _mediaManager.MediaChanged += OnMediaChanged;
                _mediaManager.PlaybackStateChanged += OnPlaybackStateChanged;
                _mediaManager.TimelineUpdated += OnTimelineUpdated;
                await _mediaManager.InitializeAsync();

                // Audio Capture Coordinator (single microphone session)
                _audioCaptureService = new AudioCaptureService();

                // Voice Engine (Faster-Whisper primary with Vosk fallback)
                _voiceEngine = new VoiceEngine();
                _voiceEngine.SpeechRecognized += OnSpeechRecognized;
                _voiceEngine.PartialResult += OnPartialResult;
                _voiceEngine.ListeningStateChanged += OnListeningStateChanged;
                _voiceEngine.SpeechDetected += OnVoiceSpeechDetected;
                _voiceEngine.VoiceActivityDetected += OnVoiceSpeechDetected;
                _voiceEngine.NoSpeechTimedOut += OnVoiceNoSpeechTimedOut;
                _voiceEngine.WhisperTimeoutOccurred += OnWhisperTimeoutOccurred;

                // Pre-warm Faster-Whisper sidecar + Ollama LLM asynchronously
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _voiceEngine.InitializeAsync().ConfigureAwait(false);
                        _isSpeechWarmedUp = true;
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"VoiceEngine pre-warm warning: {ex.Message}");
                    }
                });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (_buddyBrain?.IntelligenceProvider is DynamicIsland.App.Intelligence.Providers.OllamaProvider ollama)
                        {
                            _isLlmWarmedUp = await ollama.WarmUpAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            _isLlmWarmedUp = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"LLM pre-warm warning: {ex.Message}");
                    }
                });

                // OpenWakeWord Engine (lightweight idle wake word detection)
                _wakeWordEngine = new OpenWakeWordEngine();
                _wakeWordEngine.WakeWordDetected += OnWakeWordDetected;
                TranscriptOverflowPopup.Opened += (s, e) => CenterTranscriptPopup();
                OverflowBorder.SizeChanged += (s, e) => CenterTranscriptPopup();
                IslandShell.SizeChanged += (s, e) => CenterTranscriptPopup();
                VoiceSlot.WakeWordToggleRequested += OnWakeWordToggleRequested;
                VoiceSlot.StopRequested += () => CancelActiveBrainAndOverlay("Stop button clicked");
                VoiceSlot.OverflowTextChanged += OnVoiceOverflowTextChanged;
                VoiceSlot.VisualStateChanged += OnVoiceVisualStateChanged;

                // Wire audio streaming to engines
                _audioCaptureService.WakeWordDataAvailable += (buf, len) => _wakeWordEngine.FeedAudio(buf, len);
                _audioCaptureService.SpeechDataAvailable += (buf, len) =>
                {
                    _voiceEngine.FeedAudio(buf, len);
                    if (_currentState == IslandState.VoiceCompanion && _voiceEngine.IsListening && len >= 2)
                    {
                        double sumSq = 0;
                        int samples = len / 2;
                        for (int i = 0; i < samples; i++)
                        {
                            short s = (short)(buf[i * 2] | (buf[i * 2 + 1] << 8));
                            sumSq += (double)s * s;
                        }
                        double rms = Math.Sqrt(sumSq / samples);
                        _ = Dispatcher.BeginInvoke(() => VoiceSlot.SetAudioLevel(rms));
                    }
                };

                // Buddy Brain coordinator & Screen Guidance Overlay
                _buddyBrain = new BuddyBrain();
                _buddyBrain.ToolExecuted += (toolName, toolArgs, _) =>
                {
                    _lastExecutedToolName = toolName;
                    _lastExecutedToolArgs = toolArgs;
                };
                _overlayWindow = new OverlayWindow();
                FocusTimerService.Instance.TimerCompleted += OnFocusTimerCompleted;
                FocusTimerService.Instance.TimerStarted += OnFocusTimerStarted;
                FocusTimerService.Instance.TimerCancelled += OnFocusTimerCancelled;
                TimerSlot.CancelOrDismissRequested += OnTimerSlotCancelOrDismiss;

                // Resume 1s countdown immediately if a persisted timer/reminder survived restart
                var initialTimer = FocusTimerService.Instance.GetStatus();
                if (initialTimer.IsActive)
                {
                    StartTimerCountdownLoop();
                    TimerSlot.UpdateCountdown(initialTimer);
                    TransitionTo(IslandState.TimerDeck);
                }

                // Initialize installed application index in background (cached for instant lookup)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await InstalledAppFinderService.Instance.InitializeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"InstalledAppFinder background init error: {ex.Message}");
                    }
                });

                WindowsToolRegistry.MicrophoneMuteToggled += OnToolMuteMicrophone;
                WindowsToolRegistry.WakeWordToggled += OnToolWakeWordToggled;
                WindowsToolRegistry.OverlayHighlightRequested += OnOverlayHighlightRequested;
                WindowsToolRegistry.ClearOverlayRequested += OnClearOverlayRequested;
                UiAutomationService.HighlightRequested += (bounds, label) => OnOverlayHighlightRequested(bounds, label);
                UiAutomationService.NumberedCandidatesRequested += items =>
                {
                    _ = Dispatcher.BeginInvoke(() => _overlayWindow?.ShowNumberedBadges(items));
                };

                // Apply persisted microphone & wake-word privacy settings
                ApplyMicrophoneState();

                // Game Detector
                _gameDetector = new GameDetector();
                _gameDetector.GameStateChanged += OnGameStateChanged;
                _gameDetector.Start();

                // Performance Monitor
                _perfMonitor = new PerformanceMonitor();
                _perfMonitor.TelemetryUpdated += OnTelemetryUpdated;

                // LocalSend Transfer Manager (v2.2 offline peer-to-peer sharing)
                _transferManager = LocalSendTransferManager.Instance;
                _transferManager.TransferStarted += OnTransferStarted;
                _transferManager.Start();

                // Event-driven Battery (<=30%) & Browser Download Monitor
                _alertMonitor = new SystemAlertMonitorService();
                _alertMonitor.BatteryLowAlert += OnBatteryLowAlert;
                _alertMonitor.DownloadCompleted += OnDownloadCompletedAlert;
                _alertMonitor.Start();

                // Event-driven Foreground Hook to flush Quiet Mode alerts when leaving fullscreen/games
                _foregroundWinEventDelegate = OnForegroundWindowChangedEvent;
                _foregroundWinEventHook = User32.SetWinEventHook(
                    0x0003, 0x0003, IntPtr.Zero, _foregroundWinEventDelegate, 0, 0, 0x0000);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainWindow] Service initialization error: {ex.Message}");
            }
        }

        // ─────────────────────────────────────────────────────────
        // WNDPROC — Handle hotkey messages
        // ─────────────────────────────────────────────────────────
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == User32.WM_HOTKEY && wParam.ToInt32() == User32.HOTKEY_ID_VOICE)
            {
                if (DictationService.Instance.IsActive)
                {
                    BuddyDiagnostics.Log("MainWindow", "Ctrl+Q pressed while dictation active. Turning dictation off.");
                    DictationService.Instance.Stop("ctrl_q_hotkey");
                    _assistantCollapseTimer?.Stop();
                    _voiceEngine?.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    VoiceSlot.SetState(AssistantVisualState.Ready, "Dictation off", "");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(1.5));
                    handled = true;
                    return IntPtr.Zero;
                }

                if (_isBrainExecuting)
                {
                    CancelActiveBrainAndOverlay("Ctrl+Q kill switch");
                    handled = true;
                    return IntPtr.Zero;
                }

                ActivateBuddy(byWakeWord: false);
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (IsVoiceSessionActive || _currentState == IslandState.VoiceCompanion)
                {
                    CancelActiveBrainAndOverlay("Escape pressed");
                    e.Handled = true;
                    return;
                }
            }
        }

        private void CancelActiveBrainAndOverlay(string reason)
        {
            BuddyDiagnostics.Log("MainWindow", $"Stop triggered ({reason}). Cancelling active session, showing Done briefly, then returning to normal pill.");
            _currentVoiceSessionId++;
            _isBrainExecuting = false;
            _isShowingBuddyResult = false;
            _isManualSleep = false;
            _captionFadeTimer?.Stop();
            _sleepIdleTimer?.Stop();
            _failedReturnTimer?.Stop();
            _captionDotsTimer?.Stop();
            _statePreviewTimer?.Stop();
            _assistantCollapseTimer?.Stop();
            _activeBrainCts?.Cancel();
            _voiceEngine?.CancelActiveSession();
            _audioCaptureService.SetRoute(AudioRoute.None);
            _buddyBrain?.ClearPendingConfirmation();
            _overlayWindow?.ClearHighlight();

            if (_currentState == IslandState.VoiceCompanion)
            {
                VoiceSlot.SetState(AssistantVisualState.Completed, "", "Glad to help you");
                ScheduleStopDoneCollapse(TimeSpan.FromSeconds(1.5));
            }
            else
            {
                TranscriptOverflowPopup.IsOpen = false;
                VoiceSlot.SetState(AssistantVisualState.Ready);
                RearmWakeWordIfEnabled();
                ResetAutoHideTimer();
            }
        }

        private void ScheduleStopDoneCollapse(TimeSpan delay)
        {
            _assistantCollapseTimer?.Stop();
            _assistantCollapseTimer = new DispatcherTimer { Interval = delay };
            _assistantCollapseTimer.Tick += (_, _) =>
            {
                _assistantCollapseTimer.Stop();
                if (_voiceEngine?.IsListening == true || _isBrainExecuting) return;

                VoiceSlot.SetState(AssistantVisualState.Ready);
                if (_currentState == IslandState.VoiceCompanion)
                {
                    TransitionTo(ResolveNormalPillState());
                }

                RearmWakeWordIfEnabled();
                ResetAutoHideTimer();
            };
            _assistantCollapseTimer.Start();
        }

        private void RearmWakeWordIfEnabled()
        {
            if (!_settingsService.Settings.IsMicrophoneMuted && _wakeWordEngine.IsEnabled)
            {
                _audioCaptureService.SetRoute(AudioRoute.WakeWord);
                if (!_audioCaptureService.IsCapturing) _audioCaptureService.Start();
                _wakeWordEngine.Start();
            }
            else
            {
                _audioCaptureService.SetRoute(AudioRoute.None);
                _audioCaptureService.Stop();
            }
        }

        // ─────────────────────────────────────────────────────────
        // MOUSE INTERACTION & CURSOR TRACKING
        // ─────────────────────────────────────────────────────────
        private void OnActivationZoneMouseEnter(object sender, MouseEventArgs e)
        {
            if (_isGameActive) return;

            if (_isIslandHidden)
            {
                RevealIsland(immediate: false);
            }
            ResetAutoHideTimer();
        }

        private void OnActivationZoneMouseLeave(object sender, MouseEventArgs e)
        {
            if (!_isHovering && !IslandShell.IsMouseOver)
            {
                ResetAutoHideTimer();
            }
        }

        private void OnIslandMouseMove(object sender, MouseEventArgs e)
        {
            ResetAutoHideTimer();

            if (!IsGlowState(_currentState)) return;

            var pos = e.GetPosition(IslandShell);
            double w = IslandShell.ActualWidth;
            double h = IslandShell.ActualHeight;
            if (w <= 0 || h <= 0) return;

            _targetMouseX = Math.Clamp(pos.X, 0, w);
            _targetMouseY = Math.Clamp(pos.Y, 0, h);

            EnsureTrackingActive();
        }

        private void OnIslandMouseEnter(object sender, MouseEventArgs e)
        {
            if (_isIslandHidden)
            {
                RevealIsland(immediate: false);
            }

            _isHovering = true;
            _autoHideTimer?.Stop();
            _hoverStartTime = DateTime.Now;

            if (IsGlowState(_currentState))
            {
                var pos = e.GetPosition(IslandShell);
                _targetMouseX = Math.Clamp(pos.X, 0, IslandShell.ActualWidth);
                _targetMouseY = Math.Clamp(pos.Y, 0, IslandShell.ActualHeight);
                EnsureTrackingActive();
            }

            if (!_suppressHoverDwell)
            {
                if (_currentState == IslandState.Resting)
                {
                    _hoverDwellTimer.Start();
                    _longHoverTimer.Start();
                }
                else if (_currentState == IslandState.CompactMusic)
                {
                    _hoverDwellTimer.Start();
                }
            }
        }

        private void OnIslandMouseLeave(object sender, MouseEventArgs e)
        {
            _isHovering = false;
            _suppressHoverDwell = false;
            _hoverDwellTimer.Stop();
            _longHoverTimer.Stop();

            // Smoothly return cursor gradient towards center
            _targetMouseX = IslandShell.ActualWidth / 2.0;
            _targetMouseY = IslandShell.ActualHeight / 2.0;
            EnsureTrackingActive();

            // Collapse expanded states when mouse leaves
            if (_currentState == IslandState.CalendarDeck ||
                _currentState == IslandState.ExpandedMusic)
            {
                // Delay collapse slightly to prevent flickering
                var collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
                collapseTimer.Tick += (s, args) =>
                {
                    collapseTimer.Stop();
                    if (!_isHovering) // Check again in case mouse re-entered
                    {
                        if (_isMediaPlaying)
                            TransitionTo(IslandState.CompactMusic);
                        else
                            TransitionTo(IslandState.Resting);

                        ResetAutoHideTimer();
                    }
                };
                collapseTimer.Start();
            }
            else if (_currentState == IslandState.Resting || _currentState == IslandState.CompactMusic)
            {
                ResetAutoHideTimer();
            }
        }

        private void EnsureTrackingActive()
        {
            if (!_isTrackingActive)
            {
                _isTrackingActive = true;
                CompositionTarget.Rendering += OnCompositionRendering;
            }
        }

        private void OnCompositionRendering(object? sender, EventArgs e)
        {
            double dx = _targetMouseX - _currentMouseX;
            double dy = _targetMouseY - _currentMouseY;

            if (Math.Abs(dx) > 0.1 || Math.Abs(dy) > 0.1)
            {
                // Smooth spring/exponential interpolation (~0.22 per frame)
                _currentMouseX += dx * 0.22;
                _currentMouseY += dy * 0.22;
                UpdateGradients(_currentMouseX, _currentMouseY);
            }
            else
            {
                _currentMouseX = _targetMouseX;
                _currentMouseY = _targetMouseY;
                UpdateGradients(_currentMouseX, _currentMouseY);

                // Stop rendering loop if settled and mouse is not hovering an expanded state
                if (!IslandShell.IsMouseOver || !IsGlowState(_currentState))
                {
                    CompositionTarget.Rendering -= OnCompositionRendering;
                    _isTrackingActive = false;
                }
            }
        }

        private void UpdateGradients(double x, double y)
        {
            var pt = new Point(x, y);
            InnerRedGradientBrush.Center = pt;
            InnerRedGradientBrush.GradientOrigin = pt;

            AmbientRedGlowBrush.Center = pt;
            AmbientRedGlowBrush.GradientOrigin = pt;
        }

        private void OnHoverDwellElapsed(object? sender, EventArgs e)
        {
            _hoverDwellTimer.Stop();
            if (_suppressHoverDwell)
            {
                _suppressHoverDwell = false;
                return;
            }
            if (!_isHovering) return;

            if (_currentState == IslandState.Resting)
            {
                TransitionTo(IslandState.CalendarDeck);
            }
            else if (_currentState == IslandState.CompactMusic)
            {
                TransitionTo(IslandState.ExpandedMusic);
            }
        }

        private void OnLongHoverElapsed(object? sender, EventArgs e)
        {
            _longHoverTimer.Stop();
            if (!_isHovering || _currentState != IslandState.Resting) return;

            // Cancel any pending calendar expansion
            _hoverDwellTimer.Stop();
            ToggleVoiceCompanion();
        }

        private void OnIslandClick(object sender, MouseButtonEventArgs e)
        {
            if (_currentState == IslandState.VoiceCompanion && e.ClickCount == 2)
            {
                VoiceSlot.PlayDoubleClickTrick();
                e.Handled = true;
                return;
            }

            if (_isIslandHidden)
            {
                RevealIsland(immediate: false);
                e.Handled = true;
                return;
            }

            if (_currentState == IslandState.Resting)
            {
                _hoverDwellTimer.Stop();
                TransitionTo(IslandState.CalendarDeck);
            }
            else if (_currentState == IslandState.CompactMusic)
            {
                TransitionTo(IslandState.ExpandedMusic);
            }
        }

        private void OnIslandMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_volumeService == null) return;

            ResetAutoHideTimer();

            int delta = e.Delta > 0 ? 2 : -2;
            int newVol = _volumeService.StepVolume(delta);
            bool isMuted = _volumeService.IsMuted();

            if (_currentState != IslandState.VolumeHud)
            {
                _preVolumeState = _currentState;
                TransitionTo(IslandState.VolumeHud);
            }

            VolumeSlot.UpdateVolume(newVol, isMuted);
            e.Handled = true;
        }

        private void OnVolumeHudDismissRequested()
        {
            Dispatcher.Invoke(() =>
            {
                if (_currentState == IslandState.VolumeHud)
                {
                    IslandState targetState;
                    if (_preVolumeState == IslandState.ExpandedMusic)
                    {
                        // Restore expanded deck only if user is actively hovering over it; otherwise collapse to compact music
                        targetState = (_isHovering || IslandShell.IsMouseOver)
                            ? IslandState.ExpandedMusic
                            : (_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                    }
                    else if (_preVolumeState is IslandState.CompactMusic or IslandState.Resting or IslandState.GamingTelemetry)
                    {
                        targetState = _preVolumeState;
                    }
                    else
                    {
                        targetState = _isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting;
                    }

                    // If media stopped playing, don't return to music states
                    if (!_isMediaPlaying && (targetState == IslandState.CompactMusic || targetState == IslandState.ExpandedMusic))
                    {
                        targetState = IslandState.Resting;
                    }

                    TransitionTo(targetState);
                }
            });
        }

        private void OnFileTransferDismissRequested()
        {
            Dispatcher.Invoke(() =>
            {
                if (_currentState == IslandState.FileTransfer)
                {
                    var targetState = (_preTransferState != IslandState.FileTransfer)
                        ? _preTransferState
                        : (_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                    TransitionTo(targetState);
                }
            });
        }

        private void OnTransferStarted(TransferSession session)
        {
            Dispatcher.Invoke(() =>
            {
                if (IsVoiceSessionActive || _currentState == IslandState.VoiceCompanion) return;
                RevealIsland(immediate: true);
                _autoHideTimer?.Stop();

                if (session.Direction == TransferDirection.Incoming && session.Status == TransferStatus.WaitingForApproval)
                {
                    FileTransferSlot.ShowIncomingPrompt(session);
                }

                if (_currentState != IslandState.FileTransfer)
                {
                    _preTransferState = _currentState;
                    TransitionTo(IslandState.FileTransfer);
                }
            });
        }

        private void OnIslandDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                RevealIsland(immediate: true);
                _autoHideTimer?.Stop();

                if (_currentState != IslandState.FileTransfer)
                {
                    _preTransferState = _currentState;
                    TransitionTo(IslandState.FileTransfer);
                }
                FileTransferSlot.ShowDropTarget();
                e.Handled = true;
            }
        }

        private void OnIslandDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        private void OnIslandDragLeave(object sender, DragEventArgs e)
        {
            if (_currentState == IslandState.FileTransfer && _transferManager?.CurrentSession == null)
            {
                var pos = e.GetPosition(IslandShell);
                if (pos.X < 0 || pos.Y < 0 || pos.X > IslandShell.ActualWidth || pos.Y > IslandShell.ActualHeight)
                {
                    TransitionTo(_preTransferState);
                }
            }
        }

        private void OnIslandDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    if (_currentState != IslandState.FileTransfer)
                    {
                        _preTransferState = _currentState;
                        TransitionTo(IslandState.FileTransfer);
                    }
                    FileTransferSlot.SetDroppedFiles(files);
                }
                e.Handled = true;
            }
        }

        private void OnSystemVolumeChanged(int volumePercent, bool isMuted)
        {
            Dispatcher.Invoke(() =>
            {
                VolumeSlot.UpdateVolume(volumePercent, isMuted);
                if (IsVoiceSessionActive || _currentState == IslandState.VoiceCompanion) return;
                // When system/hardware volume is changed, temporarily show the volume HUD
                if (_currentState != IslandState.VolumeHud)
                {
                    _preVolumeState = _currentState;
                    TransitionTo(IslandState.VolumeHud);
                }
            });
        }

        // ─────────────────────────────────────────────────────────
        // STATE MACHINE — Central transition controller
        // ─────────────────────────────────────────────────────────
        public void TransitionTo(IslandState newState)
        {
            if (_isAnimating)
            {
                _pendingState = newState;
                return;
            }
            if (newState == _currentState) return;

            // Gaming telemetry takes precedence over manual transitions (except voice)
            if (_isGameActive && newState != IslandState.GamingTelemetry &&
                newState != IslandState.VoiceCompanion)
            {
                return;
            }

            _previousState = _currentState;
            _currentState = newState;
            _isAnimating = true;

            if (newState != IslandState.VoiceCompanion)
            {
                TranscriptOverflowPopup.IsOpen = false;
            }

            // Expanded states and temporary HUDs must never auto-hide while active
            if (newState is IslandState.CalendarDeck or IslandState.ExpandedMusic or
                IslandState.VoiceCompanion or IslandState.GamingTelemetry or IslandState.VolumeHud or
                IslandState.FileTransfer or IslandState.TimerDeck)
            {
                _autoHideTimer?.Stop();
                RevealIsland(immediate: true);
            }
            else
            {
                ResetAutoHideTimer();
            }

            // Activate high-frequency timeline updates ONLY when expanded music deck is shown
            _mediaManager?.SetTimelineActive(newState == IslandState.ExpandedMusic);

            var dims = IslandDimensions.ForState(newState);
            AnimateIslandMorph(dims, newState);
        }

        private void AnimateIslandMorph(IslandDimensions target, IslandState newState)
        {
            // Determine if we're expanding or collapsing
            var currentDims = IslandDimensions.ForState(_previousState);
            bool isExpanding = target.Width * target.Height > currentDims.Width * currentDims.Height;
            var duration = isExpanding ? ExpandDuration : CollapseDuration;
            var spline = isExpanding ? ExpansionSpline : CollapseSpline;

            // ── Step 1: Immediately hide all slots other than current and target ──
            var currentSlot = GetSlotForState(_previousState);
            var newSlot = GetSlotForState(newState);

            foreach (var slot in GetAllSlots())
            {
                if (slot != currentSlot && slot != newSlot)
                {
                    slot.Visibility = Visibility.Collapsed;
                    slot.Opacity = 0;
                }
            }

            // ── Step 2: Fade out current content with subtle scale-down (1.0 -> 0.96) ──
            if (currentSlot != null && currentSlot != newSlot)
            {
                var fadeOut = new DoubleAnimation(currentSlot.Opacity, 0, ContentFadeOutDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
                };
                fadeOut.Completed += (s, e) =>
                {
                    currentSlot.Visibility = Visibility.Collapsed;
                    currentSlot.Opacity = 0;
                };
                currentSlot.BeginAnimation(OpacityProperty, fadeOut);

                if (currentSlot.RenderTransform is ScaleTransform currentScale)
                {
                    var scaleOut = new DoubleAnimation(currentScale.ScaleX, 0.96, ContentFadeOutDuration)
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
                    };
                    currentScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut);
                    currentScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut);
                }
            }

            // ── Step 3: Animate container morph & ambient glow ──
            var widthAnim = new SplineDoubleKeyFrame(target.Width, KeyTime.FromTimeSpan(duration.TimeSpan), spline);
            var heightAnim = new SplineDoubleKeyFrame(target.Height, KeyTime.FromTimeSpan(duration.TimeSpan), spline);

            var widthTimeline = new DoubleAnimationUsingKeyFrames();
            widthTimeline.KeyFrames.Add(widthAnim);

            var heightTimeline = new DoubleAnimationUsingKeyFrames();
            heightTimeline.KeyFrames.Add(heightAnim);

            IslandShell.BeginAnimation(WidthProperty, widthTimeline);
            IslandShell.BeginAnimation(HeightProperty, heightTimeline);

            IslandShadowLayer.BeginAnimation(WidthProperty, widthTimeline);
            IslandShadowLayer.BeginAnimation(HeightProperty, heightTimeline);

            IslandGlow.BeginAnimation(WidthProperty, widthTimeline);
            IslandGlow.BeginAnimation(HeightProperty, heightTimeline);

            // Synchronize CornerRadius & geometric clip for IslandShell, IslandGlow, InnerGradientOverlay, and ContentGrid
            var targetRadius = new CornerRadius(target.CornerRadius);
            AnimateCornerRadius(IslandShell.CornerRadius, targetRadius, duration.TimeSpan, target);

            // ── Step 4: Animate Glow & Inner Gradient Visibility (Expanded states only) ──
            if (newState == IslandState.VoiceCompanion)
            {
                ApplyVoiceShellAppearance(VoiceSlot.CurrentState);
            }
            else
            {
                RestoreDefaultShellAppearance();
            }

            bool enableGlow = IsGlowState(newState);
            double targetGlowOpacity = newState == IslandState.VoiceCompanion && VoiceSlot.CurrentState == AssistantVisualState.Completed
                ? 0.90
                : (enableGlow ? 0.95 : 0.0);
            double targetInnerOpacity = enableGlow ? 0.85 : 0.0;

            var glowFade = new DoubleAnimation(targetGlowOpacity, duration)
            {
                EasingFunction = isExpanding
                    ? new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    : new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            IslandGlow.BeginAnimation(OpacityProperty, glowFade);

            var innerFade = new DoubleAnimation(targetInnerOpacity, duration)
            {
                EasingFunction = isExpanding
                    ? new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    : new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            InnerGradientOverlay.BeginAnimation(OpacityProperty, innerFade);

            // Fine-tune gradient radii based on state aspect ratio
            if (newState == IslandState.VoiceCompanion)
            {
                InnerRedGradientBrush.RadiusX = 120;
                InnerRedGradientBrush.RadiusY = 60;
                AmbientRedGlowBrush.RadiusX = 140;
                AmbientRedGlowBrush.RadiusY = 70;
            }
            else
            {
                InnerRedGradientBrush.RadiusX = 130;
                InnerRedGradientBrush.RadiusY = 130;
                AmbientRedGlowBrush.RadiusX = 160;
                AmbientRedGlowBrush.RadiusY = 160;
            }

            // Center initial gradient position for the new dimensions
            _targetMouseX = target.Width / 2.0;
            _targetMouseY = target.Height / 2.0;
            if (enableGlow)
            {
                EnsureTrackingActive();
            }

            // ── Step 5: Fade in new content with scale-up (0.96 -> 1.0) ──
            var fadeInTimer = new DispatcherTimer
            {
                Interval = ContentFadeInDelay
            };
            fadeInTimer.Tick += (s, ev) =>
            {
                fadeInTimer.Stop();
                newSlot.Visibility = Visibility.Visible;

                var scaleTransform = new ScaleTransform(0.96, 0.96);
                newSlot.RenderTransformOrigin = new Point(0.5, 0.5);
                newSlot.RenderTransform = scaleTransform;

                var fadeIn = new DoubleAnimation(0, 1, ContentFadeInDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                var scaleIn = new DoubleAnimation(0.96, 1.0, ContentFadeInDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };

                fadeIn.Completed += (s2, e2) =>
                {
                    _isAnimating = false;
                    HideInactiveSlots(newSlot);

                    // If game ended while we were animating into GamingTelemetry, transition out immediately!
                    if (!_isGameActive && _currentState == IslandState.GamingTelemetry)
                    {
                        TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                    }
                    else if (_pendingState is IslandState pending && pending != _currentState)
                    {
                        _pendingState = null;
                        TransitionTo(pending);
                    }
                };

                newSlot.BeginAnimation(OpacityProperty, fadeIn);
                scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn);
                scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn);
            };
            fadeInTimer.Start();
        }

        private UIElement[] GetAllSlots() => new UIElement[]
        {
            RestingSlot,
            CalendarSlot,
            CompactMusicSlot,
            ExpandedMusicSlot,
            VoiceSlot,
            TimerSlot,
            GamingSlot,
            VolumeSlot,
            FileTransferSlot
        };

        private void HideInactiveSlots(UIElement activeSlot)
        {
            foreach (var slot in GetAllSlots())
            {
                if (slot != activeSlot)
                {
                    slot.Visibility = Visibility.Collapsed;
                    slot.Opacity = 0;
                }
            }
        }

        private void AnimateCornerRadius(CornerRadius from, CornerRadius to, TimeSpan duration, IslandDimensions targetDims)
        {
            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(14) };
            double startW = IslandShell.ActualWidth > 0 ? IslandShell.ActualWidth : targetDims.Width;
            double startH = IslandShell.ActualHeight > 0 ? IslandShell.ActualHeight : targetDims.Height;

            timer.Tick += (s, e) =>
            {
                double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / duration.TotalMilliseconds);
                // Apply ease-out curve
                double easedT = 1 - Math.Pow(1 - t, 3);

                double radius = from.TopLeft + (to.TopLeft - from.TopLeft) * easedT;
                var cr = new CornerRadius(radius);
                IslandShell.CornerRadius = cr;
                IslandShadowLayer.CornerRadius = cr;
                IslandGlow.CornerRadius = cr;
                InnerGradientOverlay.CornerRadius = cr;

                double curW = startW + (targetDims.Width - startW) * easedT;
                double curH = startH + (targetDims.Height - startH) * easedT;
                ContentGrid.Clip = new RectangleGeometry(new Rect(0, 0, curW, curH), radius, radius);

                if (t >= 1.0)
                {
                    timer.Stop();
                    IslandShell.CornerRadius = to;
                    IslandShadowLayer.CornerRadius = to;
                    IslandGlow.CornerRadius = to;
                    InnerGradientOverlay.CornerRadius = to;
                    ContentGrid.Clip = new RectangleGeometry(new Rect(0, 0, targetDims.Width, targetDims.Height), to.TopLeft, to.TopLeft);
                }
            };
            timer.Start();
        }

        private UIElement GetSlotForState(IslandState state) => state switch
        {
            IslandState.Resting => RestingSlot,
            IslandState.CalendarDeck => CalendarSlot,
            IslandState.CompactMusic => CompactMusicSlot,
            IslandState.ExpandedMusic => ExpandedMusicSlot,
            IslandState.VoiceCompanion => VoiceSlot,
            IslandState.TimerDeck => TimerSlot,
            IslandState.GamingTelemetry => GamingSlot,
            IslandState.VolumeHud => VolumeSlot,
            IslandState.FileTransfer => FileTransferSlot,
            _ => RestingSlot
        };

        // ─────────────────────────────────────────────────────────
        // PAGINATION — Switch between Calendar and Music in expanded view
        // ─────────────────────────────────────────────────────────
        private void OnPageRequested(int pageIndex)
        {
            _expandedPageIndex = pageIndex;
            if (pageIndex == 0 && _currentState != IslandState.CalendarDeck)
                TransitionTo(IslandState.CalendarDeck);
            else if (pageIndex == 1 && _currentState != IslandState.ExpandedMusic)
                TransitionTo(IslandState.ExpandedMusic);
        }

        // ─────────────────────────────────────────────────────────
        // MEDIA EVENTS
        // ─────────────────────────────────────────────────────────
        private void OnMediaChanged(MediaInfo info)
        {
            Dispatcher.Invoke(() =>
            {
                CompactMusicSlot.UpdateMedia(info);
                ExpandedMusicSlot.UpdateMedia(info);

                // Extract dynamic artwork theme colors for ExpandedMusic and ambient halo
                string cacheKey = $"{info.Title}|{info.Artist}";
                var themeColors = AlbumColorExtractor.ExtractColors(info.AlbumArt, cacheKey);
                ExpandedMusicSlot.SetThemeColors(themeColors);

                // Update ambient halo glow gradient stops to match primary artwork hue
                AmbientRedGlowBrush.GradientStops[0].Color = Color.FromArgb(0x80, themeColors.Color1.R, themeColors.Color1.G, themeColors.Color1.B);
                AmbientRedGlowBrush.GradientStops[1].Color = Color.FromArgb(0x30, themeColors.Color1.R, themeColors.Color1.G, themeColors.Color1.B);
                AmbientRedGlowBrush.GradientStops[2].Color = Color.FromArgb(0x00, themeColors.Color1.R, themeColors.Color1.G, themeColors.Color1.B);

                // Update inner gradient overlay stops with complementary secondary and deep colors
                InnerRedGradientBrush.GradientStops[0].Color = Color.FromArgb(0x60, themeColors.Color1.R, themeColors.Color1.G, themeColors.Color1.B);
                InnerRedGradientBrush.GradientStops[1].Color = Color.FromArgb(0x25, themeColors.Color2.R, themeColors.Color2.G, themeColors.Color2.B);
                InnerRedGradientBrush.GradientStops[2].Color = Color.FromArgb(0x00, themeColors.DeepColor.R, themeColors.DeepColor.G, themeColors.DeepColor.B);

                // If media is currently active/playing and island is in Resting state, immediately transition to CompactMusic
                if (info.IsPlaying && _currentState == IslandState.Resting && !_isGameActive && !IsVoiceSessionActive)
                {
                    RevealIsland(immediate: false);
                    _autoHideTimer?.Stop();
                    TransitionTo(IslandState.CompactMusic);
                }
            });
        }

        private void OnPlaybackStateChanged(bool isPlaying)
        {
            Dispatcher.Invoke(() =>
            {
                _isMediaPlaying = isPlaying;
                CompactMusicSlot.SetPlaying(isPlaying);
                ExpandedMusicSlot.SetPlaying(isPlaying);

                if (isPlaying)
                {
                    if (!IsVoiceSessionActive && _currentState != IslandState.VoiceCompanion)
                    {
                        RevealIsland(immediate: false);
                        _autoHideTimer?.Stop();

                        if (_currentState == IslandState.Resting && !_isGameActive)
                        {
                            TransitionTo(IslandState.CompactMusic);
                        }
                    }
                }
                else
                {
                    // Clear glow and inner gradient when music is not playing (pure dark obsidian)
                    AmbientRedGlowBrush.GradientStops[0].Color = Colors.Transparent;
                    AmbientRedGlowBrush.GradientStops[1].Color = Colors.Transparent;
                    AmbientRedGlowBrush.GradientStops[2].Color = Colors.Transparent;

                    InnerRedGradientBrush.GradientStops[0].Color = Colors.Transparent;
                    InnerRedGradientBrush.GradientStops[1].Color = Colors.Transparent;
                    InnerRedGradientBrush.GradientStops[2].Color = Colors.Transparent;

                    if (_currentState == IslandState.CompactMusic || _currentState == IslandState.ExpandedMusic)
                    {
                        TransitionTo(IslandState.Resting);
                    }
                    ResetAutoHideTimer();
                }
            });
        }

        private void OnTimelineUpdated(TimeSpan position, TimeSpan duration)
        {
            Dispatcher.Invoke(() =>
            {
                ExpandedMusicSlot.UpdateTimeline(position, duration);
            });
        }

        private async void OnPlayPauseRequested()
        {
            if (_mediaManager != null)
            {
                if (_isMediaPlaying)
                    await _mediaManager.Pause();
                else
                    await _mediaManager.Play();
            }
        }

        private async void OnSkipNextRequested()
        {
            if (_mediaManager != null)
                await _mediaManager.SkipNext();
        }

        private async void OnSkipPreviousRequested()
        {
            if (_mediaManager != null)
                await _mediaManager.SkipPrevious();
        }

        // ─────────────────────────────────────────────────────────
        // VOICE COMPANION & BUDDY ASSISTANT LIFECYCLE
        // ─────────────────────────────────────────────────────────
        private void OnWakeWordDetected()
        {
            ActivateBuddy(byWakeWord: true);
        }

        private void ActivateBuddy(bool byWakeWord = false)
        {
            Dispatcher.Invoke(() =>
            {
                // Capture last non-Buddy foreground window before activating
                IntPtr fg = User32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    User32.GetWindowThreadProcessId(fg, out uint pid);
                    if (pid != 0 && pid != (uint)Environment.ProcessId)
                    {
                        _lastNonBuddyHwnd = fg;
                        WindowsToolRegistry.LastActiveWindowHandle = fg;
                        WindowLayoutService.Instance.RecordForegroundWindow(fg);
                    }
                }

                BuddyDiagnostics.Log("MainWindow", $"Activating Buddy (Trigger: {(byWakeWord ? "Hey Buddy" : "Ctrl+Q")}).");

                // 1. Reveal island immediately if hidden
                RevealIsland(immediate: true);

                // 2. Cancel pending collapse, caption fade, and auto-hide timers
                _autoHideTimer?.Stop();
                _assistantCollapseTimer?.Stop();
                _captionFadeTimer?.Stop();
                _isShowingBuddyResult = false;

                // 3. Cancel any in-flight brain processing and reset session token
                _currentVoiceSessionId++;
                _isBrainExecuting = false;
                _consecutiveRepeatPrompts = 0;
                _activeBrainCts?.Cancel();
                _activeBrainCts?.Dispose();
                _activeBrainCts = new CancellationTokenSource();
                _overlayWindow?.ClearHighlight();

                // 4. Cancel active VoiceEngine transcription session
                _voiceEngine?.CancelActiveSession();

                // 5. Clear any pending confirmation state
                _buddyBrain?.ClearPendingConfirmation();

                // 4. Check if microphone is muted
                if (_settingsService.Settings.IsMicrophoneMuted)
                {
                    BuddyDiagnostics.Log("MainWindow", "Buddy activated while microphone is MUTED.");

                    _wakeWordEngine?.Stop();
                    _voiceEngine?.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    _audioCaptureService.Stop();

                    if (_currentState != IslandState.VoiceCompanion)
                    {
                        TransitionTo(IslandState.VoiceCompanion);
                    }

                    VoiceSlot.SetMicrophoneMutedExplanation();
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(3.0));
                    return;
                }

                // 5. Unmuted: coordinate microphone capture
                if (byWakeWord)
                {
                    // Retain the most recent 7 chunks (560 ms) so speech immediately following wake word is preserved
                    const int RetainedPreRollChunks = 7;
                    _audioCaptureService.ClearPreRoll(RetainedPreRollChunks);
                }

                _wakeWordEngine?.Stop();

                // 6. Expand Voice Companion card
                _isManualSleep = false;
                _statePreviewTimer?.Stop();
                if (_currentState != IslandState.VoiceCompanion)
                {
                    TransitionTo(IslandState.VoiceCompanion);
                }

                // 7. Update UI to Idle eyes (or "Waking up" while cold-starting) and open mic immediately so first words aren't lost
                bool needsWarmup = !_isSpeechWarmedUp || !_isLlmWarmedUp;
                string? greetingToShow = null;
                if (!needsWarmup && !IsQuietModeActive() &&
                    GreetingPolicy.TryGetGreeting(DateTime.Now, _settingsService.Settings.LastGreetingPeriodKey, out string greeting, out string periodKey))
                {
                    _settingsService.Settings.LastGreetingPeriodKey = periodKey;
                    _settingsService.Save();
                    greetingToShow = greeting;
                }

                string initialCaption = needsWarmup ? "Waking up" : (greetingToShow ?? "");
                VoiceSlot.SetState(AssistantVisualState.Ready, "", initialCaption);
                if (!string.IsNullOrEmpty(greetingToShow))
                {
                    _isShowingBuddyResult = true;
                    ScheduleCaptionFadeOut(TimeSpan.FromSeconds(3.0));
                }
                VoiceSlot.PlayWakeOvershoot();
                BuddyDiagnostics.Log("MainWindow", needsWarmup ? "State -> WAKING UP (warming speech + LLM)" : "State -> IDLE (ready for speech)");
                StartSleepIdleTimer();

                if (needsWarmup)
                {
                    long warmupSessionId = _currentVoiceSessionId;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (!_isSpeechWarmedUp && _voiceEngine != null)
                            {
                                await _voiceEngine.InitializeAsync().ConfigureAwait(false);
                                _isSpeechWarmedUp = true;
                            }
                            if (!_isLlmWarmedUp && _buddyBrain?.IntelligenceProvider is DynamicIsland.App.Intelligence.Providers.OllamaProvider ollama)
                            {
                                _isLlmWarmedUp = await ollama.WarmUpAsync().ConfigureAwait(false);
                            }
                        }
                        catch { }
                        finally
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (warmupSessionId == _currentVoiceSessionId &&
                                    _currentState == IslandState.VoiceCompanion &&
                                    VoiceSlot.CurrentState == AssistantVisualState.Ready &&
                                    string.Equals(OverflowResultText.Text, "Waking up", StringComparison.Ordinal))
                                {
                                    VoiceSlot.SetState(AssistantVisualState.Ready, "", "");
                                }
                            });
                        }
                    });
                }

                // 8. Start speech recognition FIRST before routing audio
                _voiceEngine?.StartListening();

                if (_audioCaptureService != null)
                {
                    if (!_audioCaptureService.IsCapturing)
                    {
                        _audioCaptureService.Start();
                    }
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                }
                _speechStopwatch.Restart();

                // 9. Arm VAD-backed session timeout (25s max safety cap; 1.0s silence endpoint after speech)
                StartSessionTimeout();
            });
        }

        private void ToggleVoiceCompanion()
        {
            ActivateBuddy(byWakeWord: false);
        }

        private void OnWakeWordToggleRequested()
        {
            if (_wakeWordEngine == null) return;

            if (_settingsService.Settings.IsMicrophoneMuted)
            {
                // Unmute and enable wake-word
                _settingsService.SetMicrophoneMuted(false);
                _settingsService.Settings.IsWakeWordEnabled = true;
                _settingsService.Save();
            }
            else if (_settingsService.Settings.IsWakeWordEnabled)
            {
                // Push-to-talk mode: wake word off, Ctrl+Q only
                _settingsService.Settings.IsWakeWordEnabled = false;
                _settingsService.Save();
            }
            else
            {
                // Mute microphone
                _settingsService.SetMicrophoneMuted(true);
            }

            ApplyMicrophoneState();
        }

        private void OnMuteBadgeClicked()
        {
            // Unmute microphone from resting pill
            _settingsService.SetMicrophoneMuted(false);
            _settingsService.Settings.IsWakeWordEnabled = true;
            _settingsService.Save();
            ApplyMicrophoneState();
        }

        private void ApplyMicrophoneState()
        {
            if (DictationService.Instance.IsActive)
            {
                BuddyDiagnostics.Log("MainWindow", "Bypassing ApplyMicrophoneState route change while dictation is active.");
                return;
            }

            bool isMuted = _settingsService.Settings.IsMicrophoneMuted;
            bool wakeWordEnabled = _settingsService.Settings.IsWakeWordEnabled && !isMuted;

            _wakeWordEngine.IsEnabled = wakeWordEnabled;
            VoiceSlot.SetWakeWordStatus(wakeWordEnabled, isMuted);
            RestingSlot.SetMicrophoneMuted(isMuted);

            if (isMuted)
            {
                _wakeWordEngine.Stop();
                _voiceEngine.StopListening();
                _audioCaptureService.SetRoute(AudioRoute.None);
                _audioCaptureService.Stop();
            }
            else
            {
                if (wakeWordEnabled && _currentState != IslandState.VoiceCompanion)
                {
                    _audioCaptureService.SetRoute(AudioRoute.WakeWord);
                    if (!_audioCaptureService.IsCapturing) _audioCaptureService.Start();
                    _wakeWordEngine.Start();
                }
                else if (!wakeWordEnabled && _currentState != IslandState.VoiceCompanion)
                {
                    _wakeWordEngine.Stop();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    _audioCaptureService.Stop();
                }
            }
        }

        private void OnSpeechRecognized(string text, double confidence)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                long sessionId = _currentVoiceSessionId;
                var sessionCts = _activeBrainCts;
                if (sessionCts == null || sessionCts.IsCancellationRequested)
                {
                    BuddyDiagnostics.Log("MainWindow", $"Ignoring speech recognition result for cancelled session ({sessionId}).");
                    return;
                }

                long speechMs = _speechStopwatch.ElapsedMilliseconds;
                _speechStopwatch.Stop();

                if (!DictationService.Instance.IsActive)
                {
                    _voiceEngine.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                }

                BuddyDiagnostics.Log("MainWindow", $"Speech recognized ({speechMs}ms, Session {sessionId}): \"{text}\" (Confidence: {confidence:F2})");

                // Check Dictation Mode
                if (DictationService.Instance.IsActive)
                {
                    _assistantCollapseTimer?.Stop();

                    string cleanSpoken = text.Trim().ToLowerInvariant();
                    cleanSpoken = System.Text.RegularExpressions.Regex.Replace(cleanSpoken, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");

                    // The only phrase still handled as a command is "stop dictation"
                    if (cleanSpoken is "stop dictation" or "exit dictation")
                    {
                        BuddyDiagnostics.Log("MainWindow", "User commanded: stop dictation (ending dictation only, keeping Buddy session active).");
                        DictationService.Instance.Stop("phrase_stop_dictation");
                        _assistantCollapseTimer?.Stop();
                        _isShowingBuddyResult = true;
                        VoiceSlot.SetState(AssistantVisualState.Ready, "", "Dictation stopped");
                        ScheduleCaptionFadeOut(TimeSpan.FromSeconds(3.0));
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                        StartSleepIdleTimer();
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(text) || text == "[unk]")
                    {
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout(TimeSpan.FromSeconds(60));
                        return;
                    }

                    // Raw Whisper text without normalizer or command execution
                    string rawWhisperText = _voiceEngine.LastWhisperResponse?.Text ?? text;
                    var words = _voiceEngine.LastWhisperResponse?.Words;

                    string formattedText = DictationService.FormatUtterance(rawWhisperText, words);
                    string textToType = formattedText + " ";

                    VoiceSlot.SetState(AssistantVisualState.Dictation, "Typing…", "Listening... say 'stop dictation' to exit");
                    BuddyDiagnostics.Log("MainWindow", $"[Dictation] Typing: \"{textToType}\"");

                    await DictationService.Instance.TypeUtteranceAsync(textToType);

                    // Keep listening after each utterance without needing wake word
                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _speechStopwatch.Restart();
                    StartSessionTimeout(TimeSpan.FromSeconds(60));
                    return;
                }

                // Check for "start dictation"
                string cleanInitial = text.Trim().ToLowerInvariant();
                cleanInitial = System.Text.RegularExpressions.Regex.Replace(cleanInitial, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");
                if (cleanInitial is "start dictation" or "begin dictation")
                {
                    BuddyDiagnostics.Log("MainWindow", "User commanded: start dictation.");
                    _assistantCollapseTimer?.Stop();

                    IntPtr targetHwnd = _lastNonBuddyHwnd;
                    if (targetHwnd == IntPtr.Zero)
                    {
                        var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                        if (fg != null && fg.Handle != IntPtr.Zero) targetHwnd = fg.Handle;
                    }

                    DictationService.Instance.Start(targetHwnd, "user_command_start_dictation");
                    VoiceSlot.SetState(AssistantVisualState.Dictation, "Dictation active", "Listening... say 'stop dictation' to exit");

                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _speechStopwatch.Restart();
                    StartSessionTimeout(TimeSpan.FromSeconds(60));
                    return;
                }

                // Reject empty or purely unk speech -> ask once to repeat while keeping mic active
                if (string.IsNullOrWhiteSpace(text) || text == "[unk]")
                {
                    if (_consecutiveRepeatPrompts < 1)
                    {
                        _consecutiveRepeatPrompts++;
                        BuddyDiagnostics.Log("MainWindow", "Speech recognition empty or unk. Prompting user to say it again.");
                        VoiceSlot.SetState(AssistantVisualState.Listening, "Can you say that again?", "Listening... say your command or press Ctrl+Q to cancel.");
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout();
                        return;
                    }

                    BuddyDiagnostics.Log("MainWindow", "Speech recognition empty or unk after repeat. Showing Not Understand briefly then Idle.");
                    VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, text, "Didn't catch that clearly.");
                    ScheduleFailedReturnToIdle(TimeSpan.FromSeconds(2.0));
                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _speechStopwatch.Restart();
                    StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                    return;
                }

                // Auto-sleep or Manual Sleep wake-phrase handling (never send pure wake phrase to LLM)
                bool wasSleeping = VoiceSlot.CurrentState == AssistantVisualState.Sleeping;
                if (_isManualSleep || wasSleeping)
                {
                    if (VoiceEndpointingPolicy.IsManualWakePhrase(text))
                    {
                        BuddyDiagnostics.Log("MainWindow", $"Sleep wake phrase heard: \"{text}\"");
                        _isManualSleep = false;
                        VoiceSlot.SetState(AssistantVisualState.Ready, "", "");
                        VoiceSlot.PlayWakeOvershoot();
                        StartSleepIdleTimer();
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                        return;
                    }

                    if (_isManualSleep)
                    {
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _voiceEngine.PauseEndpointingTimers();
                        return;
                    }
                }

                // Manual Sleep command ("go to sleep" / "sleep mode")
                if (VoiceEndpointingPolicy.IsManualSleepPhrase(text))
                {
                    BuddyDiagnostics.Log("MainWindow", $"Manual sleep phrase heard: \"{text}\"");
                    _isManualSleep = true;
                    _sleepIdleTimer?.Stop();
                    _failedReturnTimer?.Stop();
                    _captionDotsTimer?.Stop();
                    _captionFadeTimer?.Stop();
                    TranscriptOverflowPopup.IsOpen = false;
                    VoiceSlot.SetState(AssistantVisualState.Sleeping, "", "");
                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _voiceEngine.PauseEndpointingTimers();
                    return;
                }

                string normalizedForExit = BuddySpeechNormalizer.Normalize(text, confidence).NormalizedTranscript;
                if (VoiceEndpointingPolicy.IsSessionExitPhrase(text) || VoiceEndpointingPolicy.IsSessionExitPhrase(normalizedForExit))
                {
                    BuddyDiagnostics.Log("MainWindow", $"User commanded session exit: \"{text}\" (normalized: \"{normalizedForExit}\").");
                    CancelActiveBrainAndOverlay("Exit phrase");
                    return;
                }

                // Personal ASR corrections only (no hardcoded CommonRules or phrase guesswork)
                VoiceSlot.SetEngineTag(_voiceEngine.LastRecognitionEngine);
                double asrConfidence = confidence;
                var autoCorrection = DynamicIsland.App.Learning.Services.AutoCorrectionService.Instance
                    .Correct(text, asrConfidence, useCommonRules: false);
                string effectiveText = autoCorrection.CorrectedTranscript;
                if (autoCorrection.WasCorrected)
                {
                    BuddyDiagnostics.Log("MainWindow", $"[AutoCorrection] Raw='{text}' -> Corrected='{effectiveText}'");
                    BuddyDiagnostics.LogBrainTrace("MainWindow", $"[AutoCorrection] Raw='{text}' Corrected='{effectiveText}' Sources=[{string.Join(",", autoCorrection.AppliedSources)}]");
                }

                // Only reject truly unintelligible speech (< 0.25) when nothing was heard clearly
                if (asrConfidence < 0.25)
                {
                    if (_consecutiveRepeatPrompts < 1)
                    {
                        _consecutiveRepeatPrompts++;
                        BuddyDiagnostics.Log("MainWindow", $"Acoustic confidence too low ({asrConfidence:F2}) for \"{text}\". Asking user to repeat.");
                        VoiceSlot.SetState(AssistantVisualState.Listening, "Can you say that again?", "Didn't catch that clearly. Listening...");
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout();
                        return;
                    }
                    else
                    {
                        BuddyDiagnostics.Log("MainWindow", $"Acoustic confidence too low ({asrConfidence:F2}) for \"{text}\". Showing Not Understand briefly then Idle.");
                        VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, text, "Didn't catch that clearly.");
                        ScheduleFailedReturnToIdle(TimeSpan.FromSeconds(2.0));
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                        return;
                    }
                }

                _consecutiveRepeatPrompts = 0;

                // Replace live preview with final transcript and route straight to LLM-first BuddyBrain
                // Waiting for speech must not count while Buddy is working
                _sleepIdleTimer?.Stop();
                _failedReturnTimer?.Stop();
                _captionDotsTimer?.Stop();
                _voiceEngine?.PauseEndpointingTimers();
                var token = sessionCts.Token;
                _lastExecutedToolName = null;
                _lastExecutedToolArgs = null;
                VoiceSlot.SetState(AssistantVisualState.Understanding, effectiveText);
                _ = Task.Run(async () =>
                {
                    _isBrainExecuting = true;
                    try
                    {
                        await _buddyBrain.ProcessSpeechAsync(effectiveText, progress =>
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (token.IsCancellationRequested || sessionId != _currentVoiceSessionId)
                                {
                                    return;
                                }

                                BuddyDiagnostics.Log("MainWindow", $"VisualState -> {progress.State} | {progress.StatusHeader}");

                                switch (progress.State)
                                {
                                    case BrainState.Understanding:
                                        VoiceSlot.SetState(AssistantVisualState.Understanding, progress.DisplayText, progress.ResultText);
                                        break;
                                    case BrainState.Planning:
                                        VoiceSlot.SetState(AssistantVisualState.Planning, progress.DisplayText, progress.ResultText);
                                        break;
                                    case BrainState.Executing:
                                        VoiceSlot.SetState(AssistantVisualState.Executing, progress.DisplayText, progress.ResultText);
                                        VoiceSlot.TriggerStepHop();
                                        break;
                                    case BrainState.Completed:
                                        if (DictationService.Instance.IsActive)
                                        {
                                            VoiceSlot.SetState(AssistantVisualState.Dictation, progress.DisplayText, progress.ResultText);
                                            _voiceEngine.StartListening();
                                            _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                                            _speechStopwatch.Restart();
                                            StartSessionTimeout(TimeSpan.FromSeconds(60));
                                            break;
                                        }
                                        if (FocusTimerService.Instance.GetStatus().IsActive)
                                        {
                                            _isShowingBuddyResult = false;
                                            _sleepIdleTimer?.Stop();
                                            _captionDotsTimer?.Stop();
                                            _captionFadeTimer?.Stop();
                                            TranscriptOverflowPopup.IsOpen = false;
                                            _voiceEngine?.StopListening();
                                            RearmWakeWordIfEnabled();
                                            TimerSlot.UpdateCountdown(FocusTimerService.Instance.GetStatus());
                                            TransitionTo(IslandState.TimerDeck);
                                            break;
                                        }
                                        _isShowingBuddyResult = true;
                                        // Return to Idle eyes after each command (do not show Done or close)
                                        VoiceSlot.SetState(AssistantVisualState.Ready, progress.DisplayText, progress.ResultText);
                                        var fadeDelay = (!string.IsNullOrWhiteSpace(progress.ResultText) && (progress.ResultText.Length > 120 || progress.ResultText.Contains('\n')))
                                            ? TimeSpan.FromSeconds(12.0)
                                            : TimeSpan.FromSeconds(3.0);
                                        ScheduleCaptionFadeOut(fadeDelay);
                                        _voiceEngine.StartListening();
                                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                                        _speechStopwatch.Restart();
                                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                                        StartSleepIdleTimer();
                                        break;
                                    case BrainState.Error:
                                        if (DictationService.Instance.IsActive)
                                        {
                                            VoiceSlot.SetState(AssistantVisualState.Dictation, progress.DisplayText, progress.ResultText);
                                            break;
                                        }
                                        _isShowingBuddyResult = true;
                                        VoiceSlot.SetState(AssistantVisualState.Error, progress.DisplayText, progress.ResultText);
                                        ScheduleFailedReturnToIdle(TimeSpan.FromSeconds(2.0));
                                        _voiceEngine.StartListening();
                                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                                        _speechStopwatch.Restart();
                                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                                        break;
                                    case BrainState.AwaitingConfirmation:
                                        if (DictationService.Instance.IsActive)
                                        {
                                            break;
                                        }
                                        _captionFadeTimer?.Stop();
                                        _isShowingBuddyResult = false;
                                        VoiceSlot.SetState(AssistantVisualState.AwaitingConfirmation, progress.DisplayText, progress.ResultText);
                                        _voiceEngine.StartListening();
                                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                                        _speechStopwatch.Restart();
                                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ConfirmationNoSpeechTimeout);
                                        break;
                                }
                            });
                        }, speechMs, token);
                    }
                    catch (OperationCanceledException)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"Brain processing cancelled for session {sessionId}.");
                    }
                    catch (Exception ex)
                    {
                        if (token.IsCancellationRequested || sessionId != _currentVoiceSessionId) return;

                        BuddyDiagnostics.Log("MainWindow", $"Brain processing exception: {ex.Message}");
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            _isShowingBuddyResult = true;
                            VoiceSlot.SetState(AssistantVisualState.Error, text, $"Error: {ex.Message}");
                            ScheduleFailedReturnToIdle(TimeSpan.FromSeconds(2.0));
                            _voiceEngine.StartListening();
                            _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                            _speechStopwatch.Restart();
                            StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                        });
                    }
                    finally
                    {
                        if (sessionId == _currentVoiceSessionId)
                        {
                            _isBrainExecuting = false;
                        }
                    }
                }, token);
            });
        }

        private void OnToolMuteMicrophone(bool? mute)
        {
            Dispatcher.Invoke(() =>
            {
                if (mute.HasValue)
                {
                    _settingsService.SetMicrophoneMuted(mute.Value);
                    ApplyMicrophoneState();
                }
            });
        }

        private void OnToolWakeWordToggled(bool? wake)
        {
            Dispatcher.Invoke(() =>
            {
                if (wake.HasValue)
                {
                    _settingsService.Settings.IsWakeWordEnabled = wake.Value;
                    _settingsService.Save();
                    ApplyMicrophoneState();
                }
            });
        }

        private void OnOverlayHighlightRequested(Rect screenBounds, string label)
        {
            _ = Dispatcher.BeginInvoke(() => _overlayWindow?.HighlightRegion(screenBounds, label));
        }

        private void OnClearOverlayRequested()
        {
            _ = Dispatcher.BeginInvoke(() => _overlayWindow?.ClearHighlight());
        }

        private void OnPartialResult(string text)
        {
            if (_currentState != IslandState.VoiceCompanion) return;
            if (DictationService.Instance.IsActive) return; // Do not show transcript on island in dictation mode

            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion || !_voiceEngine.IsListening || _isManualSleep)
                    return;

                _sleepIdleTimer?.Stop();
                _failedReturnTimer?.Stop();

                if (text is "Hearing speech..." or "Whisper starting..." or "Starting Whisper...")
                {
                    StartCaptionDotsIfEmpty();
                    return;
                }

                _captionDotsTimer?.Stop();
                if (VoiceSlot.CurrentState != AssistantVisualState.Listening)
                {
                    VoiceSlot.SetState(AssistantVisualState.Listening);
                }
                VoiceSlot.SetPartialText(text);
            });
        }

        private void OnVoiceSpeechDetected()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion || _isBrainExecuting || DictationService.Instance.IsActive || _isManualSleep)
                    return;

                // Refresh active non-Buddy window & element under mouse when user starts speaking
                UiAutomationService.CapturePointUnderMouseOnSpeechStart();
                IntPtr fg = User32.GetForegroundWindow();
                if (WindowLayoutService.Instance.IsEligibleWindowHandle(fg))
                {
                    _lastNonBuddyHwnd = fg;
                    WindowsToolRegistry.LastActiveWindowHandle = fg;
                    WindowLayoutService.Instance.RecordForegroundWindow(fg);
                }

                _sleepIdleTimer?.Stop();
                _failedReturnTimer?.Stop();
                _captionFadeTimer?.Stop();
                _isShowingBuddyResult = false;
                VoiceSlot.ClearCaption();
                StartCaptionDotsIfEmpty();

                if (VoiceSlot.CurrentState is AssistantVisualState.Ready or AssistantVisualState.Sleeping or AssistantVisualState.Error or AssistantVisualState.RecognitionFailed)
                {
                    VoiceSlot.SetState(AssistantVisualState.Listening);
                }
            });
        }

        private void StartCaptionDotsIfEmpty()
        {
            if (_captionDotsTimer?.IsEnabled == true) return;
            _captionDotCount = 1;
            VoiceSlot.SetPartialText("•");
            _captionDotsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
            _captionDotsTimer.Tick += (_, _) =>
            {
                if (_currentState != IslandState.VoiceCompanion || _isBrainExecuting || _isManualSleep)
                {
                    _captionDotsTimer?.Stop();
                    return;
                }
                _captionDotCount = (_captionDotCount % 3) + 1;
                string dots = _captionDotCount switch { 1 => "•", 2 => "• •", _ => "• • •" };
                VoiceSlot.SetPartialText(dots);
            };
            _captionDotsTimer.Start();
        }

        private void OnListeningStateChanged(bool isListening)
        {
            // Keep Idle eyes (Ready) until SpeechDetected or PartialResult indicates active speech.
        }

        private void StartSessionTimeout(TimeSpan? timeout = null, TimeSpan? noSpeechTimeout = null)
        {
            var interval = VoiceEndpointingPolicy.ResolveMaxSessionTimeout(timeout, DictationService.Instance.IsActive);
            var effectiveNoSpeechTimeout = DictationService.Instance.IsActive
                ? TimeSpan.Zero
                : (noSpeechTimeout ?? VoiceEndpointingPolicy.DefaultNoSpeechTimeout);
            _voiceEngine?.ConfigureSessionTimeouts(interval, effectiveNoSpeechTimeout);
        }

        private void OnVoiceNoSpeechTimedOut(bool isMaxDuration)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion) return;

                // Waiting for speech must not count while Buddy is still working or waiting for my answer
                bool isWaitingForAnswer = !string.IsNullOrEmpty(_buddyBrain?.PendingAction);
                if (!VoiceEndpointingPolicy.ShouldCountSilenceTimeout(_isBrainExecuting, isWaitingForAnswer))
                {
                    BuddyDiagnostics.Log("MainWindow", "Ignoring no-speech timeout while Buddy is working or waiting for answer.");
                    return;
                }

                if (DictationService.Instance.IsActive)
                {
                    BuddyDiagnostics.Log("MainWindow", "Dictation silence timeout (60s) reached. Turning dictation off.");
                    DictationService.Instance.Stop("silence_timeout_60s");
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    VoiceSlot.SetState(AssistantVisualState.Ready, "Dictation off (timeout)", "");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(1.5));
                    return;
                }

                BuddyDiagnostics.Log("MainWindow", isMaxDuration
                    ? "Max recording safety cap reached. Returning to normal pill."
                    : "20s silence timeout elapsed without speech. Returning to normal pill.");

                _isShowingBuddyResult = false;
                _captionFadeTimer?.Stop();
                _sleepIdleTimer?.Stop();
                _failedReturnTimer?.Stop();
                _assistantCollapseTimer?.Stop();
                _voiceEngine?.StopListening();
                _audioCaptureService.SetRoute(AudioRoute.None);
                _buddyBrain?.ClearPendingConfirmation();
                TranscriptOverflowPopup.IsOpen = false;
                VoiceSlot.SetState(AssistantVisualState.Ready);
                TransitionTo(ResolveNormalPillState());
                RearmWakeWordIfEnabled();
                ResetAutoHideTimer();
            });
        }

        private static string FormatTwoLineTail(string? text, int maxChars = 90)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string clean = text.Trim().Replace("\r", " ").Replace("\n", " ");
            if (clean.Length <= maxChars) return clean;
            return "…" + clean[^(maxChars - 1)..].TrimStart();
        }

        private void ScheduleCaptionFadeOut(TimeSpan delay)
        {
            _captionFadeTimer?.Stop();
            _captionFadeTimer = new DispatcherTimer { Interval = delay };
            _captionFadeTimer.Tick += (_, _) =>
            {
                _captionFadeTimer.Stop();
                _isShowingBuddyResult = false;
                if (string.IsNullOrEmpty(_buddyBrain?.PendingAction))
                {
                    OverflowSpeechText.Visibility = Visibility.Collapsed;
                    OverflowResultScroll.Visibility = Visibility.Collapsed;
                    TranscriptOverflowPopup.IsOpen = false;
                }
            };
            _captionFadeTimer.Start();
        }

        private void StartSleepIdleTimer()
        {
            if (DictationService.Instance.IsActive || _isManualSleep) return;

            _sleepIdleTimer?.Stop();
            _sleepIdleTimer = new DispatcherTimer { Interval = VoiceEndpointingPolicy.SleepIdleDelay };
            _sleepIdleTimer.Tick += (_, _) =>
            {
                _sleepIdleTimer?.Stop();
                if (_currentState != IslandState.VoiceCompanion || DictationService.Instance.IsActive || _isManualSleep) return;
                bool isWaitingForAnswer = !string.IsNullOrEmpty(_buddyBrain?.PendingAction);
                if (!VoiceEndpointingPolicy.ShouldCountSilenceTimeout(_isBrainExecuting, isWaitingForAnswer)) return;

                if (VoiceSlot.CurrentState == AssistantVisualState.Ready)
                {
                    VoiceSlot.SetState(AssistantVisualState.Sleeping);
                    BuddyDiagnostics.Log("MainWindow", "10s silence -> State -> SLEEP");
                }
            };
            _sleepIdleTimer.Start();
        }

        private void ScheduleFailedReturnToIdle(TimeSpan delay)
        {
            _failedReturnTimer?.Stop();
            _failedReturnTimer = new DispatcherTimer { Interval = delay };
            _failedReturnTimer.Tick += (_, _) =>
            {
                _failedReturnTimer?.Stop();
                _isShowingBuddyResult = false;
                if (_currentState != IslandState.VoiceCompanion || _isBrainExecuting) return;

                if (VoiceSlot.CurrentState is AssistantVisualState.Error or AssistantVisualState.RecognitionFailed)
                {
                    VoiceSlot.SetState(AssistantVisualState.Ready, "", "");
                    TranscriptOverflowPopup.IsOpen = false;
                    StartSleepIdleTimer();
                }
            };
            _failedReturnTimer.Start();
        }

        private void OnVoiceVisualStateChanged(AssistantVisualState state)
        {
            if (_currentState != IslandState.VoiceCompanion) return;
            ApplyVoiceShellAppearance(state);

            // Widen the bar slightly while Hearing, return to 200 otherwise
            double targetWidth = state == AssistantVisualState.Listening ? 214.0 : 200.0;
            var widthAnim = new DoubleAnimation(targetWidth, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            IslandShell.BeginAnimation(WidthProperty, widthAnim);
            IslandGlow.BeginAnimation(WidthProperty, widthAnim.Clone());

            bool showGlow = state is AssistantVisualState.Completed or AssistantVisualState.Error or AssistantVisualState.RecognitionFailed;
            var glowFade = new DoubleAnimation(showGlow ? 0.90 : 0.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            IslandGlow.BeginAnimation(OpacityProperty, glowFade);
        }

        private void ApplyVoiceShellAppearance(AssistantVisualState state)
        {
            IslandShadowLayer.Opacity = 0;
            IslandShell.Background = Brushes.Black;

            bool hasColoredBorder = state is AssistantVisualState.Completed or AssistantVisualState.Error or AssistantVisualState.RecognitionFailed;
            IslandShell.BorderThickness = hasColoredBorder ? new Thickness(1.5) : new Thickness(0);

            var animDur = TimeSpan.FromMilliseconds(200);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            Color borderColor = state switch
            {
                AssistantVisualState.Completed => Color.FromRgb(0x22, 0xC5, 0x5E),
                AssistantVisualState.Error or AssistantVisualState.RecognitionFailed => Color.FromRgb(0xEF, 0x44, 0x44),
                _ => Colors.Transparent
            };

            if (IslandShell.BorderBrush is not SolidColorBrush borderBrush || borderBrush.IsFrozen)
            {
                borderBrush = new SolidColorBrush(Colors.Transparent);
                IslandShell.BorderBrush = borderBrush;
            }
            borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(borderColor, animDur) { EasingFunction = ease });

            Color glowColor = state switch
            {
                AssistantVisualState.Completed => Color.FromArgb(0x66, 0x22, 0xC5, 0x5E),
                AssistantVisualState.Error or AssistantVisualState.RecognitionFailed => Color.FromArgb(0x66, 0xEF, 0x44, 0x44),
                _ => Colors.Transparent
            };

            if (IslandGlow.Background is not SolidColorBrush glowBrush || glowBrush.IsFrozen)
            {
                glowBrush = new SolidColorBrush(Colors.Transparent);
                IslandGlow.Background = glowBrush;
            }
            glowBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(glowColor, animDur) { EasingFunction = ease });
        }

        private void RestoreDefaultShellAppearance()
        {
            IslandShadowLayer.Opacity = 1;
            if (TryFindResource("IslandBackgroundBrush") is Brush bgBrush)
                IslandShell.Background = bgBrush;
            if (TryFindResource("GlassBorderBrush") is Brush borderBrush)
                IslandShell.BorderBrush = borderBrush;
            IslandShell.BorderThickness = new Thickness(1);
            IslandGlow.Background = AmbientRedGlowBrush;
        }

        private void OnVoiceOverflowTextChanged(string? speechText, string? resultText, bool show)
        {
            if (_currentState != IslandState.VoiceCompanion || _isIslandHidden)
            {
                TranscriptOverflowPopup.IsOpen = false;
                return;
            }

            if (!show)
            {
                OverflowSpeechText.Visibility = Visibility.Collapsed;
                OverflowResultScroll.Visibility = Visibility.Collapsed;
                TranscriptOverflowPopup.IsOpen = false;
                return;
            }

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };

            if (!string.IsNullOrWhiteSpace(resultText))
            {
                OverflowSpeechText.Visibility = Visibility.Collapsed;
                string fullResult = resultText.Trim();
                bool isLongAnswer = fullResult.Length > 120 || fullResult.Contains('\n');
                OverflowResultText.TextAlignment = isLongAnswer ? TextAlignment.Left : TextAlignment.Center;
                if (!string.Equals(OverflowResultText.Text, fullResult, StringComparison.Ordinal) ||
                    OverflowResultScroll.Visibility != Visibility.Visible)
                {
                    OverflowResultText.Text = fullResult;
                    OverflowResultScroll.Visibility = Visibility.Visible;
                    OverflowResultScroll.ScrollToTop();
                    OverflowResultText.BeginAnimation(OpacityProperty, fadeIn);
                }
            }
            else if (!string.IsNullOrWhiteSpace(speechText))
            {
                OverflowResultScroll.Visibility = Visibility.Collapsed;
                string formatted = FormatTwoLineTail(speechText);
                if (!string.Equals(OverflowSpeechText.Text, formatted, StringComparison.Ordinal) ||
                    OverflowSpeechText.Visibility != Visibility.Visible)
                {
                    bool wasVisible = OverflowSpeechText.Visibility == Visibility.Visible;
                    OverflowSpeechText.Text = formatted;
                    OverflowSpeechText.Visibility = Visibility.Visible;
                    if (!wasVisible)
                    {
                        OverflowSpeechText.BeginAnimation(OpacityProperty, fadeIn);
                    }
                }
            }
            else
            {
                OverflowSpeechText.Visibility = Visibility.Collapsed;
                OverflowResultScroll.Visibility = Visibility.Collapsed;
            }

            TranscriptOverflowPopup.IsOpen =
                OverflowSpeechText.Visibility == Visibility.Visible ||
                OverflowResultScroll.Visibility == Visibility.Visible;
            CenterTranscriptPopup();
        }

        private void OnWhisperTimeoutOccurred()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion) return;
                _voiceEngine?.StopListening();
                _audioCaptureService.SetRoute(AudioRoute.None);
                _buddyBrain?.ClearPendingConfirmation();
                BuddyDiagnostics.Log("MainWindow", "Whisper request timeout fired.");
                VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, "Whisper request timeout", "Whisper service timed out. Press Ctrl+Q to try again.");
                ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(2.0));
            });
        }

        private bool IsVoiceSessionActive =>
            _voiceEngine?.IsListening == true ||
            _isBrainExecuting ||
            _isShowingBuddyResult ||
            !string.IsNullOrEmpty(_buddyBrain?.PendingAction);

        private void ScheduleAssistantReturnToReady(TimeSpan delay)
        {
            if (DictationService.Instance.IsActive) return;

            _assistantCollapseTimer?.Stop();
            _assistantCollapseTimer = new DispatcherTimer { Interval = delay };
            _assistantCollapseTimer.Tick += (s, e) =>
            {
                _assistantCollapseTimer.Stop();
                if (DictationService.Instance.IsActive || IsVoiceSessionActive) return;

                _voiceEngine?.StopListening();
                _buddyBrain?.ClearPendingConfirmation();

                VoiceSlot.SetState(AssistantVisualState.Ready);

                // Morph back to resting or compact music
                if (_currentState == IslandState.VoiceCompanion)
                {
                    TransitionTo(ResolveNormalPillState());
                }

                // Return microphone capture to wake-word detection or stop if muted
                if (!_settingsService.Settings.IsMicrophoneMuted && _wakeWordEngine.IsEnabled)
                {
                    _audioCaptureService.SetRoute(AudioRoute.WakeWord);
                    if (!_audioCaptureService.IsCapturing) _audioCaptureService.Start();
                    _wakeWordEngine.Start();
                }
                else
                {
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    _audioCaptureService.Stop();
                }

                ResetAutoHideTimer();
            };
            _assistantCollapseTimer.Start();
        }

        // ─────────────────────────────────────────────────────────
        // GAME DETECTION EVENTS
        // ─────────────────────────────────────────────────────────
        private void OnGameStateChanged(bool isActive, string gameName)
        {
            Dispatcher.Invoke(() =>
            {
                _isGameActive = isActive;

                if (isActive)
                {
                    if (IsVoiceSessionActive || _currentState == IslandState.VoiceCompanion) return;
                    GamingSlot.SetGameName(gameName);
                    _perfMonitor?.Start();
                    TransitionTo(IslandState.GamingTelemetry);
                }
                else
                {
                    _perfMonitor?.Stop();
                    GamingSlot.ClearTelemetry();
                    if (_currentState == IslandState.GamingTelemetry)
                    {
                        TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                    }
                    FlushPendingQuietAlertsIfReady();
                }
            });
        }

        private void OnTelemetryUpdated(float gpuTemp, float cpuUsage, int fps)
        {
            Dispatcher.Invoke(() =>
            {
                GamingSlot.UpdateTelemetry(fps, gpuTemp, cpuUsage);
            });
        }

        // ─────────────────────────────────────────────────────────
        // SMART AUTO-HIDE & VISIBILITY CONTROLLER
        // ─────────────────────────────────────────────────────────
        private void UpdateAutoHideInterval()
        {
            int secs = _settingsService?.Settings?.AutoHideDelaySeconds ?? 10;
            if (secs != 5 && secs != 10) secs = 10;
            _autoHideTimer.Interval = TimeSpan.FromSeconds(secs);
        }

        private void ResetAutoHideTimer()
        {
            _autoHideTimer?.Stop();

            if (DictationService.Instance.IsActive) return;
            if (_currentState == IslandState.VoiceCompanion && IsVoiceSessionActive) return;
            if (FocusTimerService.Instance.GetStatus().IsActive || _isShowingTimerCompletion)
            {
                if (_isIslandHidden) RevealIsland(immediate: false);
                return;
            }

            // When music is playing, the compact DynamicIsland pill must remain visible and not auto-hide
            if (_isMediaPlaying || _currentState == IslandState.CompactMusic || _currentState == IslandState.ExpandedMusic)
            {
                if (_isIslandHidden)
                {
                    RevealIsland(immediate: false);
                }
                return;
            }

            if (_settingsService?.Settings != null &&
                _settingsService.Settings.VisibilityMode == IslandVisibilityMode.SmartAutoHide &&
                _currentState == IslandState.Resting &&
                !_isHovering &&
                (IslandContextMenu == null || !IslandContextMenu.IsOpen))
            {
                _autoHideTimer?.Start();
            }
        }

        private void OnAutoHideTimerTick(object? sender, EventArgs e)
        {
            _autoHideTimer.Stop();

            if (DictationService.Instance.IsActive) return;
            if (_currentState == IslandState.VoiceCompanion && IsVoiceSessionActive) return;
            if (FocusTimerService.Instance.GetStatus().IsActive || _isShowingTimerCompletion)
            {
                if (_isIslandHidden) RevealIsland(immediate: false);
                return;
            }

            // Never auto-hide when music is active
            if (_isMediaPlaying || _currentState == IslandState.CompactMusic || _currentState == IslandState.ExpandedMusic)
            {
                return;
            }

            if (_isHovering || TopActivationZone.IsMouseOver || IslandShell.IsMouseOver ||
                (IslandContextMenu != null && IslandContextMenu.IsOpen))
            {
                ResetAutoHideTimer();
                return;
            }

            if (_settingsService.Settings.VisibilityMode is IslandVisibilityMode.SmartAutoHide or IslandVisibilityMode.Hidden)
            {
                HideIsland();
            }
        }

        private void CenterTranscriptPopup()
        {
            if (!TranscriptOverflowPopup.IsOpen) return;
            double barW = IslandShell.ActualWidth;
            double popW = OverflowBorder.ActualWidth;
            if (barW > 0 && popW > 0)
            {
                TranscriptOverflowPopup.HorizontalOffset = (barW - popW) / 2.0;
            }
        }

        private void HideIsland()
        {
            if (_isIslandHidden) return;
            // Only resting state can auto-hide. Music pill must remain visible.
            if (_isMediaPlaying || _currentState != IslandState.Resting) return;
            if (_isHovering || (IslandContextMenu != null && IslandContextMenu.IsOpen)) return;

            _isIslandHidden = true;
            _clockTimer?.Stop();
            TranscriptOverflowPopup.IsOpen = false;

            // Slide upwards leaving ~5px visible at top screen edge (or completely hidden in Hidden mode)
            double targetY = _settingsService.Settings.VisibilityMode == IslandVisibilityMode.Hidden ? -55 : -45;

            var slideAnim = new DoubleAnimation(IslandTranslate.Y, targetY, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            IslandTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);

            // Hide shadow and glow while peeking / hidden
            if (IslandShell.Effect is DropShadowEffect shadow)
            {
                var shadowFade = new DoubleAnimation(shadow.Opacity, 0.0, new Duration(TimeSpan.FromMilliseconds(200)));
                shadow.BeginAnimation(DropShadowEffect.OpacityProperty, shadowFade);
            }
            IslandGlow.Opacity = 0;
        }

        private void RevealIsland(bool immediate = false)
        {
            if (!_isIslandHidden) return;

            _isIslandHidden = false;
            if (_clockTimer != null && !_clockTimer.IsEnabled) _clockTimer.Start();
            _suppressHoverDwell = true; // Prevent dwell timer immediately opening calendar on reveal!

            if (immediate)
            {
                IslandTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                IslandTranslate.Y = 0;
                if (IslandShell.Effect is DropShadowEffect shadow)
                {
                    shadow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
                    shadow.Opacity = 0.55;
                }
            }
            else
            {
                var slideAnim = new DoubleAnimation(IslandTranslate.Y, 0, new Duration(TimeSpan.FromMilliseconds(280)))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                IslandTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);

                if (IslandShell.Effect is DropShadowEffect shadow)
                {
                    var shadowFade = new DoubleAnimation(shadow.Opacity, 0.55, new Duration(TimeSpan.FromMilliseconds(250)));
                    shadow.BeginAnimation(DropShadowEffect.OpacityProperty, shadowFade);
                }
            }

            ResetAutoHideTimer();
        }

        // ─────────────────────────────────────────────────────────
        // CONTEXT MENU & USER PREFERENCES
        // ─────────────────────────────────────────────────────────
        private void OnIslandContextMenuOpened(object sender, RoutedEventArgs e)
        {
            _autoHideTimer?.Stop();
            var s = _settingsService.Settings;
            MenuAutoHide10.IsChecked = s.VisibilityMode == IslandVisibilityMode.SmartAutoHide && s.AutoHideDelaySeconds == 10;
            MenuAutoHide5.IsChecked = s.VisibilityMode == IslandVisibilityMode.SmartAutoHide && s.AutoHideDelaySeconds == 5;
            MenuAlwaysVisible.IsChecked = s.VisibilityMode == IslandVisibilityMode.AlwaysVisible;
            MenuHiddenMode.IsChecked = s.VisibilityMode == IslandVisibilityMode.Hidden;
            MenuMuteMic.IsChecked = s.IsMicrophoneMuted;
            MenuWakeWord.IsChecked = s.IsWakeWordEnabled && !s.IsMicrophoneMuted;
            MenuWakeWord.IsEnabled = !s.IsMicrophoneMuted;
        }

        private void OnIslandContextMenuClosed(object sender, RoutedEventArgs e)
        {
            ResetAutoHideTimer();
        }

        private void OnMenuAutoHide10Click(object sender, RoutedEventArgs e)
        {
            _settingsService.SetVisibilityMode(IslandVisibilityMode.SmartAutoHide, 10);
            UpdateAutoHideInterval();
            ResetAutoHideTimer();
        }

        private void OnMenuAutoHide5Click(object sender, RoutedEventArgs e)
        {
            _settingsService.SetVisibilityMode(IslandVisibilityMode.SmartAutoHide, 5);
            UpdateAutoHideInterval();
            ResetAutoHideTimer();
        }

        private void OnMenuAlwaysVisibleClick(object sender, RoutedEventArgs e)
        {
            _settingsService.SetVisibilityMode(IslandVisibilityMode.AlwaysVisible);
            RevealIsland(immediate: true);
            _autoHideTimer?.Stop();
        }

        private void OnMenuHiddenModeClick(object sender, RoutedEventArgs e)
        {
            _settingsService.SetVisibilityMode(IslandVisibilityMode.Hidden);
            HideIsland();
        }

        private void OnMenuMuteMicClick(object sender, RoutedEventArgs e)
        {
            bool newMuted = !_settingsService.Settings.IsMicrophoneMuted;
            _settingsService.SetMicrophoneMuted(newMuted);
            ApplyMicrophoneState();
        }

        private void OnMenuWakeWordClick(object sender, RoutedEventArgs e)
        {
            if (_settingsService.Settings.IsMicrophoneMuted) return;
            bool newWakeWord = !_settingsService.Settings.IsWakeWordEnabled;
            _settingsService.Settings.IsWakeWordEnabled = newWakeWord;
            _settingsService.Save();
            ApplyMicrophoneState();
        }

        private void OnMenuPreviewBuddyStatesClick(object sender, RoutedEventArgs e)
        {
            _statePreviewTimer?.Stop();
            _sleepIdleTimer?.Stop();
            _failedReturnTimer?.Stop();
            _captionDotsTimer?.Stop();
            _voiceEngine?.StopListening();
            _audioCaptureService.SetRoute(AudioRoute.None);

            if (_currentState != IslandState.VoiceCompanion)
            {
                TransitionTo(IslandState.VoiceCompanion);
            }

            var tour = new (AssistantVisualState State, string Caption)[]
            {
                (AssistantVisualState.Ready, ""),
                (AssistantVisualState.Listening, "Open Chrome and search weather"),
                (AssistantVisualState.Understanding, "Open Chrome and search weather"),
                (AssistantVisualState.Executing, "Opening Chrome"),
                (AssistantVisualState.Error, "Didn't catch that clearly"),
                (AssistantVisualState.Completed, "Glad to help you"),
                (AssistantVisualState.Sleeping, ""),
                (AssistantVisualState.AwaitingConfirmation, "Close this window?"),
                (AssistantVisualState.Ready, "")
            };

            int idx = 0;
            VoiceSlot.SetState(tour[0].State, "", tour[0].Caption);
            VoiceSlot.PlayWakeOvershoot();

            _statePreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
            _statePreviewTimer.Tick += (_, _) =>
            {
                idx++;
                if (idx >= tour.Length)
                {
                    _statePreviewTimer?.Stop();
                    TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                    RearmWakeWordIfEnabled();
                    ResetAutoHideTimer();
                    return;
                }

                var (st, cap) = tour[idx];
                VoiceSlot.SetState(st, "", cap);
                if (st == AssistantVisualState.Listening)
                {
                    VoiceSlot.SetAudioLevel(480);
                }
                else if (st == AssistantVisualState.Executing)
                {
                    VoiceSlot.TriggerStepHop();
                }
            };
            _statePreviewTimer.Start();
        }

        private void OnMenuExitClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                _windowManager?.CenterOnPrimaryMonitor();
            });
        }

        // ─────────────────────────────────────────────────────────
        // CLEANUP
        // ─────────────────────────────────────────────────────────
        private bool IsQuietModeActive()
        {
            if (_isGameActive) return true;
            IntPtr fg = User32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            if (fg == helper.Handle) return false;
            return User32.IsFullscreen(fg);
        }

        private void OnForegroundWindowChangedEvent(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            WindowLayoutService.Instance.RecordForegroundWindow(hwnd);
            if (_pendingQuietAlerts.Count > 0)
            {
                _ = Dispatcher.BeginInvoke(FlushPendingQuietAlertsIfReady);
            }
        }

        private void OnBatteryLowAlert(int percent)
        {
            _ = Dispatcher.BeginInvoke(() => HandleBarAlert($"Battery at {percent}% — plug in soon"));
        }

        private void OnDownloadCompletedAlert(string fileName)
        {
            _ = Dispatcher.BeginInvoke(() => HandleBarAlert($"Download complete: {fileName}"));
        }

        private void HandleBarAlert(string message)
        {
            if (IsQuietModeActive())
            {
                _pendingQuietAlerts.Enqueue(message);
                return;
            }
            ShowTransientBarAlert(message);
        }

        private void FlushPendingQuietAlertsIfReady()
        {
            if (_pendingQuietAlerts.Count == 0 || IsQuietModeActive()) return;
            string next = _pendingQuietAlerts.Dequeue();
            ShowTransientBarAlert(next);
        }

        private void ShowTransientBarAlert(string message)
        {
            RevealIsland(immediate: true);
            if (_currentState != IslandState.VoiceCompanion)
            {
                TransitionTo(IslandState.VoiceCompanion);
            }

            _isShowingBuddyResult = true;
            VoiceSlot.SetState(AssistantVisualState.Ready, "", message);
            ScheduleCaptionFadeOut(TimeSpan.FromSeconds(3.5));

            if (_voiceEngine?.IsListening != true && !_isBrainExecuting)
            {
                ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(3.8));
            }
        }

        private IslandState ResolveNormalPillState()
        {
            if (FocusTimerService.Instance.GetStatus().IsActive || _isShowingTimerCompletion)
                return IslandState.TimerDeck;
            return _isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting;
        }

        private void StartTimerCountdownLoop()
        {
            if (_timerCountdownTick != null && _timerCountdownTick.IsEnabled) return;
            _timerCountdownTick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timerCountdownTick.Tick += (_, _) =>
            {
                var snap = FocusTimerService.Instance.TickCheck();
                if (!snap.IsActive)
                {
                    StopTimerCountdownLoop();
                    return;
                }

                TimerSlot.UpdateCountdown(snap);
                if (!IsVoiceSessionActive &&
                    _currentState != IslandState.VoiceCompanion &&
                    _currentState != IslandState.TimerDeck &&
                    _currentState != IslandState.VolumeHud &&
                    _currentState != IslandState.FileTransfer)
                {
                    TransitionTo(IslandState.TimerDeck);
                }
            };
            _timerCountdownTick.Start();
        }

        private void StopTimerCountdownLoop()
        {
            _timerCountdownTick?.Stop();
            _timerCountdownTick = null;
        }

        private void OnFocusTimerStarted(FocusTimerSnapshot snapshot)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                _isShowingTimerCompletion = false;
                _timerCompletedDismissTimer?.Stop();
                TimerSlot.UpdateCountdown(snapshot);
                StartTimerCountdownLoop();
                RevealIsland(immediate: true);
                if (!_isBrainExecuting && _voiceEngine?.IsListening != true)
                {
                    TransitionTo(IslandState.TimerDeck);
                }
                ResetAutoHideTimer();
            });
        }

        private void OnFocusTimerCancelled()
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                StopTimerCountdownLoop();
                _isShowingTimerCompletion = false;
                _timerCompletedDismissTimer?.Stop();
                if (_currentState == IslandState.TimerDeck)
                {
                    TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                }
                ResetAutoHideTimer();
            });
        }

        private void OnTimerSlotCancelOrDismiss()
        {
            if (_isShowingTimerCompletion)
            {
                DismissTimerCompletion();
                return;
            }
            FocusTimerService.Instance.CancelTimer();
        }

        private void DismissTimerCompletion()
        {
            _isShowingTimerCompletion = false;
            _timerCompletedDismissTimer?.Stop();
            if (_currentState == IslandState.TimerDeck)
            {
                TransitionTo(ResolveNormalPillState());
            }
            ResetAutoHideTimer();
        }

        private void OnFocusTimerCompleted(string label)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                bool quiet = IsQuietModeActive();
                if (!quiet)
                {
                    try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                }

                _isShowingTimerCompletion = true;
                TimerSlot.ShowCompleted(label);
                RevealIsland(immediate: true);
                if (!IsVoiceSessionActive && _currentState != IslandState.VoiceCompanion)
                {
                    TransitionTo(IslandState.TimerDeck);
                }

                _timerCompletedDismissTimer?.Stop();
                _timerCompletedDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
                _timerCompletedDismissTimer.Tick += (_, _) => DismissTimerCompletion();
                _timerCompletedDismissTimer.Start();
            });
        }

        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            FocusTimerService.Instance.TimerCompleted -= OnFocusTimerCompleted;
            FocusTimerService.Instance.TimerStarted -= OnFocusTimerStarted;
            FocusTimerService.Instance.TimerCancelled -= OnFocusTimerCancelled;
            StopTimerCountdownLoop();
            _timerCompletedDismissTimer?.Stop();
            if (_isTrackingActive)
            {
                CompositionTarget.Rendering -= OnCompositionRendering;
                _isTrackingActive = false;
            }

            _autoHideTimer?.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

            WindowsToolRegistry.MicrophoneMuteToggled -= OnToolMuteMicrophone;
            WindowsToolRegistry.WakeWordToggled -= OnToolWakeWordToggled;
            WindowsToolRegistry.OverlayHighlightRequested -= OnOverlayHighlightRequested;
            WindowsToolRegistry.ClearOverlayRequested -= OnClearOverlayRequested;

            _overlayWindow?.Close();

            _clockTimer?.Stop();
            _hoverDwellTimer?.Stop();
            _longHoverTimer?.Stop();
            _assistantCollapseTimer?.Stop();
            TranscriptOverflowPopup.IsOpen = false;

            _alertMonitor?.Dispose();
            if (_foregroundWinEventHook != IntPtr.Zero)
            {
                User32.UnhookWinEvent(_foregroundWinEventHook);
                _foregroundWinEventHook = IntPtr.Zero;
            }
            _windowManager?.Dispose();
            _mediaManager?.Dispose();
            _wakeWordEngine?.Dispose();
            _voiceEngine?.Dispose();
            _audioCaptureService?.Dispose();
            _gameDetector?.Dispose();
            _perfMonitor?.Dispose();
            _volumeService?.Dispose();
            _transferManager?.Dispose();
        }
    }
}
