using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DynamicIsland.App.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Controls
{
    public partial class FileTransferDeck : UserControl
    {
        private readonly LocalSendTransferManager _transferManager = LocalSendTransferManager.Instance;
        private List<string> _pendingFilePaths = new();
        private TransferSession? _activeSession;
        private DispatcherTimer? _asciiPulseTimer;
        private DispatcherTimer? _autoDismissTimer;

        public event Action? DismissRequested;

        public FileTransferDeck()
        {
            InitializeComponent();

            _transferManager.Discovery.DevicesChanged += OnDiscoveryDevicesChanged;
            _transferManager.TransferStarted += OnTransferStarted;
            _transferManager.TransferProgressChanged += OnTransferProgressChanged;
            _transferManager.TransferCompleted += OnTransferCompleted;
            _transferManager.TransferFailed += OnTransferFailed;
            _transferManager.TransferCanceled += OnTransferCanceled;

            InitAsciiPulsing();
        }

        private void InitAsciiPulsing()
        {
            _asciiPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            _asciiPulseTimer.Tick += (s, e) =>
            {
                if (TransferringView.Visibility == Visibility.Visible)
                {
                    var anim = new DoubleAnimation(1.0, 0.85, new Duration(TimeSpan.FromMilliseconds(140)))
                    {
                        AutoReverse = true,
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
                    };
                    AsciiFaceScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
                }
            };
            _asciiPulseTimer.Start();
        }

        /// <summary>
        /// Displays the drop target highlight state when dragging files over the island.
        /// </summary>
        public void ShowDropTarget()
        {
            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                DropTargetView.Visibility = Visibility.Visible;
            });
        }

        /// <summary>
        /// Called when files are dropped onto the island; prepares file info and displays nearby recipient devices.
        /// </summary>
        public void SetDroppedFiles(IReadOnlyList<string> filePaths)
        {
            _pendingFilePaths = filePaths.Where(File.Exists).ToList();
            if (_pendingFilePaths.Count == 0)
            {
                DismissRequested?.Invoke();
                return;
            }

            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                DeviceSelectionView.Visibility = Visibility.Visible;

                long totalBytes = _pendingFilePaths.Sum(p => new FileInfo(p).Length);
                string summary = _pendingFilePaths.Count == 1
                    ? $"{Path.GetFileName(_pendingFilePaths[0])} • {TransferProgress.FormatSize(totalBytes)}"
                    : $"{_pendingFilePaths.Count} files • {TransferProgress.FormatSize(totalBytes)}";

                DropSummaryText.Text = summary;
                PopulateDeviceCards();
                _ = _transferManager.Discovery.RefreshAsync();
            });
        }

        /// <summary>
        /// Called when an incoming transfer request arrives from a peer.
        /// </summary>
        public void ShowIncomingPrompt(TransferSession session)
        {
            _activeSession = session;
            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                IncomingPromptView.Visibility = Visibility.Visible;

                IncomingSenderText.Text = session.Peer.DisplayTitle;
                string filesSummary = session.Files.Count == 1
                    ? $"{session.Files[0].FileName} • {TransferProgress.FormatSize(session.TotalBytes)}"
                    : $"{session.Files.Count} files • {TransferProgress.FormatSize(session.TotalBytes)}";

                IncomingFilesSummaryText.Text = filesSummary;
            });
        }

        private void PopulateDeviceCards()
        {
            DeviceCardsPanel.Children.Clear();
            var devices = _transferManager.Discovery.DiscoveredDevices;

            if (devices.Count == 0)
            {
                DeviceCardsPanel.Children.Add(SearchingPlaceholder);
                return;
            }

            foreach (var dev in devices)
            {
                var card = CreateDeviceCard(dev);
                DeviceCardsPanel.Children.Add(card);
            }
        }

        private Button CreateDeviceCard(DeviceDto device)
        {
            var btn = new Button
            {
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 6, 10, 6),
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x23, 0x2C)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x35, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = device
            };

            var style = new Style(typeof(Border));
            style.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(14)));
            btn.Resources.Add(typeof(Border), style);

            var sp = new StackPanel { Orientation = Orientation.Horizontal };

            // Device icon (Mobile vs PC)
            var iconPath = new System.Windows.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                Fill = new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center
            };

            if (device.IsMobile)
            {
                // Mobile phone SVG path
                iconPath.Data = Geometry.Parse("M 7,2 C 5.9,2 5,2.9 5,4 L 5,20 C 5,21.1 5.9,22 7,22 L 17,22 C 18.1,22 19,21.1 19,20 L 19,4 C 19,2.9 18.1,2 17,2 L 7,2 Z M 12,20 C 11.2,20 10.5,19.3 10.5,18.5 C 10.5,17.7 11.2,17 12,17 C 12.8,17 13.5,17.7 13.5,18.5 C 13.5,19.3 12.8,20 12,20 Z");
            }
            else
            {
                // Desktop PC SVG path
                iconPath.Data = Geometry.Parse("M 20,18 C 21.1,18 22,17.1 22,16 L 22,6 C 22,4.9 21.1,4 20,4 L 4,4 C 2.9,4 2,4.9 2,6 L 2,16 C 2,17.1 2.9,18 4,18 L 0,18 L 0,20 L 24,20 L 24,18 L 20,18 Z M 4,6 L 20,6 L 20,16 L 4,16 L 4,6 Z");
            }

            sp.Children.Add(iconPath);

            var textStack = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var aliasText = new TextBlock
            {
                Text = device.Alias,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF2)),
                MaxWidth = 130,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var modelText = new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(device.DeviceModel) ? device.DeviceModel : device.IpAddress,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)),
                MaxWidth = 130,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            textStack.Children.Add(aliasText);
            textStack.Children.Add(modelText);
            sp.Children.Add(textStack);

            btn.Content = sp;
            btn.Click += OnDeviceCardClicked;
            return btn;
        }

        private async void OnDeviceCardClicked(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is DeviceDto targetDevice)
            {
                if (_pendingFilePaths.Count == 0) return;

                HideAllViews();
                TransferringView.Visibility = Visibility.Visible;
                TransferDirectionBadge.Text = "SENDING TO " + targetDevice.Alias.ToUpperInvariant();
                TransferDirectionBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF));
                TransferFileNameText.Text = $"Connecting to {targetDevice.Alias}...";
                TransferPercentageText.Text = "0%";
                TransferProgressBarThumb.Width = 0;

                long totalBytes = _pendingFilePaths.Sum(p => new FileInfo(p).Length);
                TransferSpeedAndSizeText.Text = $"{TransferProgress.FormatSize(0)} / {TransferProgress.FormatSize(totalBytes)} • Waiting for response";

                await _transferManager.SendFilesAsync(targetDevice, _pendingFilePaths);
            }
        }

        private void OnAcceptIncomingClicked(object sender, RoutedEventArgs e)
        {
            if (_activeSession != null)
            {
                HideAllViews();
                TransferringView.Visibility = Visibility.Visible;
                TransferDirectionBadge.Text = "RECEIVING FROM " + _activeSession.Peer.Alias.ToUpperInvariant();
                TransferDirectionBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));

                _transferManager.AcceptIncomingTransfer(_activeSession);
            }
        }

        private void OnRejectIncomingClicked(object sender, RoutedEventArgs e)
        {
            if (_activeSession != null)
            {
                _transferManager.RejectIncomingTransfer(_activeSession);
            }
            DismissRequested?.Invoke();
        }

        private void OnCancelClicked(object sender, RoutedEventArgs e)
        {
            _transferManager.CancelActiveTransfer();
            DismissRequested?.Invoke();
        }

        private void OnOpenFolderClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = LocalSendSecurity.DownloadDirectory;
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to open folder: {ex.Message}");
            }
        }

        private void OnDiscoveryDevicesChanged()
        {
            Dispatcher.Invoke(() =>
            {
                if (DeviceSelectionView.Visibility == Visibility.Visible)
                {
                    PopulateDeviceCards();
                }
            });
        }

        private void OnTransferStarted(TransferSession session)
        {
            _activeSession = session;
            Dispatcher.Invoke(() =>
            {
                if (session.Direction == TransferDirection.Incoming && session.Status == TransferStatus.WaitingForApproval)
                {
                    ShowIncomingPrompt(session);
                }
                else
                {
                    HideAllViews();
                    TransferringView.Visibility = Visibility.Visible;
                    string dir = session.Direction == TransferDirection.Outgoing ? "SENDING TO " : "RECEIVING FROM ";
                    TransferDirectionBadge.Text = dir + session.Peer.Alias.ToUpperInvariant();
                    TransferDirectionBadge.Foreground = session.Direction == TransferDirection.Outgoing
                        ? new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF))
                        : new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));

                    UpdateProgressUi(session);
                }
            });
        }

        private void OnTransferProgressChanged(TransferSession session)
        {
            Dispatcher.Invoke(() =>
            {
                if (TransferringView.Visibility != Visibility.Visible)
                {
                    HideAllViews();
                    TransferringView.Visibility = Visibility.Visible;
                }
                UpdateProgressUi(session);
            });
        }

        private void UpdateProgressUi(TransferSession session)
        {
            TransferFileNameText.Text = session.CurrentFileName ?? "Streaming files...";
            double pct = session.Percentage;
            TransferPercentageText.Text = $"{pct:F0}%";

            string transferred = TransferProgress.FormatSize(session.TransferredBytes);
            string total = TransferProgress.FormatSize(session.TotalBytes);
            string speed = session.SpeedBytesPerSecond >= 1024 * 1024
                ? $"{session.SpeedBytesPerSecond / (1024.0 * 1024.0):F1} MB/s"
                : $"{session.SpeedBytesPerSecond / 1024.0:F0} KB/s";

            TransferSpeedAndSizeText.Text = $"{transferred} / {total} • {speed}";

            // Update Progress Bar Thumb width
            double trackWidth = 332.0; // 360 - padding
            TransferProgressBarThumb.Width = Math.Clamp(trackWidth * (pct / 100.0), 0.0, trackWidth);
        }

        private void OnTransferCompleted(TransferSession session)
        {
            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                CompletedView.Visibility = Visibility.Visible;

                string countText = session.Files.Count == 1 ? "1 file" : $"{session.Files.Count} files";
                string total = TransferProgress.FormatSize(session.TotalBytes);

                if (session.Direction == TransferDirection.Outgoing)
                {
                    CompletedSummaryText.Text = $"• Sent {countText} ({total}) to {session.Peer.Alias}";
                    OpenFolderButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    CompletedSummaryText.Text = $"• Received {countText} ({total}) from {session.Peer.Alias}";
                    OpenFolderButton.Visibility = Visibility.Visible;
                }

                // Play pleasant system chime
                try
                {
                    SystemSounds.Asterisk.Play();
                }
                catch { }

                // Auto collapse to resting state after 3s
                ScheduleDismiss(3000);
            });
        }

        private void OnTransferFailed(TransferSession session)
        {
            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                FailedOrCanceledView.Visibility = Visibility.Visible;

                if (session.Status == TransferStatus.Rejected)
                {
                    FailedAsciiFace.Text = "( • ︵ • )";
                    FailedAsciiFace.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    FailedTitleText.Text = "Transfer Declined";
                    FailedDetailText.Text = session.ErrorMessage ?? $"{session.Peer.Alias} declined the transfer.";
                }
                else
                {
                    FailedAsciiFace.Text = "( × _ × )";
                    FailedAsciiFace.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    FailedTitleText.Text = "Transfer Failed";
                    FailedDetailText.Text = session.ErrorMessage ?? "Connection error occurred.";
                }

                ScheduleDismiss(3500);
            });
        }

        private void OnTransferCanceled(TransferSession session)
        {
            Dispatcher.Invoke(() =>
            {
                HideAllViews();
                FailedOrCanceledView.Visibility = Visibility.Visible;
                FailedAsciiFace.Text = "( • ︵ • )";
                FailedAsciiFace.Foreground = new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA));
                FailedTitleText.Text = "Transfer Canceled";
                FailedDetailText.Text = "Operation was aborted.";

                ScheduleDismiss(2200);
            });
        }

        private void ScheduleDismiss(int delayMs)
        {
            _autoDismissTimer?.Stop();
            _autoDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            _autoDismissTimer.Tick += (s, e) =>
            {
                _autoDismissTimer.Stop();
                DismissRequested?.Invoke();
            };
            _autoDismissTimer.Start();
        }

        private void HideAllViews()
        {
            _autoDismissTimer?.Stop();
            DropTargetView.Visibility = Visibility.Collapsed;
            DeviceSelectionView.Visibility = Visibility.Collapsed;
            IncomingPromptView.Visibility = Visibility.Collapsed;
            TransferringView.Visibility = Visibility.Collapsed;
            CompletedView.Visibility = Visibility.Collapsed;
            FailedOrCanceledView.Visibility = Visibility.Collapsed;
        }
    }
}
