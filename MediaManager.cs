using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;

namespace MediaController
{
    public class MediaInfoEventArgs : EventArgs
    {
        public string Title { get; set; } = "未知曲目";
        public string Artist { get; set; } = "未知歌手";
        public string Album { get; set; } = "";
        public BitmapImage? Thumbnail { get; set; }
        public bool IsPlaying { get; set; }
        public double? Volume { get; set; }
        public double? Duration { get; set; }
        public double? ElapsedTime { get; set; }
        public DateTime? ElapsedTimeTimestampUtc { get; set; }
        public double PlaybackRate { get; set; }
        public long Sequence { get; set; }
        public bool IsArtworkOnly { get; set; }
        public string SourceApp { get; set; } = "";
    }

    public class MediaManager : IDisposable
    {
        // Win32 虛擬多媒體按鍵 (備援發送)
        private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
        private const byte VK_MEDIA_PREV_TRACK = 0xB1;
        private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
        private const int KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const int KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        private readonly ArtworkService _artworkService = new();
        private readonly BluetoothDeviceManager _btManager = new();
        private readonly object _artworkLock = new();
        private GlobalSystemMediaTransportControlsSessionManager? _manager;
        private GlobalSystemMediaTransportControlsSession? _activeSession;
        private DispatcherTimer? _pollTimer;
        private string _artworkTrackKey = "";
        private BitmapImage? _currentBleArtwork;
        private BleMediaInfoEventArgs? _latestBleMediaInfo;
        private int _artworkRequestVersion;
        private int _bleRetryCounter;
        private int _batteryPollCounter;
        private int _periodicPlaybackRefreshCounter;
        private long _latestBleSequence;

        public event EventHandler<MediaInfoEventArgs>? MediaInfoUpdated;
        public event EventHandler<bool>? PlaybackStateUpdated;
        public event EventHandler<string>? StatusUpdated;
        public event EventHandler<BleBatteryInfoEventArgs>? BatteryLevelUpdated;

        public bool IsAmsConnected => _btManager.IsAmsConnected;
        public bool HasActiveMedia => _btManager.IsAmsConnected || _activeSession != null;

        public async Task InitializeAsync()
        {
            // 1. 綁定藍芽裝置管理器事件
            _btManager.OnStatusMessage += (s, msg) => StatusUpdated?.Invoke(this, msg);
            _btManager.OnMediaUpdated += BtManager_OnMediaUpdated;
            _btManager.OnBatteryUpdated += (s, info) => BatteryLevelUpdated?.Invoke(this, info);
            _btManager.OnAmsConnectionChanged += BtManager_OnAmsConnectionChanged;

            // 啟動已配對裝置掃描與連線 (在背景執行不阻塞 UI)
            _ = _btManager.ScanAndConnectPairedDevicesAsync();

            // 2. 備援初始化 GSMTC SessionManager
            try
            {
                Logger.Log("[Init] 正在請求 GSMTC SessionManager...");
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

                if (_manager != null)
                {
                    Logger.Log("[Init] GSMTC SessionManager 請求成功！");
                    _manager.CurrentSessionChanged += (s, e) => RefreshActiveSession();
                    _manager.SessionsChanged += (s, e) => RefreshActiveSession();
                    RefreshActiveSession();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Init] GSMTC 異常: {ex.Message}");
            }

            // 啟動定時輪詢：一方面更新 GSMTC，另一方面在 AMS 未連線時自動重試配對
            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(2000)
            };
            _pollTimer.Tick += (s, e) =>
            {
                RefreshActiveSession();
                if (!_btManager.IsAmsConnected)
                {
                    _batteryPollCounter = 0;
                    _periodicPlaybackRefreshCounter = 0;
                    _bleRetryCounter++;
                    // 每 6 秒 (3 次計時) 自動嘗試掃描與連線一次 BLE
                    if (_bleRetryCounter % 3 == 0)
                    {
                        _ = _btManager.ScanAndConnectPairedDevicesAsync();
                    }
                }
                else
                {
                    _bleRetryCounter = 0;
                    _batteryPollCounter++;
                    if (_batteryPollCounter >= 30)
                    {
                        _batteryPollCounter = 0;
                        _ = _btManager.RefreshBatteryAsync();
                    }

                    if (_btManager.IsPlaying)
                    {
                        _periodicPlaybackRefreshCounter++;
                        // 每 10 秒 (5 次計時) 主動抓取一次 PlaybackInfo，修正長段無通知或快進/快退造成的進度漂移
                        if (_periodicPlaybackRefreshCounter >= 5)
                        {
                            _periodicPlaybackRefreshCounter = 0;
                            _ = _btManager.RefreshPlaybackInfoAsync("PeriodicPlaying");
                        }
                    }
                    else
                    {
                        _periodicPlaybackRefreshCounter = 0;
                    }
                }
            };
            _pollTimer.Start();
        }

        private void BtManager_OnAmsConnectionChanged(object? sender, bool isConnected)
        {
            _periodicPlaybackRefreshCounter = 0;
            if (!isConnected)
            {
                // AMS 斷線時通知 UI 凍結本地播放進度推算，避免斷線後進度條繼續跳秒。
                PlaybackStateUpdated?.Invoke(this, false);
            }
        }

        private async void BtManager_OnMediaUpdated(object? sender, BleMediaInfoEventArgs e)
        {
            try
            {
                bool trackChanged;
                int requestVersion;
                BitmapImage? initialArtwork;

                lock (_artworkLock)
                {
                    if (e.Sequence > 0 && e.Sequence < _latestBleSequence)
                    {
                        return;
                    }
                    if (e.Sequence > 0)
                    {
                        _latestBleSequence = e.Sequence;
                    }

                    _latestBleMediaInfo = e;
                    bool hasValidTitle = !string.IsNullOrWhiteSpace(e.Title) &&
                                         !string.Equals(e.Title, "未知曲目", StringComparison.Ordinal);

                    if (!hasValidTitle)
                    {
                        trackChanged = false;
                        _artworkTrackKey = "";
                        _currentBleArtwork = null;
                        _artworkRequestVersion++;
                    }
                    else
                    {
                        string trackKey = $"{e.Title}\n{e.Artist}";
                        trackChanged = !string.Equals(_artworkTrackKey, trackKey, StringComparison.Ordinal);

                        if (trackChanged)
                        {
                            _artworkTrackKey = trackKey;
                            _currentBleArtwork = null;
                            _artworkRequestVersion++;
                        }
                    }

                    requestVersion = _artworkRequestVersion;
                    initialArtwork = _currentBleArtwork;
                }

                // 播放時間與音量先立即送到 UI；不能被網路封面查詢阻塞。
                PublishBleMediaInfo(e, initialArtwork, isArtworkOnly: false);

                if (!trackChanged) return;

                var artwork = await _artworkService.FetchArtworkAsync(e.Title, e.Artist);
                if (!_btManager.IsAmsConnected) return;

                BleMediaInfoEventArgs? latestInfo;
                lock (_artworkLock)
                {
                    if (requestVersion != _artworkRequestVersion) return;
                    if (artwork == null) return;
                    _currentBleArtwork = artwork;
                    latestInfo = _latestBleMediaInfo;
                }

                if (latestInfo != null)
                {
                    // 封面非同步下載完成時僅更新封面，絕不重送舊 ElapsedTime 造成進度條倒退。
                    PublishBleMediaInfo(latestInfo, artwork, isArtworkOnly: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[MediaManager] 處理媒體更新異常: {ex.Message}");
            }
        }

        private void PublishBleMediaInfo(BleMediaInfoEventArgs e, BitmapImage? artwork, bool isArtworkOnly)
        {
            MediaInfoUpdated?.Invoke(this, new MediaInfoEventArgs
            {
                Title = e.Title,
                Artist = e.Artist,
                Album = e.Album,
                Thumbnail = artwork,
                IsPlaying = e.IsPlaying,
                Volume = e.Volume,
                Duration = e.Duration,
                ElapsedTime = isArtworkOnly ? null : e.ElapsedTime,
                ElapsedTimeTimestampUtc = isArtworkOnly ? null : e.ElapsedTimeTimestampUtc,
                PlaybackRate = e.PlaybackRate,
                Sequence = e.Sequence,
                IsArtworkOnly = isArtworkOnly,
                SourceApp = _btManager.ConnectedDeviceName
            });
        }

        public Task<bool> RefreshPlaybackInfoAsync(string reason = "Manual") =>
            _btManager.RefreshPlaybackInfoAsync(reason);

        public async void RefreshAllAsync()
        {
            try
            {
                Logger.Log("[RefreshAll] 手動觸發全盤掃描與連線...");
                await _btManager.ForceRefreshAsync();
                RefreshActiveSession();
            }
            catch (Exception ex)
            {
                Logger.Log($"[RefreshAll] 異常: {ex.Message}");
            }
        }

        public Task<bool> ResetBluetoothRadioAsync() =>
            _btManager.ResetBluetoothRadioAsync("使用者手動點擊重置電腦藍牙");

        public Task<(Guid? ContainerId, string Name)> FindTargetPhoneContainerAsync() =>
            _btManager.FindTargetPhoneContainerAsync();

        public Task<string> UnpairPhoneAndResetBleAsync(Guid? containerId, string name) =>
            _btManager.UnpairPhoneAndResetBleAsync(containerId, name);

        public Task<bool> ScanAndPairIphoneBleAsync() =>
            _btManager.ScanAndPairNearbyIphoneBleAsync(targetPhoneName: null, isAutoAssist: false);

        public void Dispose()
        {
            _pollTimer?.Stop();
            _btManager.Dispose();
        }

        public async void RefreshActiveSession()
        {
            // 如果 AMS 已經連線，以 AMS 為準
            if (_btManager.IsAmsConnected) return;
            if (_manager == null) return;

            try
            {
                var sessions = _manager.GetSessions();
                GlobalSystemMediaTransportControlsSession? targetSession = null;

                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    var info = s.GetPlaybackInfo();
                    if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        targetSession = s;
                        break;
                    }
                }

                targetSession ??= _manager.GetCurrentSession() ?? sessions.LastOrDefault();

                if (_activeSession != targetSession)
                {
                    if (_activeSession != null)
                    {
                        _activeSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
                        _activeSession.PlaybackInfoChanged -= Session_PlaybackInfoChanged;
                    }

                    _activeSession = targetSession;

                    if (_activeSession != null)
                    {
                        _activeSession.MediaPropertiesChanged += Session_MediaPropertiesChanged;
                        _activeSession.PlaybackInfoChanged += Session_PlaybackInfoChanged;
                    }
                }

                if (_activeSession != null)
                {
                    await UpdateGsmtcInfoAsync(_activeSession);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[RefreshActiveSession] 異常: {ex.Message}");
            }
        }

        private async void Session_MediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            if (_btManager.IsAmsConnected) return;
            await UpdateGsmtcInfoAsync(sender);
        }

        private void Session_PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            if (_btManager.IsAmsConnected) return;
            var playbackInfo = sender.GetPlaybackInfo();
            if (playbackInfo != null)
            {
                bool isPlaying = playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                PlaybackStateUpdated?.Invoke(this, isPlaying);
            }
        }

        private async Task UpdateGsmtcInfoAsync(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                var props = await session.TryGetMediaPropertiesAsync();
                if (_btManager.IsAmsConnected) return;

                var playbackInfo = session.GetPlaybackInfo();
                bool isPlaying = playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                string title = string.IsNullOrWhiteSpace(props?.Title) ? "未知曲目" : props.Title;
                string artist = string.IsNullOrWhiteSpace(props?.Artist) ? "未知歌手" : props.Artist;
                string album = props?.AlbumTitle ?? "";
                string appId = session.SourceAppUserModelId ?? "";

                var artwork = await _artworkService.FetchArtworkAsync(title, artist);
                if (_btManager.IsAmsConnected) return;

                MediaInfoUpdated?.Invoke(this, new MediaInfoEventArgs
                {
                    Title = title,
                    Artist = artist,
                    Album = album,
                    Thumbnail = artwork,
                    IsPlaying = isPlaying,
                    PlaybackRate = isPlaying ? 1.0 : 0.0,
                    SourceApp = appId
                });

                StatusUpdated?.Invoke(this, $"已鎖定: {appId}");
            }
            catch { }
        }

        public async Task NextAsync()
        {
            Logger.Log("[Action] 發送 Next 指令");

            // 1. AMS 優先
            if (_btManager.IsAmsConnected)
            {
                if (await _btManager.NextTrackAsync()) return;
            }

            // 2. GSMTC 次之
            if (_activeSession != null)
            {
                if (await _activeSession.TrySkipNextAsync()) return;
            }

            // 3. Win32 備援
            SendMediaKey(VK_MEDIA_NEXT_TRACK);
        }

        public async Task PreviousAsync()
        {
            Logger.Log("[Action] 發送 Previous 指令");

            if (_btManager.IsAmsConnected)
            {
                if (await _btManager.PreviousTrackAsync()) return;
            }

            if (_activeSession != null)
            {
                if (await _activeSession.TrySkipPreviousAsync()) return;
            }

            SendMediaKey(VK_MEDIA_PREV_TRACK);
        }

        public async Task TogglePlayPauseAsync()
        {
            Logger.Log("[Action] 發送 TogglePlayPause 指令");

            if (_btManager.IsAmsConnected)
            {
                if (await _btManager.TogglePlayPauseAsync()) return;
            }

            if (_activeSession != null)
            {
                if (await _activeSession.TryTogglePlayPauseAsync()) return;
            }

            SendMediaKey(VK_MEDIA_PLAY_PAUSE);
        }

        public Task<bool> VolumeUpAsync() => AdjustPhoneVolumeAsync(1);

        public Task<bool> VolumeDownAsync() => AdjustPhoneVolumeAsync(-1);

        public async Task<bool> AdjustPhoneVolumeAsync(int steps)
        {
            if (steps == 0) return true;

            // 一次最多送 20 格，避免異常 UI 輸入造成大量 BLE 寫入。
            steps = Math.Clamp(steps, -20, 20);
            bool increase = steps > 0;
            int commandCount = Math.Abs(steps);
            Logger.Log($"[Action] 發送手機音量{(increase ? "增加" : "降低")}指令，共 {commandCount} 格");

            if (!_btManager.IsAmsConnected)
            {
                Logger.Log("[Action] 手機音量調整失敗：AMS 尚未連線");
                StatusUpdated?.Invoke(this, "請先連線支援 AMS 的 iPhone");
                return false;
            }

            for (int i = 0; i < commandCount; i++)
            {
                bool sent = increase
                    ? await _btManager.VolumeUpAsync()
                    : await _btManager.VolumeDownAsync();

                if (!sent)
                {
                    Logger.Log($"[Action] 手機音量調整在第 {i + 1} 格失敗");
                    StatusUpdated?.Invoke(this, "手機音量調整失敗，請重新連線");
                    return false;
                }
            }

            StatusUpdated?.Invoke(this, increase ? "🔊 手機音量增加" : "🔉 手機音量降低");
            return true;
        }

        private static void SendMediaKey(byte key)
        {
            keybd_event(key, 0, KEYEVENTF_EXTENDEDKEY, 0);
            keybd_event(key, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, 0);
        }
    }
}
