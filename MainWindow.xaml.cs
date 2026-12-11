using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MediaController
{
    public partial class MainWindow : Window
    {
        private readonly MediaManager _mediaManager = new();
        private readonly HotkeyManager _hotkeyManager = new();
        private bool _isPlaying = false;
        private bool _isPinned = true;
        private string _currentArtistText = "等待 iPhone 播放...";
        private DispatcherTimer? _statusResetTimer;
        private readonly DispatcherTimer _volumeSliderTimer;
        private readonly DispatcherTimer _playbackProgressTimer;
        private DateTime _lastRefreshTime = DateTime.MinValue;
        private double _lastSentVolumeSliderValue = 50;
        private bool _isUpdatingVolumeSlider;
        private double _playbackElapsedSeconds;
        private double _playbackDurationSeconds;
        private double _playbackRate;
        private DateTime _lastPlaybackSyncTime = DateTime.UtcNow;
        private string _progressTrackTitle = "";

        public MainWindow()
        {
            InitializeComponent();
            _volumeSliderTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _volumeSliderTimer.Tick += VolumeSliderTimer_Tick;
            _playbackProgressTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _playbackProgressTimer.Tick += PlaybackProgressTimer_Tick;
            _playbackProgressTimer.Start();
            PositionWindowBottomRight();
        }

        private void PositionWindowBottomRight()
        {
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width - 20;
            Top = workArea.Bottom - Height - 20;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Logger.Log("[UI] 視窗載入完成，註冊快捷鍵與事件...");

            // 初始化快捷鍵 (Ctrl+Alt+Left/Right/Space)
            _hotkeyManager.Initialize(this);
            _hotkeyManager.OnPreviousPressed += async () => await _mediaManager.PreviousAsync();
            _hotkeyManager.OnNextPressed += async () => await _mediaManager.NextAsync();
            _hotkeyManager.OnPlayPausePressed += async () => await _mediaManager.TogglePlayPauseAsync();
            _hotkeyManager.OnVolumeUpPressed += async () =>
            {
                if (await _mediaManager.VolumeUpAsync())
                {
                    UpdateVolumeSliderIndicator(5);
                }
            };
            _hotkeyManager.OnVolumeDownPressed += async () =>
            {
                if (await _mediaManager.VolumeDownAsync())
                {
                    UpdateVolumeSliderIndicator(-5);
                }
            };

            // 監聽媒體更新
            _mediaManager.MediaInfoUpdated += MediaManager_MediaInfoUpdated;
            _mediaManager.PlaybackStateUpdated += MediaManager_PlaybackStateUpdated;
            _mediaManager.StatusUpdated += MediaManager_StatusUpdated;
            _mediaManager.BatteryLevelUpdated += MediaManager_BatteryLevelUpdated;

            await _mediaManager.InitializeAsync();
        }

        // 【狀態/錯誤訊息：有媒體連線或操作提示時 3 秒還原為歌手；無連線時的診斷狀態持久顯示】
        private void MediaManager_StatusUpdated(object? sender, string status)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                bool isTransientToast =
                    status.StartsWith("✅", StringComparison.Ordinal) ||
                    status.StartsWith("🔊", StringComparison.Ordinal) ||
                    status.StartsWith("🔉", StringComparison.Ordinal) ||
                    string.Equals(status, "Log 已清空", StringComparison.Ordinal);

                if (!isTransientToast && !_mediaManager.HasActiveMedia)
                {
                    _statusResetTimer?.Stop();
                    _currentArtistText = status;
                    TxtArtist.Text = status;
                    return;
                }

                TxtArtist.Text = status;

                _statusResetTimer?.Stop();
                _statusResetTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(3)
                };
                _statusResetTimer.Tick += (s, e) =>
                {
                    _statusResetTimer.Stop();
                    TxtArtist.Text = _currentArtistText;
                };
                _statusResetTimer.Start();
            });
        }

        private void MediaManager_MediaInfoUpdated(object? sender, MediaInfoEventArgs e)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                TxtTitle.Text = e.Title;
                _currentArtistText = string.IsNullOrEmpty(e.Album) ? e.Artist : $"{e.Artist} • {e.Album}";

                // 若目前沒有狀態計時器在倒數，立即顯示歌手
                if (_statusResetTimer == null || !_statusResetTimer.IsEnabled)
                {
                    TxtArtist.Text = _currentArtistText;
                }

                if (e.Thumbnail != null)
                {
                    ImgCover.Source = e.Thumbnail;
                    CoverPlaceholder.Visibility = Visibility.Collapsed;
                    ImgCover.Visibility = Visibility.Visible;
                }
                else
                {
                    ImgCover.Source = null;
                    CoverPlaceholder.Visibility = Visibility.Visible;
                    ImgCover.Visibility = Visibility.Collapsed;
                }

                UpdatePlayPauseButton(e.IsPlaying);

                if (e.Volume.HasValue)
                {
                    SyncVolumeSlider(e.Volume.Value * 100);
                }

                SyncPlaybackProgress(e);
            });
        }

        private void MediaManager_PlaybackStateUpdated(object? sender, bool isPlaying)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                UpdatePlayPauseButton(isPlaying);
            });
        }

        private void MediaManager_BatteryLevelUpdated(object? sender, int? batteryLevel)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (!batteryLevel.HasValue)
                {
                    TxtBattery.Text = "🔋 --%";
                    TxtBattery.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6C7086"));
                    BatteryBadge.ToolTip = "手機即時電量（尚未連線或裝置未提供電量服務）";
                    return;
                }

                int pct = Math.Clamp(batteryLevel.Value, 0, 100);
                TxtBattery.Text = $"🔋 {pct}%";
                string colorHex = pct <= 20 ? "#F38BA8" : (pct <= 50 ? "#F9E2AF" : "#A6E3A1");
                TxtBattery.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
                BatteryBadge.ToolTip = $"iPhone 即時電量：{pct}%";
            });
        }

        private void UpdatePlayPauseButton(bool isPlaying)
        {
            _isPlaying = isPlaying;
            BtnPlayPause.Content = isPlaying ? "⏸" : "▶";
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                DragMove();
            }
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            // 防連續手抖點擊 (Debounce 1.5 秒)
            if ((DateTime.Now - _lastRefreshTime).TotalMilliseconds < 1500)
            {
                return;
            }
            _lastRefreshTime = DateTime.Now;

            Logger.Log("[UI] 使用者手動點擊重新整理按鈕");
            _mediaManager.RefreshAllAsync();
        }

        private void MenuCopyLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string log = Logger.GetLogText();
                Clipboard.SetText(log);
                MediaManager_StatusUpdated(this, "✅ Log 已複製到剪貼簿！");
                Logger.Log("[UI] 使用者複製了 Log 到剪貼簿");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"複製失敗: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void MenuClearLog_Click(object sender, RoutedEventArgs e)
        {
            Logger.Clear();
            MediaManager_StatusUpdated(this, "Log 已清空");
        }

        private async void MenuResetRadio_Click(object sender, RoutedEventArgs e)
        {
            Logger.Log("[UI] 使用者手動點擊重置電腦藍牙");
            await _mediaManager.ResetBluetoothRadioAsync();
        }

        private async void MenuPairBle_Click(object sender, RoutedEventArgs e)
        {
            Logger.Log("[UI] 使用者手動點擊主動配對 iPhone BLE 通道");
            await _mediaManager.ScanAndPairIphoneBleAsync();
        }

        private async void MenuUnpairReset_Click(object sender, RoutedEventArgs e)
        {
            Logger.Log("[UI] 使用者手動點擊解除手機舊配對並重建 BLE 廣播");
            var (containerId, name) = await _mediaManager.FindTargetPhoneContainerAsync();
            if (containerId == null && string.IsNullOrEmpty(name))
            {
                MediaManager_StatusUpdated(this, "目前沒有已配對的 BLE 手機裝置，已啟動 BLE 廣播");
                await _mediaManager.ResetBluetoothRadioAsync();
                return;
            }

            string displayName = string.IsNullOrWhiteSpace(name) ? "iPhone" : name;
            var confirm = MessageBox.Show(
                this,
                $"即將在 Windows 解除「{displayName}」的藍牙配對並軟重置電腦藍牙（不會影響其他藍牙滑鼠或耳機）。\n\n" +
                $"完成後，請同時在 iPhone「設定 ➔ 藍牙」對這台電腦點 ⓘ ➔「忘記此裝置設定」，接著直接右鍵點「📲 主動配對 iPhone BLE 通道」即可連線。\n\n是否繼續？",
                "解除舊配對並重建 BLE 廣播",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                await _mediaManager.UnpairPhoneAndResetBleAsync(containerId, name);
            }
        }

        private async void BtnPrev_Click(object sender, RoutedEventArgs e)
        {
            await _mediaManager.PreviousAsync();
        }

        private async void BtnPlayPause_Click(object sender, RoutedEventArgs e)
        {
            await _mediaManager.TogglePlayPauseAsync();
        }

        private async void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            await _mediaManager.NextAsync();
        }

        private async void BtnVolumeUp_Click(object sender, RoutedEventArgs e)
        {
            if (await _mediaManager.VolumeUpAsync())
            {
                UpdateVolumeSliderIndicator(5);
            }
        }

        private async void BtnVolumeDown_Click(object sender, RoutedEventArgs e)
        {
            if (await _mediaManager.VolumeDownAsync())
            {
                UpdateVolumeSliderIndicator(-5);
            }
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || _isUpdatingVolumeSlider)
            {
                return;
            }

            // 等使用者暫停拖曳後才送出，避免每個滑鼠像素都產生藍芽指令。
            _volumeSliderTimer.Stop();
            _volumeSliderTimer.Start();
        }

        private async void VolumeSliderTimer_Tick(object? sender, EventArgs e)
        {
            _volumeSliderTimer.Stop();

            double targetValue = VolumeSlider.Value;
            int steps = (int)Math.Round(
                (targetValue - _lastSentVolumeSliderValue) / 5,
                MidpointRounding.AwayFromZero);

            if (steps == 0)
            {
                return;
            }

            double previousValue = _lastSentVolumeSliderValue;
            _lastSentVolumeSliderValue = targetValue;
            if (!await _mediaManager.AdjustPhoneVolumeAsync(steps))
            {
                _lastSentVolumeSliderValue = previousValue;
                SetVolumeSliderValue(previousValue);
            }
        }

        private void UpdateVolumeSliderIndicator(double change)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                double newValue = Math.Clamp(VolumeSlider.Value + change, VolumeSlider.Minimum, VolumeSlider.Maximum);
                SetVolumeSliderValue(newValue);
                _lastSentVolumeSliderValue = newValue;
            });
        }

        private void SetVolumeSliderValue(double value)
        {
            _isUpdatingVolumeSlider = true;
            VolumeSlider.Value = value;
            _isUpdatingVolumeSlider = false;
        }

        private void SyncVolumeSlider(double value)
        {
            double clampedValue = Math.Clamp(value, VolumeSlider.Minimum, VolumeSlider.Maximum);
            SetVolumeSliderValue(clampedValue);
            _lastSentVolumeSliderValue = clampedValue;
            VolumeSlider.IsEnabled = true;
        }

        private void SyncPlaybackProgress(MediaInfoEventArgs mediaInfo)
        {
            if (!string.Equals(_progressTrackTitle, mediaInfo.Title, StringComparison.Ordinal))
            {
                _progressTrackTitle = mediaInfo.Title;
                _playbackElapsedSeconds = 0;
                _playbackDurationSeconds = 0;
                _lastPlaybackSyncTime = DateTime.UtcNow;
            }

            // AMS 常以 Artist → Duration → Title → Album 的順序送出新曲目資料。
            // Title 抵達時，事件內攜帶的 Duration 已是新曲目的值，必須在重設後套回。
            if (mediaInfo.Duration.HasValue)
            {
                _playbackDurationSeconds = mediaInfo.Duration.Value;
            }
            if (mediaInfo.ElapsedTime.HasValue)
            {
                _playbackElapsedSeconds = mediaInfo.ElapsedTime.Value;
                _lastPlaybackSyncTime = DateTime.UtcNow;
            }

            _playbackRate = mediaInfo.IsPlaying ? mediaInfo.PlaybackRate : 0;
            UpdatePlaybackProgress();
        }

        private void PlaybackProgressTimer_Tick(object? sender, EventArgs e)
        {
            UpdatePlaybackProgress();
        }

        private void UpdatePlaybackProgress()
        {
            double elapsed = _playbackElapsedSeconds;
            if (_playbackRate > 0)
            {
                elapsed += (DateTime.UtcNow - _lastPlaybackSyncTime).TotalSeconds * _playbackRate;
            }

            elapsed = Math.Clamp(elapsed, 0, Math.Max(0, _playbackDurationSeconds));
            PlaybackProgress.Maximum = Math.Max(1, _playbackDurationSeconds);
            PlaybackProgress.Value = elapsed;
            string durationText = _playbackDurationSeconds > 0
                ? FormatPlaybackTime(_playbackDurationSeconds)
                : "--:--";
            TxtElapsedTime.Text = FormatPlaybackTime(elapsed);
            TxtDuration.Text = durationText;
        }

        private static string FormatPlaybackTime(double totalSeconds)
        {
            if (totalSeconds <= 0) return "0:00";

            TimeSpan time = TimeSpan.FromSeconds(totalSeconds);
            return time.TotalHours >= 1
                ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
                : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
        }

        private void BtnPin_Click(object sender, RoutedEventArgs e)
        {
            _isPinned = !_isPinned;
            Topmost = _isPinned;
            BtnPin.Foreground = _isPinned 
                ? (System.Windows.Media.Brush)FindResource("AccentColor") 
                : (System.Windows.Media.Brush)FindResource("TextSecondary");
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _statusResetTimer?.Stop();
            _volumeSliderTimer.Stop();
            _playbackProgressTimer.Stop();
            _hotkeyManager.Dispose();
            _mediaManager.Dispose();
        }
    }
}
