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
        private DispatcherTimer? _silenceTimer;
        private DispatcherTimer? _postSpeechSilenceTimer;
        private DispatcherTimer? _noSpeechTimer;
        private DispatcherTimer? _assistantCollapseTimer;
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
                _voiceEngine.SpeechDetected += OnSpeechDetected;
                _voiceEngine.VoiceActivityDetected += OnVoiceActivityDetected;
                _voiceEngine.WhisperTimeoutOccurred += OnWhisperTimeoutOccurred;

                // Pre-warm Faster-Whisper sidecar asynchronously
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _voiceEngine.InitializeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"VoiceEngine pre-warm warning: {ex.Message}");
                    }
                });

                // OpenWakeWord Engine (lightweight idle wake word detection)
                _wakeWordEngine = new OpenWakeWordEngine();
                _wakeWordEngine.WakeWordDetected += OnWakeWordDetected;
                VoiceSlot.WakeWordToggleRequested += OnWakeWordToggleRequested;
                VoiceSlot.OverflowTextChanged += OnVoiceOverflowTextChanged;
                FeedbackSlot.EditingStateChanged += isEditing =>
                {
                    _windowManager?.SetInputFocusable(isEditing);
                    if (isEditing)
                    {
                        _noSpeechTimer?.Stop();
                        _assistantCollapseTimer?.Stop();
                        FeedbackSlot.FocusInput();
                    }
                };

                // Wire audio streaming to engines
                _audioCaptureService.WakeWordDataAvailable += (buf, len) => _wakeWordEngine.FeedAudio(buf, len);
                _audioCaptureService.SpeechDataAvailable += (buf, len) => _voiceEngine.FeedAudio(buf, len);

                // Buddy Brain coordinator & Screen Guidance Overlay
                _buddyBrain = new BuddyBrain();
                _buddyBrain.ToolExecuted += (toolName, toolArgs, _) =>
                {
                    _lastExecutedToolName = toolName;
                    _lastExecutedToolArgs = toolArgs;
                };
                _overlayWindow = new OverlayWindow();
                FocusTimerService.Instance.TimerCompleted += OnFocusTimerCompleted;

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
                    _silenceTimer?.Stop();
                _noSpeechTimer?.Stop();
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
                var now = DateTime.UtcNow;
                if ((now - _lastEscapePressUtc) <= TimeSpan.FromMilliseconds(500))
                {
                    _lastEscapePressUtc = DateTime.MinValue;
                    if (_isBrainExecuting)
                    {
                        CancelActiveBrainAndOverlay("Double-tap Escape kill switch");
                        e.Handled = true;
                    }
                }
                else
                {
                    _lastEscapePressUtc = now;
                }
            }
        }

        private void CancelActiveBrainAndOverlay(string reason)
        {
            BuddyDiagnostics.Log("MainWindow", $"Kill switch triggered ({reason}). Cancelling active brain session and clearing overlay.");
            _currentVoiceSessionId++;
            _isBrainExecuting = false;
            _postSpeechSilenceTimer?.Stop();
            _noSpeechTimer?.Stop();
            _silenceTimer?.Stop();
            _activeBrainCts?.Cancel();
            _overlayWindow?.ClearHighlight();
            FeedbackSlot.ClearContext();
            TranscriptOverflowPopup.IsOpen = false;
            VoiceSlot.SetState(AssistantVisualState.Ready, "Cancelled", "");
            ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(1.5));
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
            else if (_currentState == IslandState.VoiceCompanion)
            {
                if (DictationService.Instance.IsActive || IsVoiceSessionActive) return;
                TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
                ResetAutoHideTimer();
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
                // When system/hardware volume is changed, temporarily show the volume HUD
                if (_currentState != IslandState.VolumeHud)
                {
                    _preVolumeState = _currentState;
                    TransitionTo(IslandState.VolumeHud);
                }
                VolumeSlot.UpdateVolume(volumePercent, isMuted);
            });
        }

        // ─────────────────────────────────────────────────────────
        // STATE MACHINE — Central transition controller
        // ─────────────────────────────────────────────────────────
        public void TransitionTo(IslandState newState)
        {
            if (_isAnimating || newState == _currentState) return;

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
                IslandState.FileTransfer)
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

            IslandGlow.BeginAnimation(WidthProperty, widthTimeline);
            IslandGlow.BeginAnimation(HeightProperty, heightTimeline);

            // Synchronize CornerRadius & geometric clip for IslandShell, IslandGlow, InnerGradientOverlay, and ContentGrid
            var targetRadius = new CornerRadius(target.CornerRadius);
            AnimateCornerRadius(IslandShell.CornerRadius, targetRadius, duration.TimeSpan, target);

            // ── Step 4: Animate Glow & Inner Gradient Visibility (Expanded states only) ──
            bool enableGlow = IsGlowState(newState);
            double targetGlowOpacity = enableGlow ? 0.95 : 0.0;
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
                IslandGlow.CornerRadius = cr;
                InnerGradientOverlay.CornerRadius = cr;

                double curW = startW + (targetDims.Width - startW) * easedT;
                double curH = startH + (targetDims.Height - startH) * easedT;
                ContentGrid.Clip = new RectangleGeometry(new Rect(0, 0, curW, curH), radius, radius);

                if (t >= 1.0)
                {
                    timer.Stop();
                    IslandShell.CornerRadius = to;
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
                if (info.IsPlaying && _currentState == IslandState.Resting && !_isGameActive)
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
                    RevealIsland(immediate: false);
                    _autoHideTimer?.Stop();

                    if (_currentState == IslandState.Resting && !_isGameActive)
                    {
                        TransitionTo(IslandState.CompactMusic);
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
                // Do not interrupt active full-screen gaming telemetry
                if (_isGameActive) return;

                // Capture last non-Buddy foreground window before activating
                IntPtr fg = User32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    User32.GetWindowThreadProcessId(fg, out uint pid);
                    if (pid != 0 && pid != (uint)Environment.ProcessId)
                    {
                        _lastNonBuddyHwnd = fg;
                    }
                }

                BuddyDiagnostics.Log("MainWindow", $"Activating Buddy (Trigger: {(byWakeWord ? "Hey Buddy" : "Ctrl+Q")}).");

                // 1. Reveal island immediately if hidden
                RevealIsland(immediate: true);

                // 2. Cancel pending collapse, silence, and auto-hide timers
                _autoHideTimer?.Stop();
                _assistantCollapseTimer?.Stop();
                _silenceTimer?.Stop();
                _noSpeechTimer?.Stop();
                _noSpeechTimer?.Stop();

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
                if (_currentState != IslandState.VoiceCompanion)
                {
                    TransitionTo(IslandState.VoiceCompanion);
                }

                // 7. Update UI to Listening state and open mic immediately (zero greeting delay)
                VoiceSlot.SetState(AssistantVisualState.Listening);
                BuddyDiagnostics.Log("MainWindow", "State -> LISTENING");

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

                _silenceTimer?.Stop();
                _noSpeechTimer?.Stop();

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
                        BuddyDiagnostics.Log("MainWindow", "User commanded: stop dictation.");
                        DictationService.Instance.Stop("phrase_stop_dictation");
                        _silenceTimer?.Stop();
                _noSpeechTimer?.Stop();
                        _assistantCollapseTimer?.Stop();
                        _voiceEngine.StopListening();
                        _audioCaptureService.SetRoute(AudioRoute.None);
                        VoiceSlot.SetState(AssistantVisualState.Ready, "Dictation stopped", "");
                        ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(1.5));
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
                    _silenceTimer?.Stop();
                _noSpeechTimer?.Stop();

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

                    BuddyDiagnostics.Log("MainWindow", "Speech recognition empty or unk after repeat. Returning to Ready.");
                    VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, text, "Didn't hear clearly. Please repeat or press Ctrl+Q.");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(2.0));
                    return;
                }

                // Explicit continuous-session exit phrases (checked before Case A/B/C and BuddyBrain)
                static string NormalizeExitPhrase(string? value) =>
                    (value ?? string.Empty).Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();

                static bool IsSessionExitPhrase(string? candidate) =>
                    NormalizeExitPhrase(candidate) is
                        "stop listening" or "stop buddy" or "close buddy" or "exit buddy" or
                        "close lara" or "exit lara" or "that's all" or "thats all" or
                        "goodbye" or "bye buddy" or "bye" or "close yourself";

                string normalizedForExit = BuddySpeechNormalizer.Normalize(text, confidence).NormalizedTranscript;
                if (IsSessionExitPhrase(text) || IsSessionExitPhrase(normalizedForExit))
                {
                    BuddyDiagnostics.Log("MainWindow", $"User commanded session exit: \"{text}\" (normalized: \"{normalizedForExit}\").");
                    _voiceEngine.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    _silenceTimer?.Stop();
                    _postSpeechSilenceTimer?.Stop();
                    _noSpeechTimer?.Stop();
                    _buddyBrain?.ClearPendingConfirmation();
                    VoiceSlot.SetState(AssistantVisualState.Ready, "Session ended", "");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(0.6));
                    return;
                }

                // Confidence separation & calibration (Phase 5) + standalone local AutoCorrectionService
                double asrConfidence = confidence;
                var autoCorrection = DynamicIsland.App.Learning.Services.AutoCorrectionService.Instance
                    .Correct(text, asrConfidence);
                string effectiveText = autoCorrection.CorrectedTranscript;
                var normResult = BuddySpeechNormalizer.Normalize(effectiveText, asrConfidence);
                if (autoCorrection.WasCorrected)
                {
                    BuddyDiagnostics.Log("MainWindow", $"[AutoCorrection] Raw='{text}' -> Corrected='{effectiveText}'");
                    BuddyDiagnostics.LogBrainTrace("MainWindow", $"[AutoCorrection] Raw='{text}' Corrected='{effectiveText}' Sources=[{string.Join(",", autoCorrection.AppliedSources)}]");
                }
                string normalizedText = normResult.NormalizedTranscript;

                bool isDeterministic = BuddyBrain.IsDeterministicCommand(normalizedText) || BuddyBrain.IsDeterministicCommand(text);

                // Case A: Truly unintelligible ASR (< 0.25) -> allow deterministic/fuzzy command guesses before rejecting
                if (asrConfidence < 0.25)
                {
                    if (isDeterministic)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"Low confidence ({asrConfidence:F2}) but matched deterministic command \"{normalizedText}\". Routing to BuddyBrain.");
                    }
                    else if (BuddyBrain.TryGuessIntendedCommand(normalizedText, out string guessedCmd))
                    {
                        BuddyDiagnostics.Log("MainWindow", $"Low confidence ({asrConfidence:F2}) for \"{text}\" -> guessing \"{guessedCmd}\".");
                        _consecutiveRepeatPrompts = 0;
                        _buddyBrain.SetPendingClarification(guessedCmd);
                        VoiceSlot.SetState(AssistantVisualState.AwaitingConfirmation, text, $"I guess you're trying to say \"{guessedCmd}\".");
                        _voiceEngine.StartListening();
                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                        _speechStopwatch.Restart();
                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ConfirmationNoSpeechTimeout);
                        return;
                    }
                    else if (_consecutiveRepeatPrompts < 1)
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
                        BuddyDiagnostics.Log("MainWindow", $"Acoustic confidence too low ({asrConfidence:F2}) for \"{text}\". Requesting repeat.");
                        VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, text, "Didn't hear clearly. Please repeat or press Ctrl+Q.");
                        ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(2.0));
                        return;
                    }
                }

                _consecutiveRepeatPrompts = 0;

                // Case B: Normalizer explicitly detected phonetic ambiguity requiring clarification
                if (normResult.RequiresClarification && !string.IsNullOrEmpty(normResult.ClarificationTarget) && string.IsNullOrEmpty(_buddyBrain.PendingAction))
                {
                    string prompt = normResult.ClarificationPrompt ?? $"Did you mean \"{normResult.ClarificationTarget}\"?";
                    BuddyDiagnostics.Log("MainWindow", $"Normalizer flagged ambiguity: \"{text}\" -> \"{normResult.ClarificationTarget}\". Triggering clarification.");
                    VoiceSlot.SetState(AssistantVisualState.AwaitingConfirmation, prompt, "Say 'yes' to proceed, 'no' to cancel, or say your command again.");
                    _buddyBrain.SetPendingClarification(normResult.ClarificationTarget);

                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _speechStopwatch.Restart();
                    StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ConfirmationNoSpeechTimeout);
                    return;
                }

                // Case C: Non-deterministic conversational / complex query with low confidence (< 0.60)
                if (!isDeterministic && asrConfidence < 0.60 && string.IsNullOrEmpty(_buddyBrain.PendingAction))
                {
                    BuddyDiagnostics.Log("MainWindow", $"Uncertain conversational speech ({asrConfidence:F2}): \"{text}\". Triggering clarification step.");
                    string prompt = $"Did you mean \"{text}\"?";
                    VoiceSlot.SetState(AssistantVisualState.AwaitingConfirmation, prompt, "Say 'yes' to proceed, 'no' to cancel, or say your command again.");
                    _buddyBrain.SetPendingClarification(text);

                    _voiceEngine.StartListening();
                    _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                    _speechStopwatch.Restart();
                    StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ConfirmationNoSpeechTimeout);
                    return;
                }

                // Case D: Deterministic unambiguous command or high-confidence intent
                // Safe deterministic commands execute directly (<15ms) without prompting "Did you mean open chrome?".
                // Dangerous commands retain confirmation inside BuddyBrain.

                var token = sessionCts.Token;
                _lastExecutedToolName = null;
                _lastExecutedToolArgs = null;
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
                                        VoiceSlot.SetState(AssistantVisualState.Completed, progress.DisplayText, progress.ResultText);
                                        FeedbackSlot.SetInteractionContext(
                                            text,
                                            progress.ResultText ?? string.Empty,
                                            _lastExecutedToolName,
                                            _lastExecutedToolArgs,
                                            progress.ResultText,
                                            succeeded: true);
                                        if (FeedbackSlot.Visibility == Visibility.Visible)
                                        {
                                            TranscriptOverflowPopup.IsOpen = true;
                                        }
                                        _voiceEngine.StartListening();
                                        _audioCaptureService.SetRoute(AudioRoute.SpeechRecognition);
                                        _speechStopwatch.Restart();
                                        StartSessionTimeout(noSpeechTimeout: VoiceEndpointingPolicy.ContinuousSessionIdleTimeout);
                                        break;
                                    case BrainState.Error:
                                        if (DictationService.Instance.IsActive)
                                        {
                                            VoiceSlot.SetState(AssistantVisualState.Dictation, progress.DisplayText, progress.ResultText);
                                            break;
                                        }
                                        VoiceSlot.SetState(AssistantVisualState.Error, progress.DisplayText, progress.ResultText);
                                        ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(4.0));
                                        break;
                                    case BrainState.AwaitingConfirmation:
                                        if (DictationService.Instance.IsActive)
                                        {
                                            break;
                                        }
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
                            VoiceSlot.SetState(AssistantVisualState.Error, text, $"Error: {ex.Message}");
                            ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(3.5));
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
                if (_currentState == IslandState.VoiceCompanion && _voiceEngine.IsListening)
                {
                    VoiceSlot.SetPartialText(text);
                }
            });
        }

        private void OnListeningStateChanged(bool isListening)
        {
            Dispatcher.Invoke(() =>
            {
                if (!isListening)
                {
                    _postSpeechSilenceTimer?.Stop();
                }

                if (DictationService.Instance.IsActive) return;
                if (isListening && _currentState == IslandState.VoiceCompanion)
                {
                    VoiceSlot.SetState(AssistantVisualState.Listening);
                }
            });
        }

        private void StartSessionTimeout(TimeSpan? timeout = null, TimeSpan? noSpeechTimeout = null)
        {
            _silenceTimer?.Stop();
            _postSpeechSilenceTimer?.Stop();
            _noSpeechTimer?.Stop();

            var interval = VoiceEndpointingPolicy.ResolveMaxSessionTimeout(timeout, DictationService.Instance.IsActive);
            if (!DictationService.Instance.IsActive)
            {
                var effectiveNoSpeechTimeout = noSpeechTimeout ?? VoiceEndpointingPolicy.DefaultNoSpeechTimeout;
                // Arm no-speech timer to detect silence early before speech starts
                _noSpeechTimer = new DispatcherTimer { Interval = effectiveNoSpeechTimeout };
                _noSpeechTimer.Tick += (s, e) =>
                {
                    _noSpeechTimer.Stop();
                    _postSpeechSilenceTimer?.Stop();
                    _silenceTimer?.Stop();

                    if (_currentState == IslandState.VoiceCompanion)
                    {
                        BuddyDiagnostics.Log("MainWindow", $"No-speech timeout ({effectiveNoSpeechTimeout.TotalSeconds:0.#}s) elapsed without detected speech. Recovering session to Ready.");
                        _voiceEngine?.StopListening();
                        _audioCaptureService.SetRoute(AudioRoute.None);
                        _buddyBrain?.ClearPendingConfirmation();
                        VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, "No-speech timeout", "No speech detected. Press Ctrl+Q to try again.");
                        ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(2.0));
                    }
                };
                _noSpeechTimer.Start();
            }

            _silenceTimer = new DispatcherTimer { Interval = interval };
            _silenceTimer.Tick += (s, e) =>
            {
                _noSpeechTimer?.Stop();
                _postSpeechSilenceTimer?.Stop();
                _silenceTimer.Stop();
                if (DictationService.Instance.IsActive)
                {
                    BuddyDiagnostics.Log("MainWindow", "Dictation silence timeout (60s) reached. Turning dictation off.");
                    DictationService.Instance.Stop("silence_timeout_60s");
                    _voiceEngine?.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    VoiceSlot.SetState(AssistantVisualState.Ready, "Dictation off (timeout)", "");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(1.5));
                    return;
                }

                if (_currentState == IslandState.VoiceCompanion)
                {
                    BuddyDiagnostics.Log("MainWindow", $"Max recording safety cap ({interval.TotalSeconds:F0}s) reached. Recovering session to Ready.");
                    _voiceEngine?.StopListening();
                    _audioCaptureService.SetRoute(AudioRoute.None);
                    _buddyBrain?.ClearPendingConfirmation();
                    VoiceSlot.SetState(AssistantVisualState.RecognitionFailed, "Session timeout", $"Session timed out ({interval.TotalSeconds:F0}s). Press Ctrl+Q to try again.");
                    ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(2.0));
                }
            };
            _silenceTimer.Start();
        }

        private void OnSpeechDetected()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_noSpeechTimer != null && _noSpeechTimer.IsEnabled)
                {
                    _noSpeechTimer.Stop();
                    BuddyDiagnostics.Log("MainWindow", "Voice activity detected - stopped no-speech timer.");
                }
            });
        }

        private void OnVoiceActivityDetected()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion || DictationService.Instance.IsActive || !_voiceEngine.IsListening)
                    return;

                _noSpeechTimer?.Stop();

                if (_postSpeechSilenceTimer == null)
                {
                    _postSpeechSilenceTimer = new DispatcherTimer
                    {
                        Interval = VoiceEndpointingPolicy.DefaultSilenceAfterSpeech
                    };
                    _postSpeechSilenceTimer.Tick += (s, e) =>
                    {
                        _postSpeechSilenceTimer.Stop();
                        if (_currentState == IslandState.VoiceCompanion && _voiceEngine.IsListening)
                        {
                            BuddyDiagnostics.Log("MainWindow", $"Post-speech silence endpointing ({VoiceEndpointingPolicy.DefaultSilenceAfterSpeech.TotalSeconds:F1}s) elapsed. Stopping listening.");
                            _voiceEngine.StopListening();
                            _audioCaptureService.SetRoute(AudioRoute.None);
                            VoiceSlot.SetState(AssistantVisualState.Understanding, "Processing...", "Finalizing speech...");
                        }
                    };
                }

                _postSpeechSilenceTimer.Stop();
                _postSpeechSilenceTimer.Start();
            });
        }

        private void OnVoiceOverflowTextChanged(string? speechText, string? resultText, bool show)
        {
            if (_currentState != IslandState.VoiceCompanion || _isIslandHidden)
            {
                TranscriptOverflowPopup.IsOpen = false;
                return;
            }

            if (FeedbackSlot.IsEditingCorrection)
            {
                TranscriptOverflowPopup.IsOpen = true;
                return;
            }

            if (!show)
            {
                OverflowSpeechText.Visibility = Visibility.Collapsed;
                OverflowResultText.Visibility = Visibility.Collapsed;
                TranscriptOverflowPopup.IsOpen = FeedbackSlot.Visibility == Visibility.Visible;
                return;
            }

            if (!string.IsNullOrWhiteSpace(speechText))
            {
                OverflowSpeechText.Text = speechText.Trim();
                OverflowSpeechText.Visibility = Visibility.Visible;
            }
            else
            {
                OverflowSpeechText.Visibility = Visibility.Collapsed;
            }

            if (!string.IsNullOrWhiteSpace(resultText))
            {
                OverflowResultText.Text = resultText.Trim();
                OverflowResultText.Visibility = Visibility.Visible;
            }
            else
            {
                OverflowResultText.Visibility = Visibility.Collapsed;
            }

            TranscriptOverflowPopup.IsOpen =
                OverflowSpeechText.Visibility == Visibility.Visible ||
                OverflowResultText.Visibility == Visibility.Visible;
        }

        private void OnWhisperTimeoutOccurred()
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_currentState != IslandState.VoiceCompanion) return;
                _noSpeechTimer?.Stop();
                _silenceTimer?.Stop();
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
            FeedbackSlot.IsEditingCorrection ||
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
                FeedbackSlot.ClearContext();

                VoiceSlot.SetState(AssistantVisualState.Ready);

                // Morph back to resting or compact music
                if (_currentState == IslandState.VoiceCompanion)
                {
                    TransitionTo(_isMediaPlaying ? IslandState.CompactMusic : IslandState.Resting);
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

        private void HideIsland()
        {
            if (_isIslandHidden) return;
            // Only resting state can auto-hide. Music pill must remain visible.
            if (_isMediaPlaying || _currentState != IslandState.Resting) return;
            if (_isHovering || (IslandContextMenu != null && IslandContextMenu.IsOpen)) return;

            _isIslandHidden = true;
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
        private void OnFocusTimerCompleted(string label)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    System.Media.SystemSounds.Exclamation.Play();
                }
                catch { }

                RevealIsland(immediate: true);
                if (_currentState != IslandState.VoiceCompanion)
                {
                    TransitionTo(IslandState.VoiceCompanion);
                }
                VoiceSlot.SetState(AssistantVisualState.Completed, "Timer Complete", $"{label} finished!");
                ScheduleAssistantReturnToReady(TimeSpan.FromSeconds(4.0));
            });
        }

        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            FocusTimerService.Instance.TimerCompleted -= OnFocusTimerCompleted;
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
            _silenceTimer?.Stop();
            _postSpeechSilenceTimer?.Stop();
            _assistantCollapseTimer?.Stop();
            TranscriptOverflowPopup.IsOpen = false;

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
