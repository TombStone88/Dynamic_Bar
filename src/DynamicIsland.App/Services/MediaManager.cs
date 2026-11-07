using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Manages system-wide media playback state via the Windows
    /// GlobalSystemMediaTransportControlsSessionManager (GSMTC) API.
    /// Exposes the current track metadata, playback controls, and fires
    /// change events on the WPF dispatcher thread.
    /// </summary>
    public sealed class MediaManager : IDisposable
    {
        // ── Events ──────────────────────────────────────────────────────
        /// <summary>Raised when track metadata (title / artist / art) changes.</summary>
        public event Action<MediaInfo>? MediaChanged;

        /// <summary>Raised when the playback state (playing / paused) changes.</summary>
        public event Action<bool>? PlaybackStateChanged;

        /// <summary>Raised on every timeline tick (~500 ms) with the latest position.</summary>
        public event Action<TimeSpan, TimeSpan>? TimelineUpdated;

        // ── Private state ───────────────────────────────────────────────
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _timelineTimer;
        private readonly DispatcherTimer _sessionPollTimer;
        private readonly List<GlobalSystemMediaTransportControlsSession> _trackedSessions = new();
        private readonly object _sessionsLock = new();
        private readonly object _lock = new();

        private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
        private GlobalSystemMediaTransportControlsSession? _currentSession;
        private MediaInfo _currentMedia = new();
        private TimeSpan _timelineBasePosition;
        private TimeSpan _timelineStartTime;
        private TimeSpan _timelineEndTime;
        private DateTimeOffset _timelineLastUpdated;
        private DateTimeOffset _lastObservedLastUpdated;
        private double _playbackRate = 1.0;
        private bool _isPlaying;
        private bool _isTimelineActive;
        private bool _disposed;

        // ── Constructor ─────────────────────────────────────────────────
        public MediaManager()
        {
            _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

            _timelineTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _timelineTimer.Tick += OnTimelineTick;

            _sessionPollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1000)
            };
            _sessionPollTimer.Tick += OnSessionPollTick;
        }

        // ── Initialisation ──────────────────────────────────────────────
        /// <summary>
        /// Asynchronously initialises the GSMTC session manager and subscribes
        /// to session-change events. Call once during application startup.
        /// </summary>
        public async Task InitializeAsync()
        {
            try
            {
                _sessionManager = await GlobalSystemMediaTransportControlsSessionManager
                    .RequestAsync()
                    .AsTask()
                    .ConfigureAwait(false);

                _sessionManager.CurrentSessionChanged += OnCurrentSessionChanged;
                _sessionManager.SessionsChanged += OnSessionsChanged;

                RefreshTrackedSessions();
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);

                SafeInvokeOnDispatcher(() =>
                {
                    if (!_sessionPollTimer.IsEnabled)
                        _sessionPollTimer.Start();
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] InitializeAsync failed: {ex}");
            }
        }

        // ── Public API ──────────────────────────────────────────────────

        /// <summary>Returns a snapshot of the current media information.</summary>
        public MediaInfo GetCurrentMedia()
        {
            lock (_lock)
            {
                // Return a shallow copy so callers don't hold a reference to our live object.
                return new MediaInfo
                {
                    Title      = _currentMedia.Title,
                    Artist     = _currentMedia.Artist,
                    AlbumTitle = _currentMedia.AlbumTitle,
                    AlbumArt   = _currentMedia.AlbumArt,
                    Position   = _currentMedia.Position,
                    Duration   = _currentMedia.Duration,
                    IsPlaying  = _currentMedia.IsPlaying,
                    SourceApp  = _currentMedia.SourceApp
                };
            }
        }

        /// <summary>Sends a Play request to the current media session.</summary>
        public async Task Play()
        {
            try
            {
                var session = _currentSession;
                if (session is not null)
                {
                    await session.TryPlayAsync().AsTask().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] Play failed: {ex}");
            }
        }

        /// <summary>Sends a Pause request to the current media session.</summary>
        public async Task Pause()
        {
            try
            {
                var session = _currentSession;
                if (session is not null)
                {
                    await session.TryPauseAsync().AsTask().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] Pause failed: {ex}");
            }
        }

        /// <summary>Sends a Skip-Next request to the current media session.</summary>
        public async Task SkipNext()
        {
            try
            {
                var session = _currentSession;
                if (session is not null)
                {
                    await session.TrySkipNextAsync().AsTask().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] SkipNext failed: {ex}");
            }
        }

        /// <summary>Sends a Skip-Previous request to the current media session.</summary>
        public async Task SkipPrevious()
        {
            try
            {
                var session = _currentSession;
                if (session is not null)
                {
                    await session.TrySkipPreviousAsync().AsTask().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] SkipPrevious failed: {ex}");
            }
        }

        /// <summary>Seeks to the specified position in the current media session.</summary>
        public async Task SeekTo(TimeSpan position)
        {
            try
            {
                var session = _currentSession;
                if (session is not null)
                {
                    lock (_lock)
                    {
                        _timelineBasePosition = position;
                        _timelineLastUpdated = DateTimeOffset.UtcNow;
                        _lastObservedLastUpdated = DateTimeOffset.UtcNow;
                        _currentMedia.Position = ClampPosition(position);
                    }

                    await _dispatcher.InvokeAsync(RaiseTimelineUpdated);

                    await session.TryChangePlaybackPositionAsync(position.Ticks).AsTask().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] SeekTo failed: {ex}");
            }
        }

        /// <summary>
        /// Controls whether the high-frequency timeline update timer is active.
        /// Enabled when the expanded music deck is visible to avoid unnecessary background polling.
        /// </summary>
        public void SetTimelineActive(bool active)
        {
            lock (_lock)
            {
                _isTimelineActive = active;
                if (active)
                {
                    RefreshTimeline();
                    if (_isPlaying && !_timelineTimer.IsEnabled)
                    {
                        _timelineTimer.Start();
                    }
                }
                else
                {
                    _timelineTimer.Stop();
                }
            }

            if (active)
            {
                _dispatcher.InvokeAsync(RaiseTimelineUpdated);
            }
        }

        // ── Session classification & management ─────────────────────────

        /// <summary>
        /// Determines whether an application ID corresponds to a dedicated video player.
        /// </summary>
        public static bool IsDedicatedVideoPlayer(string? sourceAppId)
        {
            if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
            string appLower = sourceAppId.ToLowerInvariant();

            return appLower.Contains("potplayer") ||
                   appLower.Contains("mpc-hc") ||
                   appLower.Contains("mpc-be") ||
                   appLower.Contains("kmplayer") ||
                   appLower.Contains("netflix") ||
                   appLower.Contains("primevideo") ||
                   appLower.Contains("disneyplus") ||
                   appLower.Contains("hulu");
        }

        /// <summary>
        /// Determines whether an application ID corresponds to an explicitly supported dedicated music player.
        /// </summary>
        public static bool IsDedicatedMusicPlayer(string? sourceAppId)
        {
            if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
            string appLower = sourceAppId.ToLowerInvariant();

            return appLower.Contains("spotify") ||
                   appLower.Contains("applemusic") ||
                   appLower.Contains("apple.music") ||
                   appLower.Contains("tidal") ||
                   appLower.Contains("amazonmusic") ||
                   appLower.Contains("deezer") ||
                   appLower.Contains("youtubemusic") ||
                   appLower.Contains("ytmdesktop") ||
                   appLower.Contains("musicbee") ||
                   appLower.Contains("foobar") ||
                   appLower.Contains("aimp") ||
                   appLower.Contains("itunes") ||
                   appLower.Contains("winamp") ||
                   appLower.Contains("dopamine") ||
                   appLower.Contains("cider") ||
                   appLower.Contains("quodlibet") ||
                   appLower.Contains("audacious") ||
                   appLower.Contains("zunemusic") ||
                   appLower.Contains("microsoft.media.player");
        }

        /// <summary>
        /// Determines whether an application ID corresponds to a web browser.
        /// </summary>
        public static bool IsBrowserApp(string? sourceAppId)
        {
            if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
            string appLower = sourceAppId.ToLowerInvariant();

            return appLower.Contains("msedge") ||
                   appLower.Contains("edge") ||
                   appLower.Contains("chrome") ||
                   appLower.Contains("brave") ||
                   appLower.Contains("firefox") ||
                   appLower.Contains("opera") ||
                   appLower.Contains("vivaldi") ||
                   appLower.Contains("arc");
        }

        /// <summary>
        /// Validates whether a GSMTC session belongs to a supported music application or web browser.
        /// </summary>
        public static bool IsSupportedMusicApp(GlobalSystemMediaTransportControlsSession? session)
        {
            if (session == null) return false;

            string sourceApp = string.Empty;
            try
            {
                sourceApp = session.SourceAppUserModelId ?? string.Empty;
            }
            catch
            {
                return false;
            }

            return IsSupportedMusicApp(sourceApp);
        }

        /// <summary>
        /// Validates whether an application ID belongs to a supported music application or web browser.
        /// </summary>
        public static bool IsSupportedMusicApp(string? sourceAppId)
        {
            if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
            string appLower = sourceAppId.ToLowerInvariant();

            if (IsDedicatedVideoPlayer(appLower)) return false;
            if (IsDedicatedMusicPlayer(appLower)) return true;
            if (IsBrowserApp(appLower)) return true;
            if (appLower.Contains("vlc")) return true;

            return false;
        }

        /// <summary>
        /// Evaluates session metadata, playback type, and source app ID to determine whether
        /// the session represents music playback (Spotify, Apple Music, YouTube songs, YouTube Music, SoundCloud, Bandcamp, etc.)
        /// or video/movie playback (movies, tutorials, gaming videos, ordinary YouTube videos, Netflix, VLC movie playback).
        /// </summary>
        public static bool IsMusicSession(
            string? sourceAppId,
            Windows.Media.MediaPlaybackType? playbackType,
            string? title,
            string? artist,
            string? albumTitle)
        {
            string app = (sourceAppId ?? string.Empty).Trim().ToLowerInvariant();
            string t = (title ?? string.Empty).Trim();
            string a = (artist ?? string.Empty).Trim();
            string alb = (albumTitle ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(t) && string.IsNullOrEmpty(a))
            {
                return false;
            }

            // 1. Strictly block dedicated video players (Netflix, Prime Video, PotPlayer, etc.)
            if (IsDedicatedVideoPlayer(app))
            {
                return false;
            }

            // 2. Handle VLC Media Player (distinguish audio files from video/movie playback)
            if (app.Contains("vlc"))
            {
                if (playbackType.HasValue && playbackType.Value == Windows.Media.MediaPlaybackType.Video)
                {
                    return false;
                }

                if (HasVideoFileExtension(t) || HasMovieReleaseMarkers(t))
                {
                    return false;
                }

                if (playbackType.HasValue && playbackType.Value == Windows.Media.MediaPlaybackType.Music && !string.IsNullOrEmpty(t))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(t))
                {
                    return true;
                }

                if (HasAudioFileExtension(t))
                {
                    return true;
                }

                return false;
            }

            // 3. Dedicated desktop music players (Spotify, Apple Music, TIDAL, Deezer, etc.)
            if (IsDedicatedMusicPlayer(app))
            {
                return true;
            }

            // 4. Clean title by stripping trailing " - YouTube" if present (do not reject simply because of suffix)
            string cleanTitle = t;
            if (cleanTitle.EndsWith(" - YouTube", StringComparison.OrdinalIgnoreCase))
            {
                cleanTitle = cleanTitle.Substring(0, cleanTitle.Length - " - YouTube".Length).Trim();
            }

            // 5. Exclude explicit movies, tutorials, gaming videos, news, and streaming video site suffixes
            if (HasVideoExclusionMarker(cleanTitle))
            {
                return false;
            }

            // 6. Explicit PlaybackType == Music -> Accept (unless marked as video exclusion above)
            if (playbackType.HasValue && playbackType.Value == Windows.Media.MediaPlaybackType.Music)
            {
                return !string.IsNullOrEmpty(cleanTitle) || !string.IsNullOrEmpty(a);
            }

            // 7. Structured album metadata (YouTube Music, Spotify Web, Apple Music Web, Deezer, etc.)
            bool hasValidAlbum = !string.IsNullOrWhiteSpace(alb) &&
                                 !alb.Equals("YouTube", StringComparison.OrdinalIgnoreCase) &&
                                 !alb.Equals("Video", StringComparison.OrdinalIgnoreCase);

            if (hasValidAlbum && !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(cleanTitle))
            {
                return true;
            }

            // 8. Positive music markers (tags like (Lyrics), (Official Music Video), (Audio), music channels, topic channels)
            if (HasMusicMarker(cleanTitle, a, alb))
            {
                return true;
            }

            // 9. Standard YouTube song naming convention: "Artist - Song Title"
            if (HasArtistTrackSeparator(cleanTitle))
            {
                return true;
            }

            return false;
        }

        private static bool HasVideoExclusionMarker(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string lower = title.ToLowerInvariant();

            // Movie & TV series markers
            if (lower.Contains("full movie") ||
                lower.Contains("full film") ||
                lower.Contains("short film") ||
                lower.Contains("official trailer") ||
                lower.Contains("teaser trailer") ||
                lower.Contains("movie clip") ||
                lower.Contains("season ") ||
                lower.Contains("episode ") ||
                lower.Contains("ep. ") ||
                lower.Contains("s01") || lower.Contains("s02") || lower.Contains("s03") ||
                lower.Contains("s04") || lower.Contains("s05") || lower.Contains("s06") ||
                lower.Contains("e01") || lower.Contains("e02") || lower.Contains("e03") ||
                lower.Contains("1080p") || lower.Contains("2160p") || lower.Contains("4k hdr") ||
                lower.Contains("bluray") || lower.Contains("blu-ray") || lower.Contains("web-dl") ||
                lower.Contains("dvdrip"))
            {
                return true;
            }

            // Tutorial & educational markers
            if (lower.StartsWith("how to ") ||
                lower.Contains("how to ") ||
                lower.Contains("full course") ||
                lower.Contains("crash course") ||
                lower.Contains("for beginners") ||
                lower.Contains("walkthrough") ||
                lower.Contains("gameplay") ||
                lower.Contains("speedrun") ||
                lower.Contains("playthrough") ||
                lower.Contains("let's play") ||
                lower.Contains("benchmark"))
            {
                return true;
            }

            // News, sports & talk markers
            if (lower.Contains("match highlights") ||
                lower.Contains("press conference") ||
                lower.Contains("breaking news") ||
                lower.Contains("podcast") ||
                lower.Contains("interview with") ||
                lower.Contains("ted talk"))
            {
                return true;
            }

            // Streaming services non-music suffixes
            if (lower.Contains("| netflix") ||
                lower.Contains("| prime video") ||
                lower.Contains("| disney+") ||
                lower.Contains("| hulu") ||
                lower.Contains("| hbo max") ||
                lower.Contains("| max") ||
                lower.Contains("| twitch") ||
                lower.Contains("| peacock") ||
                lower.Contains("| vimeo"))
            {
                return true;
            }

            return false;
        }

        private static bool HasMusicMarker(string title, string artist, string album)
        {
            string t = title.ToLowerInvariant();
            string a = artist.ToLowerInvariant();
            string alb = album.ToLowerInvariant();

            // Common YouTube and browser music tags
            if (t.Contains("(lyrics)") || t.Contains("[lyrics]") ||
                t.Contains("lyric video") || t.Contains("lyrics video") ||
                t.Contains("(official video)") || t.Contains("[official video]") ||
                t.Contains("(official music video)") || t.Contains("[official music video]") ||
                t.Contains("(music video)") || t.Contains("[music video]") ||
                t.Contains("(official audio)") || t.Contains("[official audio]") ||
                t.Contains("(audio)") || t.Contains("[audio]") ||
                t.Contains("(visualizer)") || t.Contains("[visualizer]") ||
                t.Contains("official visualizer") ||
                t.Contains("(mv)") || t.Contains("[mv]") ||
                t.Contains("(m/v)") || t.Contains("[m/v]") ||
                t.Contains("(live)") || t.Contains("[live]") ||
                t.Contains("(acoustic)") || t.Contains("[acoustic]") ||
                t.Contains("(remix)") || t.Contains("[remix]") ||
                t.Contains("(cover)") || t.Contains("[cover]") ||
                t.Contains("feat.") || t.Contains("ft.") || t.Contains("featuring") ||
                t.Contains("(prod.") || t.Contains("prod. by") ||
                t.Contains("(slowed + reverb)") || t.Contains("(slowed)") ||
                t.Contains("(sped up)") || t.Contains("(speed up)") ||
                t.Contains("(ost)") || t.Contains("[ost]") ||
                t.Contains("soundtrack") || t.Contains("original soundtrack") ||
                t.Contains("lofi") || t.Contains("lo-fi") || t.Contains("chill beats") ||
                t.Contains("synthwave") || t.Contains("vaporwave") ||
                t.Contains("orchestra") || t.Contains("symphony"))
            {
                return true;
            }

            // Topic channel indicator
            if (a.EndsWith(" - topic") || a.EndsWith(" • topic"))
            {
                return true;
            }

            // Music curation & record label channel indicators
            if (a.Contains("vevo") ||
                a.Contains("records") ||
                a.Contains("recordings") ||
                a.Contains("music") ||
                a.Contains("audio") ||
                a.Contains("sound") ||
                a.Contains("sounds") ||
                a.Contains("band") ||
                a.Contains("orchestra") ||
                a.Contains("symphony") ||
                a.Contains("7clouds") ||
                a.Contains("trap nation") ||
                a.Contains("chill nation") ||
                a.Contains("bass nation") ||
                a.Contains("lofi girl") ||
                a.Contains("chilledcow") ||
                a.Contains("monstercat") ||
                a.Contains("nocopyrightsounds") ||
                a.Contains("spinnin") ||
                a.Contains("t-series") ||
                a.Contains("zee music") ||
                a.Contains("sony music") ||
                a.Contains("warner music") ||
                a.Contains("universal music") ||
                a.Contains("coke studio") ||
                a.Contains("ultra music"))
            {
                return true;
            }

            // Music services
            if (t.Contains("youtube music") || alb.Contains("youtube music") ||
                t.Contains("soundcloud") || a.Contains("soundcloud") || alb.Contains("soundcloud") ||
                t.Contains("bandcamp") || alb.Contains("bandcamp") ||
                t.Contains("spotify") || alb.Contains("spotify") ||
                t.Contains("deezer") || alb.Contains("deezer") ||
                t.Contains("tidal") || alb.Contains("tidal") ||
                t.Contains("apple music") || alb.Contains("apple music") ||
                t.Contains("amazon music") || alb.Contains("amazon music") ||
                t.Contains("pandora") || alb.Contains("pandora") ||
                t.Contains("qobuz") || alb.Contains("qobuz"))
            {
                return true;
            }

            return false;
        }

        private static bool HasArtistTrackSeparator(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;

            int idx = title.IndexOf(" - ", StringComparison.Ordinal);
            if (idx < 0) idx = title.IndexOf(" – ", StringComparison.Ordinal);
            if (idx < 0) idx = title.IndexOf(" — ", StringComparison.Ordinal);

            if (idx >= 2 && idx <= title.Length - 5)
            {
                string left = title.Substring(0, idx).Trim();
                string right = title.Substring(idx + 3).Trim();
                return left.Length >= 2 && right.Length >= 2;
            }

            return false;
        }

        private static bool HasVideoFileExtension(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string lower = title.ToLowerInvariant();
            return lower.EndsWith(".mkv") ||
                   lower.EndsWith(".mp4") ||
                   lower.EndsWith(".avi") ||
                   lower.EndsWith(".mov") ||
                   lower.EndsWith(".wmv") ||
                   lower.EndsWith(".m4v") ||
                   lower.EndsWith(".webm") ||
                   lower.EndsWith(".flv") ||
                   lower.EndsWith(".ts") ||
                   lower.EndsWith(".iso") ||
                   lower.EndsWith(".vob") ||
                   lower.EndsWith(".mpg") ||
                   lower.EndsWith(".mpeg") ||
                   lower.EndsWith(".3gp");
        }

        private static bool HasAudioFileExtension(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string lower = title.ToLowerInvariant();
            return lower.EndsWith(".mp3") ||
                   lower.EndsWith(".flac") ||
                   lower.EndsWith(".m4a") ||
                   lower.EndsWith(".wav") ||
                   lower.EndsWith(".aac") ||
                   lower.EndsWith(".ogg") ||
                   lower.EndsWith(".wma") ||
                   lower.EndsWith(".opus") ||
                   lower.EndsWith(".alac");
        }

        private static bool HasMovieReleaseMarkers(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string lower = title.ToLowerInvariant();
            return lower.Contains("1080p") ||
                   lower.Contains("720p") ||
                   lower.Contains("2160p") ||
                   lower.Contains("4k") ||
                   lower.Contains("bluray") ||
                   lower.Contains("blu-ray") ||
                   lower.Contains("web-dl") ||
                   lower.Contains("webrip") ||
                   lower.Contains("x264") ||
                   lower.Contains("x265") ||
                   lower.Contains("hevc") ||
                   lower.Contains("dvdrip");
        }

        /// <summary>
        /// Asynchronously validates whether a live GSMTC session represents music playback.
        /// </summary>
        public static async Task<bool> IsMusicSessionAsync(GlobalSystemMediaTransportControlsSession? session)
        {
            if (session == null) return false;

            string sourceApp = string.Empty;
            try
            {
                sourceApp = session.SourceAppUserModelId ?? string.Empty;
            }
            catch
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(sourceApp)) return false;

            // Fast-path: Dedicated video players are immediately rejected
            if (IsDedicatedVideoPlayer(sourceApp))
            {
                return false;
            }

            // Fast-path: Dedicated desktop music players are immediately accepted
            if (IsDedicatedMusicPlayer(sourceApp))
            {
                return true;
            }

            // For browsers, VLC, and other sessions, inspect playback info and media properties
            try
            {
                var playbackInfo = session.GetPlaybackInfo();
                var props = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);

                var playbackType = props?.PlaybackType ?? playbackInfo?.PlaybackType;

                return IsMusicSession(
                    sourceApp,
                    playbackType,
                    props?.Title,
                    props?.Artist,
                    props?.AlbumTitle);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] IsMusicSessionAsync error for {sourceApp}: {ex.Message}");
                return false;
            }
        }

        private async void OnSessionPollTick(object? sender, EventArgs e)
        {
            try
            {
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnSessionPollTick error: {ex.Message}");
            }
        }

        private void RefreshTrackedSessions()
        {
            if (_sessionManager == null) return;

            try
            {
                lock (_sessionsLock)
                {
                    foreach (var s in _trackedSessions)
                    {
                        UnhookSessionEvents(s);
                    }
                    _trackedSessions.Clear();

                    var sessions = _sessionManager.GetSessions();
                    if (sessions != null)
                    {
                        foreach (var s in sessions)
                        {
                            if (IsSupportedMusicApp(s))
                            {
                                HookSessionEvents(s);
                                _trackedSessions.Add(s);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] RefreshTrackedSessions failed: {ex}");
            }
        }

        private void HookSessionEvents(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                session.MediaPropertiesChanged += OnTrackedSessionMediaPropertiesChanged;
                session.PlaybackInfoChanged += OnTrackedSessionPlaybackInfoChanged;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] HookSessionEvents failed: {ex}");
            }
        }

        private void UnhookSessionEvents(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                session.MediaPropertiesChanged -= OnTrackedSessionMediaPropertiesChanged;
                session.PlaybackInfoChanged -= OnTrackedSessionPlaybackInfoChanged;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] UnhookSessionEvents failed: {ex}");
            }
        }

        private async void OnTrackedSessionMediaPropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            MediaPropertiesChangedEventArgs args)
        {
            try
            {
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnTrackedSessionMediaPropertiesChanged failed: {ex}");
            }
        }

        private async void OnTrackedSessionPlaybackInfoChanged(
            GlobalSystemMediaTransportControlsSession sender,
            PlaybackInfoChangedEventArgs args)
        {
            try
            {
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnTrackedSessionPlaybackInfoChanged failed: {ex}");
            }
        }

        private async Task EvaluateAndAttachBestSessionAsync()
        {
            var best = await GetBestMusicSessionAsync().ConfigureAwait(false);

            if (best != null)
            {
                if (_currentSession == null || !AreSameSession(_currentSession, best))
                {
                    await AttachToSessionAsync(best).ConfigureAwait(false);
                }
                else
                {
                    // Already attached to this session; refresh its properties, playback state, and timeline
                    await RefreshMediaPropertiesAsync().ConfigureAwait(false);
                    RefreshPlaybackInfo();
                    RefreshTimeline();

                    SafeInvokeOnDispatcher(() =>
                    {
                        RaiseMediaChanged();
                        RaisePlaybackStateChanged();
                        RaiseTimelineUpdated();

                        if (_currentMedia.IsPlaying && _isTimelineActive)
                        {
                            if (!_timelineTimer.IsEnabled)
                                _timelineTimer.Start();
                        }
                        else if (!_currentMedia.IsPlaying)
                        {
                            _timelineTimer.Stop();
                        }
                    });
                }
            }
            else
            {
                // No valid music session active
                if (_currentSession != null)
                {
                    DetachFromSession();
                    ClearMediaInfo();
                    SafeInvokeOnDispatcher(() =>
                    {
                        _timelineTimer.Stop();
                        RaiseMediaChanged();
                        RaisePlaybackStateChanged();
                    });
                }
            }
        }

        private static bool AreSameSession(
            GlobalSystemMediaTransportControlsSession? a,
            GlobalSystemMediaTransportControlsSession? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;

            try
            {
                string idA = a.SourceAppUserModelId ?? string.Empty;
                string idB = b.SourceAppUserModelId ?? string.Empty;
                return string.Equals(idA, idB, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private async Task<GlobalSystemMediaTransportControlsSession?> GetBestMusicSessionAsync()
        {
            if (_sessionManager is null) return null;

            try
            {
                var sessions = _sessionManager.GetSessions();
                if (sessions == null || sessions.Count == 0) return null;

                GlobalSystemMediaTransportControlsSession? firstPlayingSession = null;
                GlobalSystemMediaTransportControlsSession? firstPausedSession = null;

                // Priority 1: Check default current session first
                var current = _sessionManager.GetCurrentSession();
                if (current != null && await IsMusicSessionAsync(current).ConfigureAwait(false))
                {
                    var info = current.GetPlaybackInfo();
                    if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        return current;
                    }
                    firstPausedSession = current;
                }

                // Priority 2: Actively playing supported music session across all sessions
                foreach (var s in sessions)
                {
                    if (await IsMusicSessionAsync(s).ConfigureAwait(false))
                    {
                        var info = s.GetPlaybackInfo();
                        if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            return s;
                        }
                        firstPausedSession ??= s;
                    }
                }

                // Priority 3: Fallback to paused music session if available
                return firstPlayingSession ?? firstPausedSession;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] GetBestMusicSessionAsync error: {ex.Message}");
            }

            return null;
        }

        private async void OnCurrentSessionChanged(
            GlobalSystemMediaTransportControlsSessionManager sender,
            CurrentSessionChangedEventArgs args)
        {
            try
            {
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnCurrentSessionChanged failed: {ex}");
            }
        }

        private async void OnSessionsChanged(
            GlobalSystemMediaTransportControlsSessionManager sender,
            SessionsChangedEventArgs args)
        {
            try
            {
                RefreshTrackedSessions();
                await EvaluateAndAttachBestSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnSessionsChanged failed: {ex}");
            }
        }

        private async Task AttachToSessionAsync(GlobalSystemMediaTransportControlsSession? session)
        {
            // Detach from previous session
            DetachFromSession();

            if (session is null)
            {
                ClearMediaInfo();
                SafeInvokeOnDispatcher(() =>
                {
                    _timelineTimer.Stop();
                    RaiseMediaChanged();
                    RaisePlaybackStateChanged();
                });
                return;
            }

            _currentSession = session;
            _currentSession.MediaPropertiesChanged   += OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged       += OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;

            // Pull initial state
            await RefreshMediaPropertiesAsync().ConfigureAwait(false);
            RefreshPlaybackInfo();
            RefreshTimeline();

            SafeInvokeOnDispatcher(() =>
            {
                RaiseMediaChanged();
                RaisePlaybackStateChanged();
                RaiseTimelineUpdated();

                if (_currentMedia.IsPlaying && _isTimelineActive)
                    _timelineTimer.Start();
            });
        }

        private void DetachFromSession()
        {
            var session = _currentSession;
            if (session is null) return;

            try
            {
                session.MediaPropertiesChanged   -= OnMediaPropertiesChanged;
                session.PlaybackInfoChanged       -= OnPlaybackInfoChanged;
                session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] DetachFromSession failed: {ex}");
            }

            _currentSession = null;
        }

        // ── GSMTC event handlers ────────────────────────────────────────

        private async void OnMediaPropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            MediaPropertiesChangedEventArgs args)
        {
            try
            {
                // Reset timeline on track change
                lock (_lock)
                {
                    _timelineBasePosition = TimeSpan.Zero;
                    _timelineStartTime = TimeSpan.Zero;
                    _timelineEndTime = TimeSpan.Zero;
                    _timelineLastUpdated = DateTimeOffset.UtcNow;
                    _lastObservedLastUpdated = DateTimeOffset.MinValue;
                    _currentMedia.Position = TimeSpan.Zero;
                    _currentMedia.Duration = TimeSpan.Zero;
                }

                await RefreshMediaPropertiesAsync().ConfigureAwait(false);
                RefreshPlaybackInfo();
                RefreshTimeline();

                await _dispatcher.InvokeAsync(() =>
                {
                    RaiseMediaChanged();
                    RaiseTimelineUpdated();
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnMediaPropertiesChanged failed: {ex}");
            }
        }

        private async void OnPlaybackInfoChanged(
            GlobalSystemMediaTransportControlsSession sender,
            PlaybackInfoChangedEventArgs args)
        {
            try
            {
                var session = _currentSession;
                if (session != null)
                {
                    var info = session.GetPlaybackInfo();
                    if (info != null && info.PlaybackType == Windows.Media.MediaPlaybackType.Video)
                    {
                        string sourceApp = string.Empty;
                        try { sourceApp = session.SourceAppUserModelId ?? string.Empty; } catch { }

                        // For dedicated video players, detach immediately.
                        // For browsers and other sessions, do not immediately detach on PlaybackType.Video alone,
                        // because songs and music videos on normal YouTube frequently report PlaybackType.Video or Unknown.
                        // Full verification is handled by IsMusicSession.
                        if (IsDedicatedVideoPlayer(sourceApp))
                        {
                            DetachFromSession();
                            ClearMediaInfo();
                            await _dispatcher.InvokeAsync(() =>
                            {
                                _timelineTimer.Stop();
                                RaiseMediaChanged();
                                RaisePlaybackStateChanged();
                            });

                            var fallback = await GetBestMusicSessionAsync().ConfigureAwait(false);
                            if (fallback != null)
                            {
                                await AttachToSessionAsync(fallback).ConfigureAwait(false);
                            }
                            return;
                        }
                    }
                }

                RefreshPlaybackInfo();
                RefreshTimeline();
                await _dispatcher.InvokeAsync(() =>
                {
                    RaisePlaybackStateChanged();
                    RaiseTimelineUpdated();

                    if (_currentMedia.IsPlaying && _isTimelineActive)
                    {
                        if (!_timelineTimer.IsEnabled)
                            _timelineTimer.Start();
                    }
                    else
                    {
                        _timelineTimer.Stop();
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnPlaybackInfoChanged failed: {ex}");
            }
        }

        private async void OnTimelinePropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            TimelinePropertiesChangedEventArgs args)
        {
            try
            {
                RefreshTimeline();
                await _dispatcher.InvokeAsync(RaiseTimelineUpdated);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnTimelinePropertiesChanged failed: {ex}");
            }
        }

        // ── Timeline polling timer ──────────────────────────────────────

        private void OnTimelineTick(object? sender, EventArgs e)
        {
            if (!_isTimelineActive)
            {
                _timelineTimer.Stop();
                return;
            }

            try
            {
                RefreshTimeline();
                RaiseTimelineUpdated();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] OnTimelineTick failed: {ex}");
            }
        }

        // ── Refresh helpers ─────────────────────────────────────────────

        private async Task RefreshMediaPropertiesAsync()
        {
            var session = _currentSession;
            if (session is null) return;

            try
            {
                var props = await session
                    .TryGetMediaPropertiesAsync()
                    .AsTask()
                    .ConfigureAwait(false);

                if (props is null) return;

                string sourceApp = string.Empty;
                try
                {
                    sourceApp = session.SourceAppUserModelId ?? string.Empty;
                }
                catch
                {
                    // Some sessions throw when accessing the source app id.
                }

                var playbackInfo = session.GetPlaybackInfo();
                var playbackType = props.PlaybackType ?? playbackInfo?.PlaybackType;

                // Validate that the session qualifies as a music session
                if (!IsMusicSession(sourceApp, playbackType, props.Title, props.Artist, props.AlbumTitle))
                {
                    DetachFromSession();
                    ClearMediaInfo();
                    await _dispatcher.InvokeAsync(() =>
                    {
                        _timelineTimer.Stop();
                        RaiseMediaChanged();
                        RaisePlaybackStateChanged();
                    });

                    // Check if another session (e.g. background music player) is active
                    var fallback = await GetBestMusicSessionAsync().ConfigureAwait(false);
                    if (fallback != null)
                    {
                        await AttachToSessionAsync(fallback).ConfigureAwait(false);
                    }
                    return;
                }

                BitmapImage? albumArt = await ConvertThumbnailAsync(props.Thumbnail)
                    .ConfigureAwait(false);

                string displayTitle = props.Title ?? string.Empty;
                if (displayTitle.EndsWith(" - YouTube", StringComparison.OrdinalIgnoreCase))
                {
                    displayTitle = displayTitle.Substring(0, displayTitle.Length - " - YouTube".Length).Trim();
                }

                string displayArtist = props.Artist ?? string.Empty;

                // For browser media formatted as "Artist - Title", extract them for clean display
                if (IsBrowserApp(sourceApp))
                {
                    int sepIdx = displayTitle.IndexOf(" - ", StringComparison.Ordinal);
                    if (sepIdx < 0) sepIdx = displayTitle.IndexOf(" – ", StringComparison.Ordinal);
                    if (sepIdx < 0) sepIdx = displayTitle.IndexOf(" — ", StringComparison.Ordinal);

                    if (sepIdx >= 2 && sepIdx <= displayTitle.Length - 5)
                    {
                        string candidateArtist = displayTitle.Substring(0, sepIdx).Trim();
                        string candidateTitle = displayTitle.Substring(sepIdx + 3).Trim();

                        if (!string.IsNullOrWhiteSpace(candidateArtist) && !string.IsNullOrWhiteSpace(candidateTitle))
                        {
                            displayArtist = candidateArtist;
                            displayTitle = candidateTitle;
                        }
                    }
                }

                lock (_lock)
                {
                    _currentMedia.Title      = displayTitle;
                    _currentMedia.Artist     = displayArtist;
                    _currentMedia.AlbumTitle = props.AlbumTitle ?? string.Empty;
                    _currentMedia.AlbumArt   = albumArt;
                    _currentMedia.SourceApp  = sourceApp;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] RefreshMediaPropertiesAsync failed: {ex}");
            }
        }

        private void RefreshPlaybackInfo()
        {
            var session = _currentSession;
            if (session is null) return;

            try
            {
                var info = session.GetPlaybackInfo();
                if (info is null) return;

                lock (_lock)
                {
                    bool wasPlaying = _isPlaying;
                    _isPlaying = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    _currentMedia.IsPlaying = _isPlaying;

                    if (info.PlaybackRate.HasValue && info.PlaybackRate.Value > 0)
                    {
                        _playbackRate = info.PlaybackRate.Value;
                    }
                    else
                    {
                        _playbackRate = 1.0;
                    }

                    if (wasPlaying && !_isPlaying)
                    {
                        // Paused: freeze base position at current extrapolated position
                        _timelineBasePosition = _currentMedia.Position;
                        _timelineLastUpdated = DateTimeOffset.UtcNow;
                    }
                    else if (!wasPlaying && _isPlaying)
                    {
                        // Resumed: reset last updated anchor to now so elapsed time starts from zero
                        _timelineLastUpdated = DateTimeOffset.UtcNow;
                    }

                    CalculateCurrentPositionInternal();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] RefreshPlaybackInfo failed: {ex}");
            }
        }

        private void RefreshTimeline()
        {
            var session = _currentSession;
            if (session is null) return;

            try
            {
                var timeline = session.GetTimelineProperties();
                if (timeline is null) return;

                lock (_lock)
                {
                    var lastUpdated = timeline.LastUpdatedTime;
                    if (lastUpdated == default || lastUpdated > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10) || lastUpdated < DateTimeOffset.UtcNow - TimeSpan.FromDays(1))
                    {
                        lastUpdated = DateTimeOffset.UtcNow;
                    }

                    // Check if GSMTC baseline position or timestamp has actually changed
                    if (lastUpdated != _lastObservedLastUpdated || timeline.Position != _timelineBasePosition)
                    {
                        _timelineBasePosition = timeline.Position;
                        _timelineLastUpdated = lastUpdated;
                        _lastObservedLastUpdated = lastUpdated;
                    }

                    _timelineStartTime = timeline.StartTime;
                    _timelineEndTime = timeline.EndTime;

                    var duration = _timelineEndTime > _timelineStartTime
                        ? _timelineEndTime - _timelineStartTime
                        : (_timelineEndTime > TimeSpan.Zero ? _timelineEndTime : TimeSpan.Zero);

                    _currentMedia.Duration = duration;

                    CalculateCurrentPositionInternal();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] RefreshTimeline failed: {ex}");
            }
        }

        private void CalculateCurrentPositionInternal()
        {
            // Must be called inside lock (_lock)
            if (!_isPlaying || _playbackRate <= 0.0)
            {
                _currentMedia.Position = ClampPosition(_timelineBasePosition);
                return;
            }

            var elapsed = DateTimeOffset.UtcNow - _timelineLastUpdated;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

            long extraTicks = (long)(elapsed.Ticks * _playbackRate);
            var estimated = _timelineBasePosition + TimeSpan.FromTicks(extraTicks);

            _currentMedia.Position = ClampPosition(estimated);
        }

        private TimeSpan ClampPosition(TimeSpan position)
        {
            var min = _timelineStartTime > TimeSpan.Zero ? _timelineStartTime : TimeSpan.Zero;
            var max = _currentMedia.Duration;

            if (position < min) return min;
            if (max > TimeSpan.Zero && position > max) return max;
            return position;
        }

        private void ClearMediaInfo()
        {
            lock (_lock)
            {
                _currentMedia = new MediaInfo();
                _timelineBasePosition = TimeSpan.Zero;
                _timelineStartTime = TimeSpan.Zero;
                _timelineEndTime = TimeSpan.Zero;
                _timelineLastUpdated = DateTimeOffset.MinValue;
                _lastObservedLastUpdated = DateTimeOffset.MinValue;
                _playbackRate = 1.0;
                _isPlaying = false;
            }
        }

        // ── Album art conversion ────────────────────────────────────────

        /// <summary>
        /// Reads a WinRT <see cref="IRandomAccessStreamReference"/> thumbnail and
        /// converts it to a frozen <see cref="BitmapImage"/> safe for any WPF thread.
        /// Includes a 2-second timeout to prevent network streams from stalling metadata updates.
        /// </summary>
        private static async Task<BitmapImage?> ConvertThumbnailAsync(
            IRandomAccessStreamReference? thumbnailRef)
        {
            if (thumbnailRef is null) return null;

            try
            {
                var openTask = thumbnailRef.OpenReadAsync().AsTask();
                var completed = await Task.WhenAny(openTask, Task.Delay(2000)).ConfigureAwait(false);
                if (completed != openTask)
                {
                    Debug.WriteLine("[MediaManager] ConvertThumbnailAsync: OpenReadAsync timed out after 2s.");
                    return null;
                }

                using IRandomAccessStreamWithContentType stream = await openTask.ConfigureAwait(false);
                if (stream is null || stream.Size == 0) return null;

                // Read the WinRT stream into a .NET MemoryStream.
                byte[] buffer = new byte[stream.Size];
                using (var reader = new DataReader(stream))
                {
                    await reader.LoadAsync((uint)stream.Size).AsTask().ConfigureAwait(false);
                    reader.ReadBytes(buffer);
                }

                var memoryStream = new MemoryStream(buffer);

                var appDispatcher = System.Windows.Application.Current?.Dispatcher;
                if (appDispatcher != null)
                {
                    BitmapImage? bitmap = null;
                    await appDispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption  = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = memoryStream;
                            bmp.EndInit();
                            bmp.Freeze(); // Make cross-thread safe.
                            bitmap = bmp;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[MediaManager] BitmapImage creation failed: {ex}");
                        }
                        finally
                        {
                            memoryStream.Dispose();
                        }
                    });

                    return bitmap;
                }
                else
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption  = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = memoryStream;
                        bmp.EndInit();
                        bmp.Freeze();
                        return bmp;
                    }
                    finally
                    {
                        memoryStream.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] ConvertThumbnailAsync failed: {ex}");
                return null;
            }
        }

        // ── Event raisers & safe dispatching ────────────────────────────

        private void SafeInvokeOnDispatcher(Action action)
        {
            if (_dispatcher == null || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                action();
                return;
            }

            if (_dispatcher.CheckAccess())
            {
                action();
                return;
            }

            try
            {
                _dispatcher.BeginInvoke(action);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaManager] SafeInvokeOnDispatcher failed: {ex.Message}");
            }
        }

        private void RaiseMediaChanged()
        {
            var media = GetCurrentMedia();
            SafeInvokeOnDispatcher(() => MediaChanged?.Invoke(media));
        }

        private void RaisePlaybackStateChanged()
        {
            bool isPlaying;
            lock (_lock)
            {
                isPlaying = _currentMedia.IsPlaying;
            }
            SafeInvokeOnDispatcher(() => PlaybackStateChanged?.Invoke(isPlaying));
        }

        private void RaiseTimelineUpdated()
        {
            TimeSpan pos, dur;
            lock (_lock)
            {
                pos = _currentMedia.Position;
                dur = _currentMedia.Duration;
            }
            SafeInvokeOnDispatcher(() => TimelineUpdated?.Invoke(pos, dur));
        }

        // ── IDisposable ─────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _sessionPollTimer.Stop();
            _sessionPollTimer.Tick -= OnSessionPollTick;

            _timelineTimer.Stop();
            _timelineTimer.Tick -= OnTimelineTick;

            lock (_sessionsLock)
            {
                foreach (var s in _trackedSessions)
                {
                    UnhookSessionEvents(s);
                }
                _trackedSessions.Clear();
            }

            DetachFromSession();

            if (_sessionManager is not null)
            {
                try
                {
                    _sessionManager.CurrentSessionChanged -= OnCurrentSessionChanged;
                    _sessionManager.SessionsChanged -= OnSessionsChanged;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[MediaManager] Dispose: failed to unhook session manager: {ex}");
                }

                _sessionManager = null;
            }
        }
    }
}
