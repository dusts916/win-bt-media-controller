using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;

namespace MediaController
{
    public class BleMediaInfoEventArgs : EventArgs
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public bool IsPlaying { get; set; }
        public double? Volume { get; set; }
        public double? Duration { get; set; }
        public double? ElapsedTime { get; set; }
        public double PlaybackRate { get; set; }
    }

    public class BluetoothDeviceManager : IDisposable
    {
        // Apple Media Service (AMS) 官方規範 128-bit UUIDs
        public static readonly Guid AmsServiceUuid = new("89D3502B-0F36-433A-8EF4-C502AD55F8DC");
        public static readonly Guid RemoteCommandCharUuid = new("9B3C81D8-57B1-4A8A-B8DF-0E56F7CA51C2");
        public static readonly Guid EntityUpdateCharUuid = new("2F7CABCE-808D-411F-9A0C-BB92BA96C102");
        public static readonly Guid EntityAttributeCharUuid = new("C6B2F38C-23AB-46D8-A6AB-A3A870BBD5D7");

        private readonly Dictionary<string, BluetoothLEDevice> _trackedDevices = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _deviceFailCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _deviceBackoffUntil = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _lastConnectAttempt = new(StringComparer.Ordinal);

        private BluetoothLEDevice? _activeBleDevice;
        private GattCharacteristic? _remoteCommandChar;
        private GattCharacteristic? _entityUpdateChar;
        private GattDeviceService? _amsService;
        private GattSession? _gattSession;

        private string _title = "";
        private string _artist = "";
        private string _album = "";
        private bool _isPlaying = false;
        private double? _volume;
        private double? _duration;
        private double? _elapsedTime;
        private double _playbackRate;

        private readonly SemaphoreSlim _scanGate = new(1, 1);
        private readonly SemaphoreSlim _setupGate = new(1, 1);
        private readonly object _stateLock = new();
        private CancellationTokenSource _connectionLifetime = new();
        private bool _disposed;

        public event EventHandler<BleMediaInfoEventArgs>? OnMediaUpdated;
        public event EventHandler<string>? OnStatusMessage;

        public bool IsAmsConnected
        {
            get
            {
                lock (_stateLock)
                {
                    return _remoteCommandChar != null && _entityUpdateChar != null;
                }
            }
        }

        public string ConnectedDeviceName
        {
            get
            {
                lock (_stateLock)
                {
                    return _activeBleDevice?.Name ?? "";
                }
            }
        }

        public Task ScanAndConnectPairedDevicesAsync() => ScanAndConnectPairedDevicesAsync(force: false);

        public async Task ForceRefreshAsync()
        {
            Logger.Log("[DeviceManager] 強制重新驗證並掃描 AMS 連線...");
            GattCharacteristic? updateChar;
            lock (_stateLock)
            {
                updateChar = _entityUpdateChar;
            }

            // 若目前自認已連線，先測試寫入訂閱確認通道是否仍存活；若失敗則重設並重新掃描
            if (updateChar != null)
            {
                try
                {
                    var trackStatus = await updateChar.WriteValueAsync(
                        new byte[] { 2, 0, 1, 2, 3 }.AsBuffer(),
                        GattWriteOption.WriteWithResponse);
                    var playerStatus = await updateChar.WriteValueAsync(
                        new byte[] { 0, 1, 2 }.AsBuffer(),
                        GattWriteOption.WriteWithResponse);

                    if (trackStatus == GattCommunicationStatus.Success &&
                        playerStatus == GattCommunicationStatus.Success)
                    {
                        Logger.Log("[DeviceManager] 現有 AMS 連線健康，已重新刷新屬性訂閱");
                        OnStatusMessage?.Invoke(this, $"AMS 已連線: {ConnectedDeviceName}");
                        return;
                    }

                    Logger.Log($"[DeviceManager] 現有 AMS 訂閱檢查失敗 (Track={trackStatus}, Player={playerStatus})，重設連線");
                }
                catch (Exception ex)
                {
                    Logger.Log($"[DeviceManager] 現有 AMS 連線異常 ({ex.Message})，重設連線");
                }

                lock (_stateLock)
                {
                    ResetActiveAmsConnection(clearMetadata: true);
                }
            }

            lock (_stateLock)
            {
                _deviceFailCounts.Clear();
                _deviceBackoffUntil.Clear();
                _lastConnectAttempt.Clear();
            }

            await ScanAndConnectPairedDevicesAsync(force: true);
        }

        private async Task ScanAndConnectPairedDevicesAsync(bool force)
        {
            if (_disposed) return;
            if (!await _scanGate.WaitAsync(0)) return;

            try
            {
                if (IsAmsConnected) return;

                Logger.Log("[DeviceManager] 開始掃描已配對 BLE 裝置...");
                await LogAdapterInfoOnceAsync();
                var pairedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                    new[] { "System.Devices.Aep.ContainerId" });
                Logger.Log($"[BLE] 找到 {pairedDevices.Count} 個已配對 BLE 裝置");

                // 查詢系統目前已知的 AMS GATT 服務介面，優先嘗試曾提供過 AMS 的裝置容器
                var amsContainerIds = await GetCachedAmsContainerIdsAsync();

                var (candidates, containerIds) = await SyncTrackedDevicesAsync(pairedDevices);
                if (candidates.Count == 0)
                {
                    OnStatusMessage?.Invoke(this, "請在 iPhone 藍芽設定點擊電腦名稱連線...");
                    return;
                }

                // 排序：1. 已知有 AMS 快取  2. 目前 ConnectionStatus == Connected  3. 其他裝置
                var ordered = candidates
                    .OrderByDescending(d => containerIds.TryGetValue(d.DeviceId, out var cid) && amsContainerIds.Contains(cid))
                    .ThenByDescending(d => d.ConnectionStatus == BluetoothConnectionStatus.Connected)
                    .ToList();

                bool anyUnreachableWhileConnected = false;

                foreach (var bleDev in ordered)
                {
                    if (_disposed || IsAmsConnected) return;

                    if (!force && IsInBackoff(bleDev.DeviceId))
                    {
                        continue;
                    }

                    // 自動掃描只處理「已經連線」的裝置；主動喚醒離線裝置只在使用者手動按重新整理時進行。
                    // 之前每 6 秒對 Disconnected 裝置開 GattSession(MaintainConnection=true)，
                    // 會逼驅動不斷重新建立連線，與系統/iPhone 自己的連線管理互相打架。
                    var outcome = await SetupAmsGattAsync(bleDev, expectedToken: null, forceUncachedOnRetry: true,
                        allowWake: force, respectBackoff: !force);
                    if (outcome == SetupOutcome.Connected)
                    {
                        return;
                    }

                    if (outcome == SetupOutcome.UnreachableWhileConnected)
                    {
                        anyUnreachableWhileConnected = true;
                    }
                }

                if (!IsAmsConnected)
                {
                    if (anyUnreachableWhileConnected)
                    {
                        OnStatusMessage?.Invoke(this, "BLE GATT 無法存取，請確認 iPhone 藍芽連線或重新配對");
                    }
                    else
                    {
                        OnStatusMessage?.Invoke(this, "請在 iPhone 藍芽設定點擊電腦名稱連線...");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeviceManager] 掃描異常: {ex}");
            }
            finally
            {
                _scanGate.Release();
            }
        }

        private bool _adapterLogged;

        private async Task LogAdapterInfoOnceAsync()
        {
            if (_adapterLogged) return;
            _adapterLogged = true;
            try
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync();
                if (adapter == null)
                {
                    Logger.Log("[Adapter] 找不到預設藍牙介面卡！");
                    return;
                }

                // DeviceId 內含 VID/PID，可判斷是 Intel / Realtek / MediaTek 等晶片
                Logger.Log($"[Adapter] Id={adapter.DeviceId}");
                Logger.Log($"[Adapter] LE={adapter.IsLowEnergySupported}, Central={adapter.IsCentralRoleSupported}, " +
                           $"Peripheral={adapter.IsPeripheralRoleSupported}, LESecureConn={adapter.AreLowEnergySecureConnectionsSupported}");
                var radio = await adapter.GetRadioAsync();
                if (radio != null)
                {
                    Logger.Log($"[Adapter] Radio={radio.Name}, State={radio.State}");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Adapter] 讀取介面卡資訊失敗: {ex.Message}");
            }
        }

        private static async Task<HashSet<Guid>> GetCachedAmsContainerIdsAsync()
        {
            var result = new HashSet<Guid>();
            try
            {
                var services = await DeviceInformation.FindAllAsync(
                    GattDeviceService.GetDeviceSelectorFromUuid(AmsServiceUuid),
                    new[] { "System.Devices.ContainerId" });
                foreach (var svc in services)
                {
                    if (svc.Properties.TryGetValue("System.Devices.ContainerId", out var raw) && raw is Guid cid)
                    {
                        result.Add(cid);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[BLE] 查詢快取 AMS 服務介面略過: {ex.Message}");
            }
            return result;
        }

        private async Task<(List<BluetoothLEDevice> Devices, Dictionary<string, Guid> ContainerIds)> SyncTrackedDevicesAsync(
            DeviceInformationCollection pairedDevices)
        {
            var containerIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var currentIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var info in pairedDevices)
            {
                currentIds.Add(info.Id);
                if (info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) && raw is Guid cid)
                {
                    containerIds[info.Id] = cid;
                }
            }

            // 清理已解除配對的裝置
            List<BluetoothLEDevice> removed = new();
            lock (_stateLock)
            {
                var staleIds = _trackedDevices.Keys.Where(id => !currentIds.Contains(id)).ToList();
                foreach (var staleId in staleIds)
                {
                    if (_trackedDevices.TryGetValue(staleId, out var staleDev))
                    {
                        if (ReferenceEquals(staleDev, _activeBleDevice))
                        {
                            ResetActiveAmsConnection(clearMetadata: true);
                        }
                        staleDev.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                        removed.Add(staleDev);
                        _trackedDevices.Remove(staleId);
                    }
                    _deviceFailCounts.Remove(staleId);
                    _deviceBackoffUntil.Remove(staleId);
                    _lastConnectAttempt.Remove(staleId);
                }
            }
            foreach (var dev in removed)
            {
                dev.Dispose();
            }

            // 取得或建立每個已配對 BLE 裝置的追蹤物件（不因掃描其他裝置而銷毀原本的監聽）
            var list = new List<BluetoothLEDevice>();
            foreach (var info in pairedDevices)
            {
                BluetoothLEDevice? dev = null;
                lock (_stateLock)
                {
                    _trackedDevices.TryGetValue(info.Id, out dev);
                }

                if (dev == null)
                {
                    BluetoothLEDevice? created = null;
                    try
                    {
                        created = await BluetoothLEDevice.FromIdAsync(info.Id);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[BLE] 開啟裝置 '{info.Name}' 失敗: {ex.Message}");
                        continue;
                    }

                    if (created == null) continue;

                    bool duplicate = false;
                    lock (_stateLock)
                    {
                        if (_trackedDevices.TryGetValue(info.Id, out var existing))
                        {
                            duplicate = true;
                            dev = existing;
                        }
                        else
                        {
                            _trackedDevices[info.Id] = created;
                            created.ConnectionStatusChanged += BleDev_ConnectionStatusChanged;
                            dev = created;
                            Logger.Log($"[BLE] 追蹤裝置 '{created.Name}' (Addr={created.BluetoothAddress:X12}, Type={created.BluetoothAddressType}, Status={created.ConnectionStatus})");
                            try
                            {
                                var pairing = created.DeviceInformation?.Pairing;
                                Logger.Log($"[BLE] 配對資訊: IsPaired={pairing?.IsPaired}, Protection={pairing?.ProtectionLevel}, " +
                                           $"SecureConn={created.WasSecureConnectionUsedForPairing}, Access={created.DeviceAccessInformation?.CurrentStatus}");
                            }
                            catch (Exception ex)
                            {
                                Logger.Log($"[BLE] 讀取配對資訊失敗: {ex.Message}");
                            }
                        }
                    }

                    if (duplicate)
                    {
                        created.Dispose();
                    }
                }

                if (dev != null) list.Add(dev);
            }

            return (list, containerIds);
        }

        private bool IsInBackoff(string deviceId)
        {
            lock (_stateLock)
            {
                return _deviceBackoffUntil.TryGetValue(deviceId, out var until) && DateTime.UtcNow < until;
            }
        }

        private void RecordFailureBackoff(string deviceId)
        {
            lock (_stateLock)
            {
                int count = _deviceFailCounts.TryGetValue(deviceId, out var prev) ? prev + 1 : 1;
                _deviceFailCounts[deviceId] = count;

                // 指數退避：3s -> 10s -> 30s -> 60s，避免不斷喚醒或打架藍芽驅動
                int delaySeconds = count switch
                {
                    1 => 3,
                    2 => 10,
                    3 => 30,
                    _ => 60
                };
                _deviceBackoffUntil[deviceId] = DateTime.UtcNow.AddSeconds(delaySeconds);
                Logger.Log($"[BLE] 裝置進入退避冷卻 {delaySeconds} 秒 (連續失敗 {count} 次)");
            }
        }

        private void ClearBackoff(string deviceId)
        {
            lock (_stateLock)
            {
                _deviceFailCounts.Remove(deviceId);
                _deviceBackoffUntil.Remove(deviceId);
            }
        }

        // Called only while holding _stateLock.
        private void ResetActiveAmsConnection(bool clearMetadata)
        {
            var previous = _connectionLifetime;
            _connectionLifetime = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();

            if (_entityUpdateChar != null)
                _entityUpdateChar.ValueChanged -= EntityUpdateChar_ValueChanged;

            if (_gattSession != null)
                _gattSession.SessionStatusChanged -= GattSession_SessionStatusChanged;

            _remoteCommandChar = null;
            _entityUpdateChar = null;
            _amsService?.Dispose();
            _amsService = null;
            _gattSession?.Dispose();
            _gattSession = null;
            _activeBleDevice = null;

            if (clearMetadata)
            {
                _title = "";
                _artist = "";
                _album = "";
                _isPlaying = false;
                _volume = null;
                _duration = null;
                _elapsedTime = null;
                _playbackRate = 0;
            }
        }

        private void GattSession_SessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
        {
            try
            {
                Logger.Log($"[GattSession] Status={args.Status}, Error={args.Error}");
                if (args.Status == GattSessionStatus.Closed)
                {
                    bool shouldNotify = false;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(sender, _gattSession))
                        {
                            shouldNotify = _remoteCommandChar != null;
                            ResetActiveAmsConnection(clearMetadata: true);
                        }
                    }

                    if (shouldNotify)
                    {
                        OnStatusMessage?.Invoke(this, "iPhone 藍芽工作階段已關閉，等候重連...");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[GattSession] SessionStatusChanged 異常: {ex.Message}");
            }
        }

        private async void BleDev_ConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            try
            {
                Logger.Log($"[ConnectionStatusChanged] '{sender.Name}' 連線狀態: {sender.ConnectionStatus}");

                if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                {
                    bool wasActiveOrAttempting = false;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(sender, _activeBleDevice))
                        {
                            wasActiveOrAttempting = true;
                            ResetActiveAmsConnection(clearMetadata: true);
                        }
                    }

                    if (wasActiveOrAttempting)
                    {
                        OnStatusMessage?.Invoke(this, "iPhone 已中斷連線，等候重連...");
                    }
                    return;
                }

                // Connected 事件：若已連上其他 AMS 則略過
                if (IsAmsConnected) return;

                // 防止 Windows/驅動在 300ms 內連續抖動 Connected/Disconnected 造成握手風暴
                lock (_stateLock)
                {
                    if (_lastConnectAttempt.TryGetValue(sender.DeviceId, out var last) &&
                        (DateTime.UtcNow - last).TotalSeconds < 3)
                    {
                        Logger.Log($"[ConnectionStatusChanged] '{sender.Name}' 連線狀態短時間重複觸發，略過本次握手");
                        return;
                    }
                }

                await Task.Delay(500);
                if (_disposed || IsAmsConnected || sender.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    return;

                // 不再因 Connected 事件清除退避：連線若每 10 秒自己斷一次，舊邏輯會無限重試 (log 中已連續失敗 400+ 次)
                await SetupAmsGattAsync(sender, expectedToken: null, forceUncachedOnRetry: true,
                    allowWake: false, respectBackoff: true);
            }
            catch (OperationCanceledException)
            {
                Logger.Log("[GATT] 連線已變更，取消舊握手");
            }
            catch (Exception ex)
            {
                Logger.Log($"[ConnectionStatusChanged] 異常: {ex}");
            }
        }

        private async Task<T> GattStepAsync<T>(string name,
            Func<IAsyncOperation<T>> operation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var elapsed = Stopwatch.StartNew();
            Logger.Log($"[GATT] {name} 開始");
            try
            {
                var result = await operation().AsTask(timeout.Token);
                Logger.Log($"[GATT] {name} 完成 ({elapsed.ElapsedMilliseconds}ms): {result}");
                return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"{name} 超過 12 秒 ({elapsed.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                Logger.Log($"[GATT] {name} 中止 ({elapsed.ElapsedMilliseconds}ms): {ex.Message}");
                throw;
            }
        }

        private static void RequireSuccess(GattCommunicationStatus status, string step)
        {
            if (status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"{step}: {status}");
        }

        private enum SetupOutcome
        {
            Connected,
            Failed,
            UnreachableWhileConnected
        }

        private async Task<TResult> QueryGattAsync<TResult>(
            string targetName,
            Func<BluetoothCacheMode, IAsyncOperation<TResult>> query,
            Func<TResult, GattCommunicationStatus> getStatus,
            Func<TResult, int> getCount,
            Action<TResult> disposeUnused,
            bool useCachedFirst,
            CancellationToken token)
        {
            if (!useCachedFirst)
            {
                return await GattStepAsync($"查詢 {targetName} (強制空中)", () => query(BluetoothCacheMode.Uncached), token);
            }

            var cached = await GattStepAsync($"查詢 {targetName} (快取)", () => query(BluetoothCacheMode.Cached), token);
            var status = getStatus(cached);
            if (status == GattCommunicationStatus.Success && getCount(cached) > 0)
            {
                return cached;
            }

            disposeUnused(cached);
            Logger.Log($"[GATT] 快取未命中 {targetName} ({status})，嘗試非快取空中查詢...");
            return await GattStepAsync($"查詢 {targetName} (空中)", () => query(BluetoothCacheMode.Uncached), token);
        }

        private async Task<SetupOutcome> SetupAmsGattAsync(
            BluetoothLEDevice bleDev,
            CancellationToken? expectedToken,
            bool forceUncachedOnRetry,
            bool allowWake,
            bool respectBackoff)
        {
            if (_disposed) return SetupOutcome.Failed;

            bool entered = false;
            GattSession? localSession = null;
            bool transferSessionOwnership = false;
            TypedEventHandler<GattSession, GattSessionStatusChangedEventArgs>? handshakeSessionLogger = null;

            try
            {
                await _setupGate.WaitAsync();
                entered = true;

                if (_disposed || IsAmsConnected) return SetupOutcome.Connected;

                // 進入閘門後必須重新檢查：排隊期間前一次握手可能已失敗並設下退避、或裝置已斷線。
                // 舊版只在排隊前檢查，導致上一個握手一失敗，排隊的掃描立刻對「已斷線」裝置再開一次 GattSession。
                if (respectBackoff && IsInBackoff(bleDev.DeviceId))
                {
                    return SetupOutcome.Failed;
                }

                if (!allowWake && bleDev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                {
                    return SetupOutcome.Failed;
                }

                CancellationToken token;
                lock (_stateLock)
                {
                    _lastConnectAttempt[bleDev.DeviceId] = DateTime.UtcNow;
                    if (_activeBleDevice != null && !ReferenceEquals(_activeBleDevice, bleDev))
                    {
                        ResetActiveAmsConnection(clearMetadata: false);
                    }
                    _activeBleDevice = bleDev;
                    token = expectedToken ?? _connectionLifetime.Token;
                }

                token.ThrowIfCancellationRequested();

                bool initialConnected = bleDev.ConnectionStatus == BluetoothConnectionStatus.Connected;
                Logger.Log($"[GATT] 準備連線 '{bleDev.Name}' (Conn={bleDev.ConnectionStatus}, Addr={bleDev.BluetoothAddress:X12}, Type={bleDev.BluetoothAddressType})");

                // 僅在目前為連線或嘗試建立 GATT 時開啟 GattSession；若最終失敗必須釋放，避免鎖死其他裝置或驅動
                try
                {
                    localSession = await GattSession.FromDeviceIdAsync(bleDev.BluetoothDeviceId);
                    if (localSession != null)
                    {
                        // 握手期間也記錄工作階段狀態與錯誤碼，才能分辨是驅動、射頻還是配對金鑰問題
                        var handshakeStart = Stopwatch.StartNew();
                        handshakeSessionLogger = (s, e) =>
                            Logger.Log($"[GATT] 握手中 GattSession 狀態變更: {e.Status}, Error={e.Error} (+{handshakeStart.ElapsedMilliseconds}ms)");
                        localSession.SessionStatusChanged += handshakeSessionLogger;
                        localSession.MaintainConnection = true;
                        Logger.Log($"[GATT] GattSession 就緒 (Status={localSession.SessionStatus}, MaxPdu={localSession.MaxPduSize}, CanMaintain={localSession.CanMaintainConnection})");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"[GATT] 啟用 GattSession 略過: {ex.Message}");
                }

                bool sawUnreachable = false;
                int maxAttempts = forceUncachedOnRetry ? 2 : 1;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();

                    // 若在嘗試途中裝置已經離線，不再浪費時間對離線裝置重試 Uncached
                    if (attempt > 1 && bleDev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    {
                        Logger.Log($"[GATT] '{bleDev.Name}' 已處於 {bleDev.ConnectionStatus}，中止後續重試");
                        break;
                    }

                    // 第 1 次優先走 Cached（避免低功耗待機時直接 Uncached 造成 Unreachable）；
                    // 若第 1 次拿到的快取無效或訂閱失敗（過期快取），第 2 次強制改走 Uncached 重抓！
                    bool useCachedFirst = (attempt == 1);

                    GattDeviceService? service = null;
                    GattCharacteristic? update = null;

                    try
                    {
                        Logger.Log($"[GATT] 讀取 '{bleDev.Name}' AMS 服務 (嘗試 {attempt}/{maxAttempts}, mode={(useCachedFirst ? "Cached->Uncached" : "Uncached")})...");

                        var services = await QueryGattAsync(
                            "AMS 服務",
                            mode => bleDev.GetGattServicesForUuidAsync(AmsServiceUuid, mode),
                            r => r.Status,
                            r => r.Services.Count,
                            r => { foreach (var s in r.Services) s.Dispose(); },
                            useCachedFirst,
                            token);

                        Logger.Log($"[GATT] AMS 服務結果: {services.Status}, 數量: {services.Services.Count}");
                        if (services.Status == GattCommunicationStatus.Unreachable) sawUnreachable = true;

                        foreach (var candidate in services.Services)
                        {
                            if (service == null && candidate.Uuid == AmsServiceUuid) service = candidate;
                            else candidate.Dispose();
                        }

                        RequireSuccess(services.Status, "查詢 AMS 服務");
                        if (service == null) throw new InvalidOperationException("裝置未提供 AMS 服務");

                        var chars = await QueryGattAsync(
                            "AMS 特徵碼",
                            mode => service.GetCharacteristicsAsync(mode),
                            r => r.Status,
                            r => r.Characteristics.Count,
                            _ => { },
                            useCachedFirst,
                            token);

                        Logger.Log($"[GATT] AMS 特徵碼結果: {chars.Status}, 數量: {chars.Characteristics.Count}");
                        if (chars.Status == GattCommunicationStatus.Unreachable) sawUnreachable = true;

                        RequireSuccess(chars.Status, "查詢 AMS 特徵碼");
                        var remote = chars.Characteristics.FirstOrDefault(c => c.Uuid == RemoteCommandCharUuid);
                        update = chars.Characteristics.FirstOrDefault(c => c.Uuid == EntityUpdateCharUuid);
                        if (remote == null || update == null)
                            throw new InvalidOperationException("未找齊 AMS 特徵碼");

                        RequireSuccess(await GattStepAsync("RemoteCommand 通知訂閱", () =>
                            remote.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.Notify), token), "RemoteCommand 通知訂閱");

                        update.ValueChanged += EntityUpdateChar_ValueChanged;

                        RequireSuccess(await GattStepAsync("EntityUpdate 通知訂閱", () =>
                            update.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.Notify), token), "EntityUpdate 通知訂閱");

                        RequireSuccess(await GattStepAsync("Track 屬性訂閱", () =>
                            update.WriteValueAsync(new byte[] { 2, 0, 1, 2, 3 }.AsBuffer(),
                                GattWriteOption.WriteWithResponse), token), "Track 屬性訂閱");

                        RequireSuccess(await GattStepAsync("Player 屬性訂閱", () =>
                            update.WriteValueAsync(new byte[] { 0, 1, 2 }.AsBuffer(),
                                GattWriteOption.WriteWithResponse), token), "Player 屬性訂閱");

                        lock (_stateLock)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!ReferenceEquals(bleDev, _activeBleDevice))
                                throw new OperationCanceledException("連線已失效");

                            _amsService = service;
                            _remoteCommandChar = remote;
                            _entityUpdateChar = update;
                            _gattSession = localSession;
                            if (_gattSession != null)
                            {
                                _gattSession.SessionStatusChanged += GattSession_SessionStatusChanged;
                            }
                            service = null;
                            update = null;
                            transferSessionOwnership = true;
                        }

                        ClearBackoff(bleDev.DeviceId);
                        Logger.Log($"[GATT] AMS 握手完全成功！(MaxPdu={localSession?.MaxPduSize})");
                        OnStatusMessage?.Invoke(this, $"AMS 已連線: {bleDev.Name}");
                        return SetupOutcome.Connected;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[SetupAmsGatt] 嘗試 {attempt}/{maxAttempts} 失敗: {ex.Message}");
                        if (ex.Message.Contains("Unreachable", StringComparison.OrdinalIgnoreCase))
                        {
                            sawUnreachable = true;
                        }
                    }
                    finally
                    {
                        if (update != null) update.ValueChanged -= EntityUpdateChar_ValueChanged;
                        service?.Dispose();
                    }

                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(400, token);
                    }
                }

                RecordFailureBackoff(bleDev.DeviceId);
                return (initialConnected && sawUnreachable)
                    ? SetupOutcome.UnreachableWhileConnected
                    : SetupOutcome.Failed;
            }
            catch (OperationCanceledException)
            {
                Logger.Log("[GATT] 連線已變更，取消舊握手");
                RecordFailureBackoff(bleDev.DeviceId);
                return SetupOutcome.Failed;
            }
            finally
            {
                if (localSession != null && handshakeSessionLogger != null)
                {
                    localSession.SessionStatusChanged -= handshakeSessionLogger;
                }

                if (!transferSessionOwnership)
                {
                    localSession?.Dispose();
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_activeBleDevice, bleDev) && _remoteCommandChar == null)
                        {
                            _activeBleDevice = null;
                        }
                    }
                }

                if (entered) _setupGate.Release();
            }
        }

        private void EntityUpdateChar_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                byte[] data = args.CharacteristicValue.ToArray();
                if (data.Length < 3) return;

                byte entityId = data[0];
                byte attrId = data[1];
                string val = data.Length > 3 ? Encoding.UTF8.GetString(data, 3, data.Length - 3) : "";

                Logger.Log($"[AMS Track Data] Entity={entityId}, Attr={attrId}, Value='{val}'");

                bool shouldNotify = false;
                lock (_stateLock)
                {
                    if (entityId == 2) // Track
                    {
                        switch (attrId)
                        {
                            case 0: _artist = val; break;
                            case 1: _album = val; break;
                            case 2:
                                // iOS 不保證 Track 屬性的通知順序；Duration (Attr 3)
                                // 經常會早於 Title (Attr 2) 抵達，不能在這裡清掉它。
                                if (!string.Equals(_title, val, StringComparison.Ordinal))
                                {
                                    _elapsedTime = null;
                                }
                                _title = val;
                                break;
                            case 3:
                                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
                                {
                                    _duration = Math.Max(0, duration);
                                }
                                break;
                        }
                        shouldNotify = true;
                    }
                    else if (entityId == 0 && attrId == 1) // PlaybackInfo
                    {
                        if (!string.IsNullOrEmpty(val))
                        {
                            var parts = val.Split(',');
                            if (parts.Length > 0 && int.TryParse(parts[0], out int st))
                            {
                                _isPlaying = (st == 1);
                                if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double rate))
                                {
                                    _playbackRate = rate;
                                }
                                if (parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double elapsedTime))
                                {
                                    _elapsedTime = Math.Max(0, elapsedTime);
                                }
                                Logger.Log($"[AMS PlaybackState] 播放狀態更新為: {(_isPlaying ? "Playing" : "Paused")}");
                                shouldNotify = true;
                            }
                        }
                    }
                    else if (entityId == 0 && attrId == 2) // Volume (0.0～1.0)
                    {
                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume))
                        {
                            _volume = Math.Clamp(volume, 0, 1);
                            Logger.Log($"[AMS Volume] 手機音量更新為: {_volume:P0}");
                            shouldNotify = true;
                        }
                    }
                }

                if (shouldNotify)
                {
                    TriggerMediaUpdated();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS ValueChanged] 解析錯誤: {ex.Message}");
            }
        }

        private void TriggerMediaUpdated()
        {
            BleMediaInfoEventArgs snapshot;
            lock (_stateLock)
            {
                snapshot = new BleMediaInfoEventArgs
                {
                    Title = string.IsNullOrWhiteSpace(_title) ? "未知曲目" : _title,
                    Artist = string.IsNullOrWhiteSpace(_artist) ? "未知歌手" : _artist,
                    Album = _album,
                    IsPlaying = _isPlaying,
                    Volume = _volume,
                    Duration = _duration,
                    ElapsedTime = _elapsedTime,
                    PlaybackRate = _playbackRate
                };
            }
            OnMediaUpdated?.Invoke(this, snapshot);
        }

        public async Task<bool> NextTrackAsync() => await SendCommandAsync(3);
        public async Task<bool> PreviousTrackAsync() => await SendCommandAsync(4);
        public async Task<bool> VolumeUpAsync() => await SendCommandAsync(5);
        public async Task<bool> VolumeDownAsync() => await SendCommandAsync(6);

        // 【普雷拋死徹底修復】
        // 優先送 Toggle (2)，若無效補發明確的 Play (0) / Pause (1)
        public async Task<bool> TogglePlayPauseAsync()
        {
            Logger.Log("[AMS Toggle] 發送 TogglePlayPause (2)...");
            bool ok = await SendCommandAsync(2);

            bool currentlyPlaying;
            lock (_stateLock)
            {
                currentlyPlaying = _isPlaying;
            }

            // 輔助雙重保險
            byte explicitCmd = currentlyPlaying ? (byte)1 : (byte)0;
            Logger.Log($"[AMS Toggle] 補發狀態命令: {explicitCmd} ({(explicitCmd == 1 ? "Pause" : "Play")})");
            await SendCommandAsync(explicitCmd);

            return ok;
        }

        private async Task<bool> SendCommandAsync(byte cmdId)
        {
            GattCharacteristic? remoteChar;
            lock (_stateLock)
            {
                remoteChar = _remoteCommandChar;
            }

            if (remoteChar == null) return false;

            try
            {
                byte[] payload = new byte[] { cmdId };
                var writeOption = remoteChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                    ? GattWriteOption.WriteWithoutResponse
                    : GattWriteOption.WriteWithResponse;

                var res = await remoteChar.WriteValueAsync(payload.AsBuffer(), writeOption);
                Logger.Log($"[AMS SendCommand] 指令 {cmdId} 發送 ({writeOption}) 結果: {res}");
                if (res == GattCommunicationStatus.Success)
                {
                    return true;
                }

                if (res == GattCommunicationStatus.Unreachable || res == GattCommunicationStatus.AccessDenied)
                {
                    HandleDeadConnection($"寫入指令失敗 ({res})");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS SendCommand] 異常: {ex.Message}");
                HandleDeadConnection($"寫入指令異常 ({ex.Message})");
            }

            return false;
        }

        private void HandleDeadConnection(string reason)
        {
            Logger.Log($"[DeviceManager] 偵測到 AMS 連線失效 ({reason})，重設連線以利自動重連");
            lock (_stateLock)
            {
                ResetActiveAmsConnection(clearMetadata: false);
            }
            OnStatusMessage?.Invoke(this, "AMS 連線失效，正在重新連線...");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            List<BluetoothLEDevice> toDispose;
            lock (_stateLock)
            {
                ResetActiveAmsConnection(clearMetadata: true);
                toDispose = _trackedDevices.Values.ToList();
                _trackedDevices.Clear();
            }

            foreach (var dev in toDispose)
            {
                dev.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                dev.Dispose();
            }

            _scanGate.Dispose();
            _setupGate.Dispose();
        }
    }
}
