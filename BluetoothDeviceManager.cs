using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Storage.Streams;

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
        public DateTime? ElapsedTimeTimestampUtc { get; set; }
        public double PlaybackRate { get; set; }
        public long Sequence { get; set; }
    }

    public sealed class BleBatteryInfoEventArgs : EventArgs
    {
        public int? Level { get; init; }
        public bool IsCharging { get; init; }
    }

    public class BluetoothDeviceManager : IDisposable
    {
        // Apple Media Service (AMS) 官方規範 128-bit UUIDs
        public static readonly Guid AmsServiceUuid = new("89D3502B-0F36-433A-8EF4-C502AD55F8DC");
        public static readonly Guid RemoteCommandCharUuid = new("9B3C81D8-57B1-4A8A-B8DF-0E56F7CA51C2");
        public static readonly Guid EntityUpdateCharUuid = new("2F7CABCE-808D-411F-9A0C-BB92BA96C102");
        public static readonly Guid EntityAttributeCharUuid = new("C6B2F38C-23AB-46D8-A6AB-A3A870BBD5D7");
        public static readonly Guid CompanionPeripheralServiceUuid = new("A7E5C1D0-4B8F-4E92-9A61-3C5F7E8D9B01");
        public static readonly Guid CompanionHandshakeCharUuid = new("A7E5C1D1-4B8F-4E92-9A61-3C5F7E8D9B01");
        // 標準 Bluetooth SIG Battery Service (BAS) UUIDs (iOS 原生提供)
        public static readonly Guid BatteryServiceUuid = new("0000180F-0000-1000-8000-00805F9B34FB");
        public static readonly Guid BatteryLevelCharUuid = new("00002A19-0000-1000-8000-00805F9B34FB");
        public static readonly Guid BatteryPowerStateCharUuid = new("00002A1A-0000-1000-8000-00805F9B34FB");
        public static readonly Guid BatteryLevelStateCharUuid = new("00002A1B-0000-1000-8000-00805F9B34FB");
        // 標準 Bluetooth SIG HID Service UUID (用來排除藍牙滑鼠/鍵盤/控制器)
        public static readonly Guid HidServiceUuid = new("00001812-0000-1000-8000-00805F9B34FB");

        private readonly Dictionary<string, BluetoothLEDevice> _trackedDevices = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _deviceFailCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _shortAbortCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _deviceBackoffUntil = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _lastConnectAttempt = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownAmsDeviceIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownHidDeviceIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _everAttemptedWake = new(StringComparer.Ordinal);
        private readonly HashSet<ulong> _activePairingAddresses = new();
        private readonly HashSet<(byte EntityId, byte AttrId)> _pendingTruncatedAttrs = new();

        private BluetoothLEDevice? _activeBleDevice;
        private GattCharacteristic? _remoteCommandChar;
        private GattCharacteristic? _entityUpdateChar;
        private GattCharacteristic? _entityAttributeChar;
        private GattDeviceService? _amsService;
        private GattSession? _gattSession;
        private GattDeviceService? _batteryService;
        private GattCharacteristic? _batteryChar;
        private GattCharacteristic? _batteryPowerStateChar;
        private GattCharacteristic? _batteryLevelStateChar;
        private int? _batteryLevel;
        private bool _hasExplicitChargingState;
        private bool _explicitIsCharging;
        private bool _usbChargingDetected;
        private bool _inferredBleCharging;
        private DateTime _lastBatteryRiseUtc;

        private string _title = "";
        private string _artist = "";
        private string _album = "";
        private bool _isPlaying = false;
        private double? _volume;
        private double? _duration;
        private double _playbackRate;
        private bool _hasPlaybackInfoSinceConnect;
        private long _playbackStateSeq;
        private long _mediaEventSeq;
        private int _playbackRefreshQueued;

        private readonly SemaphoreSlim _scanGate = new(1, 1);
        private readonly SemaphoreSlim _setupGate = new(1, 1);
        private readonly SemaphoreSlim _gattIoGate = new(1, 1);
        private readonly SemaphoreSlim _peripheralGate = new(1, 1);
        private readonly SemaphoreSlim _radioResetGate = new(1, 1);
        private readonly SemaphoreSlim _blePairGate = new(1, 1);
        private readonly object _stateLock = new();
        private CancellationTokenSource _connectionLifetime = new();
        private CancellationTokenSource _operationCts = new();
        private CancellationTokenSource? _delayedRefreshCts;
        private GattServiceProvider? _peripheralProvider;
        private GattLocalCharacteristic? _peripheralChar;
        private bool _peripheralAdvertisingStarted;
        private bool _autoRadioResetUsed;
        private bool _autoClassicBleAssistUsed;
        private bool _gattQueuePoisoned;
        private bool _blePairInProgress;
        private bool _radioResetOrUnpairInProgress;
        private bool _radioResetCompletedSinceLastSuccess;
        private int _postResetStuckAtBaseMtuCount;
        private string? _lastKnownTargetPhoneName;
        private string? _activeStickyWarning;
        private bool _disposed;

        private sealed class ClassicPhoneInfo
        {
            public string Id { get; init; } = "";
            public string Name { get; init; } = "";
            public ulong Address { get; init; }
            public Guid? ContainerId { get; init; }
            public bool IsConnected { get; init; }
        }

        private sealed class BleAdvCandidate
        {
            public ulong Address;
            public BluetoothAddressType AddressType;
            public short MaxRssi = short.MinValue;
            public string LocalName = "";
            public bool IsConnectable;
            public bool IsApple;
            public bool HasAppleNearbyInfo;
            public bool IsAppleAccessoryBeacon;
            public bool AdvertisesAms;
        }

        public event EventHandler<BleMediaInfoEventArgs>? OnMediaUpdated;
        public event EventHandler<string>? OnStatusMessage;
        public event EventHandler<BleBatteryInfoEventArgs>? OnBatteryUpdated;
        public event EventHandler<bool>? OnAmsConnectionChanged;

        public int? BatteryLevel
        {
            get
            {
                lock (_stateLock)
                {
                    return _batteryLevel;
                }
            }
        }

        public bool IsBatteryCharging
        {
            get
            {
                lock (_stateLock)
                {
                    return GetEffectiveBatteryChargingLocked();
                }
            }
        }

        // Called only while holding _stateLock.
        private bool GetEffectiveBatteryChargingLocked() =>
            _hasExplicitChargingState ? _explicitIsCharging : (_usbChargingDetected || _inferredBleCharging);

        private void RaiseBatteryUpdated(int? level, bool isCharging)
        {
            OnBatteryUpdated?.Invoke(this, new BleBatteryInfoEventArgs
            {
                Level = level,
                IsCharging = isCharging
            });
        }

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

        public bool IsPlaying
        {
            get
            {
                lock (_stateLock)
                {
                    return _isPlaying;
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

        private CancellationToken GetOperationToken()
        {
            lock (_stateLock)
            {
                return _operationCts.Token;
            }
        }

        private void CancelAndReplaceOperationCts()
        {
            CancellationTokenSource previous;
            lock (_stateLock)
            {
                previous = _operationCts;
                _operationCts = new CancellationTokenSource();
            }
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }

        private CancellationTokenSource LinkWithOperationToken(CancellationToken? externalToken = null)
        {
            for (int i = 0; i < 3; i++)
            {
                var opToken = GetOperationToken();
                try
                {
                    return externalToken.HasValue
                        ? CancellationTokenSource.CreateLinkedTokenSource(opToken, externalToken.Value)
                        : CancellationTokenSource.CreateLinkedTokenSource(opToken);
                }
                catch (ObjectDisposedException)
                {
                }
            }
            return externalToken.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(externalToken.Value)
                : new CancellationTokenSource();
        }

        private void SetStickyWarningStatus(string message)
        {
            lock (_stateLock)
            {
                _activeStickyWarning = message;
            }
            OnStatusMessage?.Invoke(this, message);
        }

        private void ClearStickyWarning()
        {
            lock (_stateLock)
            {
                _activeStickyWarning = null;
            }
        }

        private bool HasStickyWarning()
        {
            lock (_stateLock)
            {
                return !string.IsNullOrEmpty(_activeStickyWarning);
            }
        }

        private bool IsTrackedInstance(BluetoothLEDevice dev)
        {
            lock (_stateLock)
            {
                return !_disposed &&
                       _trackedDevices.TryGetValue(dev.DeviceId, out var existing) &&
                       ReferenceEquals(existing, dev);
            }
        }

        private static bool IsDeviceInfoPaired(DeviceInformation info, HashSet<string>? knownPairedIds = null) =>
            (knownPairedIds != null && knownPairedIds.Contains(info.Id)) ||
            (info.Properties.TryGetValue("System.Devices.Aep.IsPaired", out var raw) && raw is bool isP && isP) ||
            info.Pairing?.IsPaired == true;

        private static async Task<bool> IsDevicePairedLiveAsync(BluetoothLEDevice bleDev)
        {
            try
            {
                if (bleDev.DeviceInformation?.Pairing?.IsPaired == true)
                {
                    return true;
                }
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                var freshInfo = await DeviceInformation.CreateFromIdAsync(
                    bleDev.DeviceId,
                    new[] { "System.Devices.Aep.IsPaired" });
                if (freshInfo == null) return false;
                return IsDeviceInfoPaired(freshInfo);
            }
            catch
            {
                return false;
            }
        }

        public Task ScanAndConnectPairedDevicesAsync()
        {
            if (_disposed || IsAmsConnected) return Task.CompletedTask;
            lock (_stateLock)
            {
                if (_blePairInProgress || _radioResetOrUnpairInProgress)
                {
                    return Task.CompletedTask;
                }
            }
            return ScanAndConnectPairedDevicesCoreAsync(force: false, waitForScanGate: false, GetOperationToken());
        }

        public async Task ForceRefreshAsync()
        {
            if (_disposed) return;

            lock (_stateLock)
            {
                if (_radioResetOrUnpairInProgress)
                {
                    Logger.Log("[DeviceManager] 藍牙重置或解除配對進行中，略過本次重新整理");
                    return;
                }
                _activeStickyWarning = null;
            }

            Logger.Log("[DeviceManager] 強制重新驗證並掃描 AMS 連線...");
            var opToken = GetOperationToken();

            bool hasActiveUpdateChar;
            lock (_stateLock)
            {
                hasActiveUpdateChar = _entityUpdateChar != null;
            }

            // 若目前自認已連線，先在 _gattIoGate 保護下測試寫入訂閱確認通道是否仍存活；若失敗則重設並重新掃描
            if (hasActiveUpdateChar)
            {
                bool pingHealthy = false;
                bool resetDueToFailure = false;
                CancellationToken pingLifetimeToken = CancellationToken.None;

                await _gattIoGate.WaitAsync(opToken);
                try
                {
                    GattCharacteristic? updateChar;
                    CancellationToken lifetimeToken;
                    lock (_stateLock)
                    {
                        updateChar = _entityUpdateChar;
                        lifetimeToken = _connectionLifetime.Token;
                    }
                    pingLifetimeToken = lifetimeToken;

                    if (updateChar != null && !lifetimeToken.IsCancellationRequested)
                    {
                        try
                        {
                            var trackStatus = await GattStepAsync("強制驗證 Track 訂閱", () =>
                                updateChar.WriteValueAsync(
                                    new byte[] { 2, 0, 1, 2, 3 }.AsBuffer(),
                                    GattWriteOption.WriteWithResponse),
                                lifetimeToken,
                                timeoutSeconds: 4.0);
                            var playerStatus = await GattStepAsync("強制驗證 Player 訂閱", () =>
                                updateChar.WriteValueAsync(
                                    new byte[] { 0, 1, 2 }.AsBuffer(),
                                    GattWriteOption.WriteWithResponse),
                                lifetimeToken,
                                timeoutSeconds: 4.0);

                            if (trackStatus == GattCommunicationStatus.Success &&
                                playerStatus == GattCommunicationStatus.Success)
                            {
                                pingHealthy = true;
                            }
                            else
                            {
                                Logger.Log($"[DeviceManager] 現有 AMS 訂閱檢查失敗 (Track={trackStatus}, Player={playerStatus})，重設連線");
                                resetDueToFailure = true;
                            }
                        }
                        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                        {
                            resetDueToFailure = true;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"[DeviceManager] 現有 AMS 連線異常 ({ex.Message})，重設連線");
                            resetDueToFailure = true;
                        }
                    }
                    else
                    {
                        resetDueToFailure = true;
                    }
                }
                finally
                {
                    _gattIoGate.Release();
                }

                if (pingHealthy)
                {
                    Logger.Log("[DeviceManager] 現有 AMS 連線健康，已重新刷新屬性訂閱");
                    OnStatusMessage?.Invoke(this, $"AMS 已連線: {ConnectedDeviceName}");
                    _ = HydrateInitialAmsAttributesAsync(pingLifetimeToken);
                    _ = RefreshPlaybackInfoAsync("ForceRefresh");
                    _ = RefreshBatteryAsync();
                    return;
                }

                if (resetDueToFailure)
                {
                    bool wasConnected;
                    lock (_stateLock)
                    {
                        wasConnected = _remoteCommandChar != null;
                        ResetActiveAmsConnection(clearMetadata: true);
                    }
                    if (wasConnected)
                    {
                        RaiseBatteryUpdated(null, false);
                        OnAmsConnectionChanged?.Invoke(this, false);
                    }
                }
            }
            else
            {
                bool wasConnected;
                lock (_stateLock)
                {
                    wasConnected = _remoteCommandChar != null;
                    ResetActiveAmsConnection(clearMetadata: true);
                }
                if (wasConnected)
                {
                    RaiseBatteryUpdated(null, false);
                    OnAmsConnectionChanged?.Invoke(this, false);
                }
            }

            await _setupGate.WaitAsync(opToken);
            try
            {
                lock (_stateLock)
                {
                    _deviceFailCounts.Clear();
                    _shortAbortCounts.Clear();
                    _deviceBackoffUntil.Clear();
                    _lastConnectAttempt.Clear();
                    _everAttemptedWake.Clear();
                }

                // 手動重新整理時在 _setupGate 保護下釋放舊控制代碼，避免與正在執行的握手互相競態處置
                EvictAllTrackedDevices();
            }
            finally
            {
                _setupGate.Release();
            }

            bool poisoned;
            lock (_stateLock)
            {
                poisoned = _gattQueuePoisoned;
            }

            if (poisoned)
            {
                await ResetBluetoothRadioAsync("手動重新整理時偵測到 GATT 佇列曾卡死");
                return;
            }

            await ScanAndConnectPairedDevicesCoreAsync(force: true, waitForScanGate: true, opToken);
        }

        private async Task ScanAndConnectPairedDevicesCoreAsync(bool force, bool waitForScanGate, CancellationToken opToken)
        {
            if (_disposed || opToken.IsCancellationRequested) return;

            bool scanGateEntered = false;
            try
            {
                scanGateEntered = waitForScanGate
                    ? await _scanGate.WaitAsync(8000, opToken)
                    : await _scanGate.WaitAsync(0);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!scanGateEntered) return;

            bool triggerAutoRadioReset = false;
            string? autoBlePairTargetName = null;
            List<BluetoothLEDevice> candidates = new();
            HashSet<Guid> pairedBleContainerIds = new();
            int discoveredCount = 0;
            int pairedCount = 0;
            int backedOffCount = 0;
            bool abortedEarly = false;

            try
            {
                lock (_stateLock)
                {
                    if (_disposed || _radioResetOrUnpairInProgress || opToken.IsCancellationRequested)
                    {
                        abortedEarly = true;
                    }
                }
                if (abortedEarly || IsAmsConnected) return;

                await EnsurePeripheralAdvertisingAsync();

                Logger.Log("[DeviceManager] 開始掃描已配對 BLE 裝置...");
                await LogAdapterInfoOnceAsync();
                string[] aepProps =
                {
                    "System.Devices.Aep.ContainerId",
                    "System.Devices.Aep.IsConnected",
                    "System.Devices.Aep.Bluetooth.Le.IsConnectable",
                    "System.Devices.Aep.IsPaired"
                };
                var pairedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                    aepProps);
                var connectedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected),
                    aepProps);

                var pairedIds = new HashSet<string>(pairedDevices.Select(d => d.Id), StringComparer.Ordinal);
                pairedCount = pairedDevices.Count;

                var mergedMap = new Dictionary<string, DeviceInformation>(StringComparer.Ordinal);
                foreach (var info in pairedDevices)
                {
                    mergedMap[info.Id] = info;
                    if (info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var rawCid) &&
                        rawCid is Guid bleCid)
                    {
                        pairedBleContainerIds.Add(bleCid);
                    }
                }
                int connectedPairedCount = 0;
                foreach (var info in connectedDevices)
                {
                    if (!IsDeviceInfoPaired(info, pairedIds))
                    {
                        continue;
                    }
                    connectedPairedCount++;
                    if (!mergedMap.ContainsKey(info.Id))
                    {
                        mergedMap[info.Id] = info;
                    }
                }
                var discoveredDevices = mergedMap.Values.ToList();
                discoveredCount = discoveredDevices.Count;
                Logger.Log($"[BLE] 找到 {pairedDevices.Count} 個已配對 BLE 裝置，目前連線中 {connectedPairedCount} 個 (含未配對共 {connectedDevices.Count} 個)");

                // 查詢系統目前已知的 AMS / HID GATT 服務介面，優先嘗試曾提供過 AMS 的裝置容器並排除 HID 周邊
                var amsContainerIds = await GetCachedAmsContainerIdsAsync();
                var hidContainerIds = await GetCachedHidContainerIdsAsync();

                (candidates, backedOffCount) = await SyncTrackedDevicesAsync(discoveredDevices, pairedIds, amsContainerIds, hidContainerIds, force);
            }
            catch (OperationCanceledException)
            {
                abortedEarly = true;
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeviceManager] 掃描異常: {ex}");
                abortedEarly = true;
            }
            finally
            {
                _scanGate.Release();
            }

            if (abortedEarly || _disposed || IsAmsConnected || opToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                bool anyUnreachableWhileConnected = false;
                bool anyStuckAtBaseMtu = false;
                bool poisoned;
                lock (_stateLock)
                {
                    if (_radioResetOrUnpairInProgress) return;
                    poisoned = _gattQueuePoisoned;
                }

                if (candidates.Count > 0)
                {
                    // 排序：1. 目前 ConnectionStatus == Connected 優先  2. 已知有 AMS 快取  3. 其他裝置
                    List<BluetoothLEDevice> ordered;
                    try
                    {
                        ordered = candidates
                            .OrderByDescending(d => SafeGetConnectionStatus(d) == BluetoothConnectionStatus.Connected)
                            .ThenByDescending(d => IsKnownAmsDevice(d.DeviceId))
                            .ToList();
                    }
                    catch
                    {
                        ordered = candidates;
                    }

                    foreach (var bleDev in ordered)
                    {
                        if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) return;
                        if (!IsTrackedInstance(bleDev)) continue;

                        if (!force && IsInBackoff(bleDev.DeviceId))
                        {
                            continue;
                        }

                        try
                        {
                            lock (_stateLock)
                            {
                                if (bleDev.BluetoothAddress != 0 && _activePairingAddresses.Contains(bleDev.BluetoothAddress))
                                {
                                    continue;
                                }
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            continue;
                        }

                        string bleName = "";
                        try { bleName = bleDev.Name ?? ""; } catch (ObjectDisposedException) { continue; }
                        if (IsKnownHidDevice(bleDev.DeviceId) || IsExcludedAppleDeviceName(bleName))
                        {
                            continue;
                        }

                        bool allowWake = (force && !poisoned) ||
                                         ConsumeInitialWakeQuota(bleDev.DeviceId);
                        var outcome = await SetupAmsGattAsync(bleDev, expectedToken: null, forceUncachedOnRetry: true,
                            allowWake: allowWake, respectBackoff: !force);
                        if (outcome == SetupOutcome.Connected)
                        {
                            return;
                        }

                        if (outcome == SetupOutcome.UnreachableWhileConnected)
                        {
                            anyUnreachableWhileConnected = true;
                        }
                        else if (outcome == SetupOutcome.StuckAtBaseMtu)
                        {
                            anyStuckAtBaseMtu = true;
                        }
                    }
                }

                if (!IsAmsConnected && !opToken.IsCancellationRequested)
                {
                    if (anyStuckAtBaseMtu)
                    {
                        bool shouldAutoReset = false;
                        int postResetCount = 0;
                        lock (_stateLock)
                        {
                            if (_radioResetCompletedSinceLastSuccess)
                            {
                                _postResetStuckAtBaseMtuCount++;
                                postResetCount = _postResetStuckAtBaseMtuCount;
                            }

                            if (!_autoRadioResetUsed)
                            {
                                _autoRadioResetUsed = true;
                                shouldAutoReset = true;
                            }
                        }

                        if (shouldAutoReset)
                        {
                            triggerAutoRadioReset = true;
                        }
                        else if (postResetCount >= 1)
                        {
                            SetStickyWarningStatus("⚠️ BLE 金鑰失效 (重設藍牙後仍卡在 MTU=23)：請右鍵「解除手機舊配對」，並在 iPhone 藍牙點「忘記此裝置」後重新配對");
                        }
                        else
                        {
                            SetStickyWarningStatus("⚠️ 藍牙卡在 MTU=23：請右鍵點「解除手機舊配對」或「重置電腦藍牙」");
                        }
                    }
                    else if (anyUnreachableWhileConnected)
                    {
                        if (!HasStickyWarning())
                        {
                            OnStatusMessage?.Invoke(this, "BLE GATT 無法存取，請確認 iPhone 藍芽連線或右鍵重置藍牙");
                        }
                    }
                    else if (backedOffCount > 0 && candidates.Count == 0)
                    {
                        // 裝置處於退避冷卻中，保留現有提示訊息以免覆寫
                    }
                    else
                    {
                        var classicOnlyPhones = await FindClassicOnlyPairedPhonesAsync(pairedBleContainerIds);
                        if (classicOnlyPhones.Count > 0)
                        {
                            var phone = classicOnlyPhones[0];
                            lock (_stateLock)
                            {
                                if (!string.IsNullOrWhiteSpace(phone.Name))
                                {
                                    _lastKnownTargetPhoneName = phone.Name;
                                }
                            }
                            Logger.Log($"[BLE] 偵測到手機 '{phone.Name}' (Addr={phone.Address:X12}, ClassicConn={phone.IsConnected}, Container={phone.ContainerId}) 僅配對傳統藍牙，缺少 BLE 配對通道");

                            if (phone.ContainerId.HasValue)
                            {
                                await TryPairSameContainerBleAsync(phone.ContainerId.Value, opToken);
                            }

                            if (!IsAmsConnected && !opToken.IsCancellationRequested)
                            {
                                bool shouldRunActiveBlePair = force;
                                if (!shouldRunActiveBlePair && phone.IsConnected)
                                {
                                    lock (_stateLock)
                                    {
                                        if (!_autoClassicBleAssistUsed)
                                        {
                                            _autoClassicBleAssistUsed = true;
                                            shouldRunActiveBlePair = true;
                                        }
                                    }
                                }

                                if (shouldRunActiveBlePair)
                                {
                                    autoBlePairTargetName = phone.Name;
                                }
                                else
                                {
                                    SetStickyWarningStatus($"⚠️ {phone.Name} 僅連上傳統藍牙（無 BLE），請右鍵點「主動配對 iPhone BLE 通道」");
                                }
                            }
                        }
                        else if (!HasStickyWarning())
                        {
                            if (discoveredCount == 0)
                            {
                                OnStatusMessage?.Invoke(this, "📡 BLE 廣播已就緒，請右鍵「主動配對 iPhone BLE 通道」或在手機配對電腦...");
                            }
                            else
                            {
                                OnStatusMessage?.Invoke(this, "📡 BLE 廣播待命中，請確認 iPhone 藍芽已連線...");
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeviceManager] 掃描連線流程異常: {ex}");
            }

            if (triggerAutoRadioReset && !_disposed && !IsAmsConnected && !opToken.IsCancellationRequested)
            {
                await ResetBluetoothRadioAsync("首次偵測到 BLE GATT MTU=23 逾時死鎖");
            }
            else if (autoBlePairTargetName != null && !_disposed && !IsAmsConnected && !opToken.IsCancellationRequested)
            {
                await ScanAndPairNearbyIphoneBleAsync(autoBlePairTargetName, isAutoAssist: !force);
            }
        }

        private static BluetoothConnectionStatus SafeGetConnectionStatus(BluetoothLEDevice dev)
        {
            try
            {
                return dev.ConnectionStatus;
            }
            catch (ObjectDisposedException)
            {
                return BluetoothConnectionStatus.Disconnected;
            }
        }

        private static bool IsLikelyPhoneName(string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            (name.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("iOS", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("iPadOS", StringComparison.OrdinalIgnoreCase));

        private static async Task<T> WithTimeoutAsync<T>(IAsyncOperation<T> operation, double timeoutSeconds)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            return await operation.AsTask(cts.Token);
        }

        private static async Task<List<ClassicPhoneInfo>> FindClassicOnlyPairedPhonesAsync(HashSet<Guid> pairedBleContainerIds)
        {
            var result = new List<ClassicPhoneInfo>();
            try
            {
                string[] props =
                {
                    "System.Devices.Aep.ContainerId",
                    "System.Devices.Aep.IsConnected"
                };
                var classicPaired = await DeviceInformation.FindAllAsync(
                    BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                    props);

                foreach (var info in classicPaired)
                {
                    Guid? cid = null;
                    if (info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var rawCid) && rawCid is Guid g)
                    {
                        cid = g;
                    }

                    if (cid.HasValue && pairedBleContainerIds.Contains(cid.Value))
                    {
                        continue;
                    }

                    bool aepConn = info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var rawConn) &&
                                   rawConn is bool b && b;

                    try
                    {
                        using var classicDev = await BluetoothDevice.FromIdAsync(info.Id);
                        if (classicDev == null) continue;

                        bool isPhone = classicDev.ClassOfDevice?.MajorClass == BluetoothMajorClass.Phone ||
                                       IsLikelyPhoneName(classicDev.Name) ||
                                       IsLikelyPhoneName(info.Name);
                        if (!isPhone) continue;

                        string name = !string.IsNullOrWhiteSpace(classicDev.Name)
                            ? classicDev.Name
                            : (string.IsNullOrWhiteSpace(info.Name) ? "iPhone" : info.Name);

                        result.Add(new ClassicPhoneInfo
                        {
                            Id = info.Id,
                            Name = name,
                            Address = classicDev.BluetoothAddress,
                            ContainerId = cid,
                            IsConnected = classicDev.ConnectionStatus == BluetoothConnectionStatus.Connected || aepConn
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[BLE] 檢查傳統藍牙裝置 '{info.Name}' 失敗: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[BLE] 查詢傳統藍牙已配對手機失敗: {ex.Message}");
            }

            return result
                .OrderByDescending(p => p.IsConnected)
                .ToList();
        }

        private BluetoothLEDevice RegisterTrackedBleDevice(BluetoothLEDevice bleDev, bool markKnownAms)
        {
            bool duplicate = false;
            BluetoothLEDevice tracked;
            lock (_stateLock)
            {
                if (_trackedDevices.TryGetValue(bleDev.DeviceId, out var existing))
                {
                    duplicate = true;
                    tracked = existing;
                }
                else
                {
                    _trackedDevices[bleDev.DeviceId] = bleDev;
                    bleDev.ConnectionStatusChanged += BleDev_ConnectionStatusChanged;
                    tracked = bleDev;
                }

                if (markKnownAms)
                {
                    _knownAmsDeviceIds.Add(tracked.DeviceId);
                }
            }

            if (duplicate)
            {
                bleDev.Dispose();
            }

            return tracked;
        }

        private readonly struct PairAttemptResult
        {
            public DevicePairingResultStatus Status { get; init; }
            public long ElapsedMs { get; init; }
            public bool PairingRequestedFired { get; init; }
            public DevicePairingProtectionLevel ProtectionUsed { get; init; }
            public bool CanPair { get; init; }
        }

        private static bool IsExcludedAppleDeviceName(string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            (name.Contains("MacBook", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("iMac", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Mac mini", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Mac Studio", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Mac Pro", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Watch", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Apple TV", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("HomePod", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Beats", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Magic Mouse", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Magic Keyboard", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Magic Trackpad", StringComparison.OrdinalIgnoreCase));

        private static bool IsGenericOrEmptyPhoneName(string? name) =>
            string.IsNullOrWhiteSpace(name) ||
            string.Equals(name, "iPhone", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "iPad", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "iOS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "iPadOS", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Bluetooth ", StringComparison.OrdinalIgnoreCase);

        private static bool IsDistinctSpecificDeviceName(string? name, string? targetPhoneName) =>
            !IsGenericOrEmptyPhoneName(name) &&
            !string.Equals(name, targetPhoneName, StringComparison.OrdinalIgnoreCase);

        private async Task TryPairSameContainerBleAsync(Guid containerId, CancellationToken opToken = default)
        {
            try
            {
                if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) return;

                string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(false) +
                                  $" AND System.Devices.Aep.ContainerId:=\"{{{containerId}}}\"";
                string[] props =
                {
                    "System.Devices.Aep.ContainerId",
                    "System.Devices.Aep.IsConnected"
                };

                DeviceInformationCollection sameContainerUnpaired;
                try
                {
                    using var linked = LinkWithOperationToken(opToken);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(4.0));
                    sameContainerUnpaired = await DeviceInformation.FindAllAsync(
                        selector,
                        props,
                        DeviceInformationKind.AssociationEndpoint).AsTask(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    Logger.Log("[BLEPair] 同容器 BLE 查詢逾時或已中止 (4s)");
                    return;
                }

                if (sameContainerUnpaired.Count == 0) return;

                Logger.Log($"[BLEPair] 在同 ContainerId={containerId} 找到 {sameContainerUnpaired.Count} 個未配對 BLE 節點，嘗試配對...");
                foreach (var bleInfo in sameContainerUnpaired)
                {
                    if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) return;

                    BluetoothLEDevice? bleDev = null;
                    try
                    {
                        bleDev = await WithTimeoutAsync(BluetoothLEDevice.FromIdAsync(bleInfo.Id), 4.0);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[BLEPair] 開啟同容器 BLE 節點失敗: {ex.Message}");
                        continue;
                    }

                    if (bleDev == null) continue;

                    ulong addr = 0;
                    bool keepOwnership = false;
                    try
                    {
                        addr = bleDev.BluetoothAddress;
                        if (addr != 0)
                        {
                            lock (_stateLock)
                            {
                                _activePairingAddresses.Add(addr);
                            }
                        }

                        if (await IsDevicePairedLiveAsync(bleDev))
                        {
                            var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: false);
                            keepOwnership = ReferenceEquals(tracked, bleDev);
                            if (addr != 0)
                            {
                                lock (_stateLock) { _activePairingAddresses.Remove(addr); }
                                addr = 0;
                            }
                            var outcome = await SetupAmsGattAsync(tracked, expectedToken: null, forceUncachedOnRetry: true,
                                allowWake: true, respectBackoff: false);
                            if (outcome == SetupOutcome.Connected || IsAmsConnected)
                            {
                                return;
                            }
                            continue;
                        }

                        var pairRes = await TryPairBleDeviceAsync(bleDev, opToken);
                        if (pairRes.Status == DevicePairingResultStatus.Paired ||
                            pairRes.Status == DevicePairingResultStatus.AlreadyPaired)
                        {
                            var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: false);
                            keepOwnership = ReferenceEquals(tracked, bleDev);
                            if (addr != 0)
                            {
                                lock (_stateLock) { _activePairingAddresses.Remove(addr); }
                                addr = 0;
                            }
                            var outcome = await SetupAmsGattAsync(tracked, expectedToken: null, forceUncachedOnRetry: true,
                                allowWake: true, respectBackoff: false);
                            if (outcome == SetupOutcome.Connected || IsAmsConnected)
                            {
                                return;
                            }
                        }
                    }
                    finally
                    {
                        if (addr != 0)
                        {
                            lock (_stateLock) { _activePairingAddresses.Remove(addr); }
                        }
                        if (!keepOwnership)
                        {
                            bleDev.Dispose();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[BLEPair] 同容器 BLE 查詢/配對失敗: {ex.Message}");
            }
        }

        public async Task<bool> ScanAndPairNearbyIphoneBleAsync(string? targetPhoneName = null, bool isAutoAssist = false)
        {
            if (_disposed) return false;
            if (IsAmsConnected) return true;
            if (!await _blePairGate.WaitAsync(0)) return false;

            using var linkedCts = LinkWithOperationToken();
            var opToken = linkedCts.Token;

            try
            {
                lock (_stateLock)
                {
                    if (_disposed || _radioResetOrUnpairInProgress)
                    {
                        return false;
                    }
                    _blePairInProgress = true;
                    _activeStickyWarning = null;
                }

                if (_disposed || opToken.IsCancellationRequested) return false;
                if (IsAmsConnected) return true;

                await EnsurePeripheralAdvertisingAsync();

                if (string.IsNullOrWhiteSpace(targetPhoneName))
                {
                    var classicPhones = await FindClassicOnlyPairedPhonesAsync(new HashSet<Guid>());
                    if (classicPhones.Count > 0)
                    {
                        targetPhoneName = classicPhones[0].Name;
                    }
                }

                if (string.IsNullOrWhiteSpace(targetPhoneName))
                {
                    var (_, foundName) = await FindTargetPhoneContainerAsync();
                    if (!string.IsNullOrWhiteSpace(foundName))
                    {
                        targetPhoneName = foundName;
                    }
                }

                if (string.IsNullOrWhiteSpace(targetPhoneName))
                {
                    lock (_stateLock)
                    {
                        if (!string.IsNullOrWhiteSpace(_lastKnownTargetPhoneName))
                        {
                            targetPhoneName = _lastKnownTargetPhoneName;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(targetPhoneName) && !IsGenericOrEmptyPhoneName(targetPhoneName))
                {
                    lock (_stateLock)
                    {
                        _lastKnownTargetPhoneName = targetPhoneName;
                    }
                }

                bool hasSpecificTargetName = !string.IsNullOrWhiteSpace(targetPhoneName) &&
                                             !IsGenericOrEmptyPhoneName(targetPhoneName);

                Logger.Log($"[BLEPair] 開始主動掃描附近可連線的 iPhone BLE 廣播 (TargetName='{targetPhoneName ?? ""}', Auto={isAutoAssist})...");
                OnStatusMessage?.Invoke(this, "📲 正在搜尋附近的 iPhone BLE 訊號（請解鎖手機並打開藍牙設定畫面）...");

                var candidates = new ConcurrentDictionary<ulong, BleAdvCandidate>();
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };

                TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> onReceived =
                    (s, args) =>
                    {
                        var cand = candidates.GetOrAdd(args.BluetoothAddress, addr => new BleAdvCandidate
                        {
                            Address = addr,
                            AddressType = args.BluetoothAddressType
                        });

                        lock (cand)
                        {
                            if (args.BluetoothAddressType != BluetoothAddressType.Unspecified)
                            {
                                cand.AddressType = args.BluetoothAddressType;
                            }
                            cand.IsConnectable |= args.IsConnectable;
                            if (args.RawSignalStrengthInDBm > cand.MaxRssi)
                            {
                                cand.MaxRssi = args.RawSignalStrengthInDBm;
                            }
                            if (!string.IsNullOrWhiteSpace(args.Advertisement.LocalName))
                            {
                                cand.LocalName = args.Advertisement.LocalName;
                            }
                            if (args.Advertisement.ServiceUuids.Contains(AmsServiceUuid))
                            {
                                cand.AdvertisesAms = true;
                            }

                            foreach (var m in args.Advertisement.ManufacturerData)
                            {
                                if (m.CompanyId != 0x004C) continue;
                                cand.IsApple = true;
                                byte[] bytes = m.Data.ToArray();
                                if (bytes.Length >= 1)
                                {
                                    if (bytes[0] == 0x10)
                                    {
                                        cand.HasAppleNearbyInfo = true;
                                    }
                                    else if (bytes[0] == 0x07 || bytes[0] == 0x12 || bytes[0] == 0x19)
                                    {
                                        cand.IsAppleAccessoryBeacon = true;
                                    }
                                }
                            }
                        }
                    };

                watcher.Received += onReceived;
                try
                {
                    watcher.Start();
                    await Task.Delay(5500, opToken);
                }
                catch (OperationCanceledException)
                {
                    Logger.Log("[BLEPair] 主動 BLE 掃描已取消");
                    return false;
                }
                catch (Exception ex)
                {
                    Logger.Log($"[BLEPair] 啟動 BLE 掃描失敗: {ex.Message}");
                    OnStatusMessage?.Invoke(this, $"⚠️ 無法掃描 BLE 裝置: {ex.Message}");
                    return false;
                }
                finally
                {
                    try { watcher.Stop(); } catch { }
                    watcher.Received -= onReceived;
                }

                if (_disposed || opToken.IsCancellationRequested) return false;

                var ranked = candidates.Values
                    .Where(c => c.IsConnectable && c.MaxRssi >= -82)
                    .Where(c => !IsExcludedAppleDeviceName(c.LocalName) ||
                                (!string.IsNullOrWhiteSpace(targetPhoneName) &&
                                 string.Equals(c.LocalName, targetPhoneName, StringComparison.OrdinalIgnoreCase)))
                    .Where(c => c.AdvertisesAms ||
                                c.HasAppleNearbyInfo ||
                                (c.IsApple && !c.IsAppleAccessoryBeacon) ||
                                IsLikelyPhoneName(c.LocalName) ||
                                (!string.IsNullOrWhiteSpace(targetPhoneName) &&
                                 string.Equals(c.LocalName, targetPhoneName, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(c => !string.IsNullOrWhiteSpace(targetPhoneName) &&
                                            string.Equals(c.LocalName, targetPhoneName, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(c => c.AdvertisesAms)
                    .ThenByDescending(c => !string.IsNullOrWhiteSpace(c.LocalName) &&
                                            c.LocalName.Contains("iPhone", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(c => IsLikelyPhoneName(c.LocalName))
                    .ThenByDescending(c => c.HasAppleNearbyInfo)
                    .ThenByDescending(c => c.MaxRssi)
                    .Take(12)
                    .ToList();

                Logger.Log($"[BLEPair] 掃描到 {candidates.Count} 個 BLE 廣播，篩選出 {ranked.Count} 個候選");
                foreach (var c in ranked)
                {
                    Logger.Log($"[BLEPair] 候選: Addr={c.Address:X12}, Type={c.AddressType}, RSSI={c.MaxRssi}, Name='{c.LocalName}', Apple={c.IsApple}, Nearby={c.HasAppleNearbyInfo}, AdvAms={c.AdvertisesAms}");
                }

                bool sawRejectedOrAssoc = false;
                bool sawFastBondReject = false;
                bool sawExactNameCandidate = false;
                DevicePairingResultStatus strongFailStatus = DevicePairingResultStatus.Failed;
                bool hasExactFailStatus = false;
                var deferredFallback = new List<(BleAdvCandidate Cand, bool IsGenericIos, short Rssi)>();

                async Task<bool> ProcessCandidateAsync(BleAdvCandidate cand, bool allowGenericFallback)
                {
                    if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) return false;

                    lock (_stateLock)
                    {
                        _activePairingAddresses.Add(cand.Address);
                    }

                    BluetoothLEDevice? bleDev = null;
                    bool keepOwnership = false;
                    try
                    {
                        try
                        {
                            bleDev = await WithTimeoutAsync(
                                BluetoothLEDevice.FromBluetoothAddressAsync(cand.Address, cand.AddressType),
                                timeoutSeconds: 4.0);
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"[BLEPair] 無法開啟 BLE 候選 {cand.Address:X12}: {ex.Message}");
                            return false;
                        }

                        if (bleDev == null || _disposed || opToken.IsCancellationRequested) return false;

                        string resolvedName = bleDev.Name ?? "";
                        bool exactName = !string.IsNullOrWhiteSpace(targetPhoneName) &&
                                         string.Equals(resolvedName, targetPhoneName, StringComparison.OrdinalIgnoreCase);
                        if (exactName)
                        {
                            sawExactNameCandidate = true;
                        }

                        if (!exactName && IsExcludedAppleDeviceName(resolvedName))
                        {
                            Logger.Log($"[BLEPair] 略過非 iOS/iPadOS 裝置 '{resolvedName}' ({cand.Address:X12})");
                            return false;
                        }

                        if (hasSpecificTargetName && !exactName && !allowGenericFallback)
                        {
                            bool isGenericIos = IsGenericOrEmptyPhoneName(resolvedName) || IsLikelyPhoneName(resolvedName);
                            deferredFallback.Add((cand, isGenericIos, cand.MaxRssi));
                            return false;
                        }

                        if (await IsDevicePairedLiveAsync(bleDev))
                        {
                            Logger.Log($"[BLEPair] '{resolvedName}' ({cand.Address:X12}) 已配對，直接建立 AMS 連線");
                            var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: true);
                            keepOwnership = ReferenceEquals(tracked, bleDev);
                            lock (_stateLock) { _activePairingAddresses.Remove(cand.Address); }

                            var outcome = await SetupAmsGattAsync(tracked, expectedToken: null,
                                forceUncachedOnRetry: true, allowWake: true, respectBackoff: false);
                            return outcome == SetupOutcome.Connected || IsAmsConnected;
                        }

                        bool hasAms = cand.AdvertisesAms || exactName;
                        if (!hasAms)
                        {
                            try
                            {
                                var probe = await WithTimeoutAsync(
                                    bleDev.GetGattServicesForUuidAsync(AmsServiceUuid, BluetoothCacheMode.Uncached),
                                    timeoutSeconds: 4.5);
                                int count = probe.Services.Count;
                                var status = probe.Status;
                                foreach (var svc in probe.Services)
                                {
                                    svc.Dispose();
                                }
                                Logger.Log($"[BLEPair] 探測 '{resolvedName}' ({cand.Address:X12}) AMS: Status={status}, Count={count}");
                                hasAms = (status == GattCommunicationStatus.Success && count > 0) ||
                                         status == GattCommunicationStatus.AccessDenied;
                            }
                            catch (Exception ex)
                            {
                                Logger.Log($"[BLEPair] 探測 '{resolvedName}' ({cand.Address:X12}) AMS 略過: {ex.Message}");
                            }
                        }

                        if (!hasAms)
                        {
                            Logger.Log($"[BLEPair] 略過非 AMS 候選 '{resolvedName}' ({cand.Address:X12})");
                            return false;
                        }

                        var pairRes = await TryPairBleDeviceAsync(bleDev, opToken);
                        if (pairRes.Status == DevicePairingResultStatus.Paired ||
                            pairRes.Status == DevicePairingResultStatus.AlreadyPaired)
                        {
                            var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: true);
                            keepOwnership = ReferenceEquals(tracked, bleDev);
                            lock (_stateLock) { _activePairingAddresses.Remove(cand.Address); }

                            var outcome = await SetupAmsGattAsync(tracked, expectedToken: null,
                                forceUncachedOnRetry: true, allowWake: true, respectBackoff: false);
                            if (outcome == SetupOutcome.Connected || IsAmsConnected)
                            {
                                return true;
                            }

                            await Task.Delay(1000, opToken);
                            await ScanAndConnectPairedDevicesCoreAsync(force: false, waitForScanGate: false, opToken);
                            return IsAmsConnected;
                        }

                        sawRejectedOrAssoc = true;
                        bool isFastReject = pairRes.Status == DevicePairingResultStatus.Failed &&
                                            pairRes.ProtectionUsed == DevicePairingProtectionLevel.None &&
                                            pairRes.ElapsedMs < 500 &&
                                            !pairRes.PairingRequestedFired;
                        if (isFastReject)
                        {
                            sawFastBondReject = true;
                        }

                        bool isStrongStatus =
                            pairRes.Status == DevicePairingResultStatus.RemoteDeviceHasAssociation ||
                            pairRes.Status == DevicePairingResultStatus.ConnectionRejected ||
                            pairRes.Status == DevicePairingResultStatus.AuthenticationFailure;

                        if (exactName || (!hasExactFailStatus && (isStrongStatus || strongFailStatus == DevicePairingResultStatus.Failed)))
                        {
                            strongFailStatus = pairRes.Status;
                            if (exactName) hasExactFailStatus = true;
                        }
                        return false;
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            _activePairingAddresses.Remove(cand.Address);
                        }
                        if (!keepOwnership)
                        {
                            bleDev?.Dispose();
                        }
                    }
                }

                foreach (var cand in ranked)
                {
                    if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) break;
                    if (await ProcessCandidateAsync(cand, allowGenericFallback: !hasSpecificTargetName))
                    {
                        return true;
                    }
                }

                if (!IsAmsConnected && !opToken.IsCancellationRequested && !sawExactNameCandidate && deferredFallback.Count > 0)
                {
                    var orderedFallback = deferredFallback
                        .OrderByDescending(x => x.IsGenericIos)
                        .ThenByDescending(x => x.Rssi)
                        .Select(x => x.Cand)
                        .ToList();

                    Logger.Log($"[BLEPair] 未在附近找到具名目標 '{targetPhoneName}'，改試 {orderedFallback.Count} 個其他 iPhone/iPad 候選...");
                    foreach (var cand in orderedFallback)
                    {
                        if (_disposed || IsAmsConnected || opToken.IsCancellationRequested) break;
                        if (await ProcessCandidateAsync(cand, allowGenericFallback: true))
                        {
                            return true;
                        }
                    }
                }

                if (!IsAmsConnected && !opToken.IsCancellationRequested)
                {
                    if (sawFastBondReject)
                    {
                        SetStickyWarningStatus("⚠️ iPhone 快速拒絕 BLE 配對 (<0.5s)：若曾配對過，請在 iPhone「設定 ➔ 藍牙」對此電腦點「忘記此裝置」，並停留在藍牙設定畫面後重試");
                    }
                    else if (sawRejectedOrAssoc)
                    {
                        if (strongFailStatus == DevicePairingResultStatus.RemoteDeviceHasAssociation ||
                            strongFailStatus == DevicePairingResultStatus.ConnectionRejected ||
                            strongFailStatus == DevicePairingResultStatus.AuthenticationFailure)
                        {
                            SetStickyWarningStatus($"⚠️ iPhone 拒絕 BLE 配對 ({strongFailStatus})：請右鍵「解除手機舊配對」並在手機忘記此電腦後重試");
                        }
                        else
                        {
                            SetStickyWarningStatus($"⚠️ iPhone BLE 配對未完成 ({strongFailStatus})，請解鎖手機後右鍵重試");
                        }
                    }
                    else if (ranked.Count == 0)
                    {
                        OnStatusMessage?.Invoke(this, "⚠️ 未掃描到附近的 iPhone BLE，請解鎖手機並打開「設定 ➔ 藍牙」畫面後右鍵重試");
                    }
                    else
                    {
                        OnStatusMessage?.Invoke(this, "⚠️ 未找到提供 AMS 的 iPhone，請解鎖手機並打開「設定 ➔ 藍牙」畫面後右鍵重試");
                    }
                }

                return IsAmsConnected;
            }
            catch (OperationCanceledException)
            {
                Logger.Log("[BLEPair] 主動 BLE 配對已取消");
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log($"[BLEPair] 主動 BLE 配對異常: {ex}");
                OnStatusMessage?.Invoke(this, $"⚠️ BLE 配對異常: {ex.Message}");
                return false;
            }
            finally
            {
                lock (_stateLock)
                {
                    _blePairInProgress = false;
                }
                _blePairGate.Release();
            }
        }

        private async Task<PairAttemptResult> TryPairBleDeviceAsync(BluetoothLEDevice bleDev, CancellationToken opToken = default)
        {
            DeviceInformation? devInfo = null;
            try
            {
                devInfo = await DeviceInformation.CreateFromIdAsync(bleDev.DeviceId);
            }
            catch
            {
            }
            devInfo ??= bleDev.DeviceInformation;

            if (devInfo?.Pairing == null)
            {
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.Failed,
                    ProtectionUsed = DevicePairingProtectionLevel.None,
                    CanPair = false
                };
            }

            if (devInfo.Pairing.IsPaired)
            {
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.AlreadyPaired,
                    ProtectionUsed = devInfo.Pairing.ProtectionLevel,
                    CanPair = true
                };
            }

            if (!devInfo.Pairing.CanPair)
            {
                Logger.Log($"[BLEPair] '{bleDev.Name}' CanPair=False，跳過 PairAsync");
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.NotReadyToPair,
                    ProtectionUsed = DevicePairingProtectionLevel.None,
                    CanPair = false
                };
            }

            bool pairingRequestedFired = false;
            TypedEventHandler<DeviceInformationCustomPairing, DevicePairingRequestedEventArgs> handler =
                (sender, args) =>
                {
                    pairingRequestedFired = true;
                    Logger.Log($"[BLEPair] PairingRequested: Kind={args.PairingKind}, Pin='{args.Pin}'");
                    if (args.PairingKind == DevicePairingKinds.ConfirmPinMatch && !string.IsNullOrEmpty(args.Pin))
                    {
                        OnStatusMessage?.Invoke(this, $"📲 請在 iPhone 點「配對」（驗證碼: {args.Pin}）");
                    }
                    else
                    {
                        OnStatusMessage?.Invoke(this, "📲 請在 iPhone 跳出的視窗點選「配對」...");
                    }
                    args.Accept();
                };

            devInfo.Pairing.Custom.PairingRequested += handler;
            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(opToken);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                string label = string.IsNullOrWhiteSpace(bleDev.Name) ? "iPhone" : bleDev.Name;
                OnStatusMessage?.Invoke(this, $"📲 已向 {label} 發送 BLE 配對請求，請留意手機螢幕並點「配對」...");

                DevicePairingResult res;
                try
                {
                    res = await devInfo.Pairing.Custom.PairAsync(
                        DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch,
                        DevicePairingProtectionLevel.EncryptionAndAuthentication).AsTask(cts.Token);
                }
                catch (ArgumentException)
                {
                    res = await devInfo.Pairing.Custom.PairAsync(
                        DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch,
                        DevicePairingProtectionLevel.Encryption).AsTask(cts.Token);
                }
                catch (NotSupportedException)
                {
                    res = await devInfo.Pairing.Custom.PairAsync(
                        DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch,
                        DevicePairingProtectionLevel.Encryption).AsTask(cts.Token);
                }

                sw.Stop();
                Logger.Log($"[BLEPair] PairAsync 完成: Status={res.Status}, Protection={res.ProtectionLevelUsed}, Elapsed={sw.ElapsedMilliseconds}ms, PairingRequested={pairingRequestedFired}");
                return new PairAttemptResult
                {
                    Status = res.Status,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    PairingRequestedFired = pairingRequestedFired,
                    ProtectionUsed = res.ProtectionLevelUsed,
                    CanPair = true
                };
            }
            catch (OperationCanceledException) when (!opToken.IsCancellationRequested)
            {
                sw.Stop();
                Logger.Log("[BLEPair] PairAsync 等待 25 秒逾時");
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.AuthenticationTimeout,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    PairingRequestedFired = pairingRequestedFired,
                    ProtectionUsed = DevicePairingProtectionLevel.None,
                    CanPair = true
                };
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.Failed,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    PairingRequestedFired = pairingRequestedFired,
                    ProtectionUsed = DevicePairingProtectionLevel.None,
                    CanPair = true
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                Logger.Log($"[BLEPair] PairAsync 異常: {ex.Message}");
                return new PairAttemptResult
                {
                    Status = DevicePairingResultStatus.Failed,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    PairingRequestedFired = pairingRequestedFired,
                    ProtectionUsed = DevicePairingProtectionLevel.None,
                    CanPair = true
                };
            }
            finally
            {
                devInfo.Pairing.Custom.PairingRequested -= handler;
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

        private static async Task<HashSet<Guid>> GetCachedHidContainerIdsAsync()
        {
            var result = new HashSet<Guid>();
            try
            {
                var services = await DeviceInformation.FindAllAsync(
                    GattDeviceService.GetDeviceSelectorFromUuid(HidServiceUuid),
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
                Logger.Log($"[BLE] 查詢快取 HID 服務介面略過: {ex.Message}");
            }
            return result;
        }

        private bool IsKnownHidDevice(string deviceId)
        {
            lock (_stateLock)
            {
                return _knownHidDeviceIds.Contains(deviceId);
            }
        }

        private async Task<(List<BluetoothLEDevice> Candidates, int BackedOffCount)> SyncTrackedDevicesAsync(
            IReadOnlyList<DeviceInformation> pairedDevices,
            HashSet<string> knownPairedIds,
            HashSet<Guid> amsContainerIds,
            HashSet<Guid> hidContainerIds,
            bool force)
        {
            var currentIds = new HashSet<string>(StringComparer.Ordinal);
            var skippedHidOrExcludedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var info in pairedDevices)
            {
                if (!IsDeviceInfoPaired(info, knownPairedIds)) continue;
                currentIds.Add(info.Id);

                bool hasAms = false;
                bool isHidOnly = false;
                if (info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                    raw is Guid cid)
                {
                    hasAms = amsContainerIds.Contains(cid);
                    isHidOnly = !hasAms && hidContainerIds.Contains(cid);
                }

                bool excludedByName = IsExcludedAppleDeviceName(info.Name);

                lock (_stateLock)
                {
                    if (hasAms)
                    {
                        _knownAmsDeviceIds.Add(info.Id);
                        _knownHidDeviceIds.Remove(info.Id);
                    }
                    else if (isHidOnly)
                    {
                        _knownHidDeviceIds.Add(info.Id);
                    }
                }

                if (isHidOnly || excludedByName)
                {
                    skippedHidOrExcludedIds.Add(info.Id);
                }
            }

            // 清理已解除配對或暫時離線移除的追蹤控制代碼（保留 _knownAmsDeviceIds 至明確解除配對為止）
            List<BluetoothLEDevice> removed = new();
            bool activeWasRemoved = false;
            lock (_stateLock)
            {
                var staleIds = _trackedDevices.Keys.Where(id => !currentIds.Contains(id)).ToList();
                foreach (var staleId in staleIds)
                {
                    if (_trackedDevices.TryGetValue(staleId, out var staleDev))
                    {
                        if (ReferenceEquals(staleDev, _activeBleDevice))
                        {
                            if (_remoteCommandChar != null) activeWasRemoved = true;
                            ResetActiveAmsConnection(clearMetadata: true);
                        }
                        staleDev.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                        removed.Add(staleDev);
                        _trackedDevices.Remove(staleId);
                    }
                    _deviceFailCounts.Remove(staleId);
                    _shortAbortCounts.Remove(staleId);
                    _deviceBackoffUntil.Remove(staleId);
                    _lastConnectAttempt.Remove(staleId);
                    _everAttemptedWake.Remove(staleId);
                }
            }
            foreach (var dev in removed)
            {
                dev.Dispose();
            }
            if (activeWasRemoved)
            {
                RaiseBatteryUpdated(null, false);
                OnAmsConnectionChanged?.Invoke(this, false);
            }

            // 取得或建立每個已配對 BLE 裝置的追蹤物件；處於退避冷卻中的裝置暫不重開控制代碼，讓 bthserv 徹底釋放資源
            var list = new List<BluetoothLEDevice>();
            int backedOffCount = 0;
            foreach (var info in pairedDevices)
            {
                if (!IsDeviceInfoPaired(info, knownPairedIds) || skippedHidOrExcludedIds.Contains(info.Id))
                {
                    continue;
                }

                if (!force && IsInBackoff(info.Id))
                {
                    backedOffCount++;
                    continue;
                }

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

                    if (!(knownPairedIds.Contains(info.Id) || await IsDevicePairedLiveAsync(created)))
                    {
                        created.Dispose();
                        continue;
                    }

                    info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var aepConnected);
                    info.Properties.TryGetValue("System.Devices.Aep.Bluetooth.Le.IsConnectable", out var aepConnectable);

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
                            if (!string.IsNullOrWhiteSpace(created.Name) &&
                                !IsGenericOrEmptyPhoneName(created.Name) &&
                                !IsExcludedAppleDeviceName(created.Name))
                            {
                                _lastKnownTargetPhoneName = created.Name;
                            }
                            Logger.Log($"[BLE] 追蹤裝置 '{created.Name}' (Addr={created.BluetoothAddress:X12}, Type={created.BluetoothAddressType}, Status={created.ConnectionStatus}, AepConn={aepConnected}, Connectable={aepConnectable}, CachedAms={_knownAmsDeviceIds.Contains(info.Id)})");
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

                if (dev != null)
                {
                    string devName = "";
                    try { devName = dev.Name ?? ""; } catch (ObjectDisposedException) { continue; }
                    if (!IsKnownHidDevice(dev.DeviceId) && !IsExcludedAppleDeviceName(devName))
                    {
                        list.Add(dev);
                    }
                }
            }

            return (list, backedOffCount);
        }

        private bool IsKnownAmsDevice(string deviceId)
        {
            lock (_stateLock)
            {
                return _knownAmsDeviceIds.Contains(deviceId);
            }
        }

        private bool ConsumeInitialWakeQuota(string deviceId)
        {
            lock (_stateLock)
            {
                if (_everAttemptedWake.Contains(deviceId))
                {
                    return false;
                }
                _everAttemptedWake.Add(deviceId);
                return true;
            }
        }

        private void EvictTrackedDevice(string deviceId, BluetoothLEDevice? expectedInstance = null)
        {
            BluetoothLEDevice? removed = null;
            lock (_stateLock)
            {
                if (_trackedDevices.TryGetValue(deviceId, out var dev))
                {
                    if (expectedInstance != null && !ReferenceEquals(dev, expectedInstance))
                    {
                        removed = expectedInstance;
                    }
                    else
                    {
                        if (ReferenceEquals(dev, _activeBleDevice) && _remoteCommandChar == null)
                        {
                            _activeBleDevice = null;
                        }
                        dev.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                        _trackedDevices.Remove(deviceId);
                        removed = dev;
                    }
                }
                else if (expectedInstance != null)
                {
                    removed = expectedInstance;
                }
            }

            if (removed != null)
            {
                removed.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                try
                {
                    removed.Dispose();
                    Logger.Log($"[BLE] 已釋放失敗的 BluetoothLEDevice 控制代碼，待退避結束後重建");
                }
                catch (Exception ex)
                {
                    Logger.Log($"[BLE] 釋放裝置控制代碼異常: {ex.Message}");
                }
            }
        }

        private void EvictAllTrackedDevices()
        {
            List<BluetoothLEDevice> removed;
            lock (_stateLock)
            {
                if (_remoteCommandChar != null) return;
                removed = _trackedDevices.Values.ToList();
                _trackedDevices.Clear();
            }

            foreach (var dev in removed)
            {
                dev.ConnectionStatusChanged -= BleDev_ConnectionStatusChanged;
                try { dev.Dispose(); } catch { }
            }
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
                _shortAbortCounts.Remove(deviceId);
                _deviceBackoffUntil.Remove(deviceId);
            }
        }

        // Called only while holding _stateLock.
        private void ResetActiveAmsConnection(bool clearMetadata)
        {
            _delayedRefreshCts?.Cancel();
            _pendingTruncatedAttrs.Clear();

            var previous = _connectionLifetime;
            _connectionLifetime = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();

            if (_entityUpdateChar != null)
                _entityUpdateChar.ValueChanged -= EntityUpdateChar_ValueChanged;

            if (_batteryChar != null)
                _batteryChar.ValueChanged -= BatteryChar_ValueChanged;

            if (_batteryPowerStateChar != null)
                _batteryPowerStateChar.ValueChanged -= BatteryStateChar_ValueChanged;

            if (_batteryLevelStateChar != null)
                _batteryLevelStateChar.ValueChanged -= BatteryStateChar_ValueChanged;

            if (_gattSession != null)
                _gattSession.SessionStatusChanged -= GattSession_SessionStatusChanged;

            _remoteCommandChar = null;
            _entityUpdateChar = null;
            _entityAttributeChar = null;
            _batteryChar = null;
            _batteryPowerStateChar = null;
            _batteryLevelStateChar = null;
            _hasExplicitChargingState = false;
            _explicitIsCharging = false;
            _hasPlaybackInfoSinceConnect = false;
            _batteryService?.Dispose();
            _batteryService = null;
            _amsService?.Dispose();
            _amsService = null;
            _gattSession?.Dispose();
            _gattSession = null;
            _activeBleDevice = null;
            Volatile.Write(ref _playbackRefreshQueued, 0);

            if (clearMetadata)
            {
                _title = "";
                _artist = "";
                _album = "";
                _isPlaying = false;
                _volume = null;
                _duration = null;
                _playbackRate = 0;
                _batteryLevel = null;
                _usbChargingDetected = false;
                _inferredBleCharging = false;
                _lastBatteryRiseUtc = DateTime.MinValue;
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
                            ResetActiveAmsConnection(clearMetadata: shouldNotify);
                        }
                    }

                    if (shouldNotify)
                    {
                        RaiseBatteryUpdated(null, false);
                        OnAmsConnectionChanged?.Invoke(this, false);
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
                if (_disposed) return;

                BluetoothConnectionStatus status;
                string devName;
                string devId;
                try
                {
                    status = sender.ConnectionStatus;
                    devName = sender.Name ?? "";
                    devId = sender.DeviceId;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                Logger.Log($"[ConnectionStatusChanged] '{devName}' 連線狀態: {status}");

                if (status == BluetoothConnectionStatus.Disconnected)
                {
                    bool wasFullyConnected = false;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(sender, _activeBleDevice))
                        {
                            wasFullyConnected = _remoteCommandChar != null;
                            ResetActiveAmsConnection(clearMetadata: wasFullyConnected);
                        }
                    }

                    if (wasFullyConnected)
                    {
                        RaiseBatteryUpdated(null, false);
                        OnAmsConnectionChanged?.Invoke(this, false);
                        OnStatusMessage?.Invoke(this, "iPhone 已中斷連線，等候重連...");
                    }
                    return;
                }

                // Connected 事件：若已連上其他 AMS 或正進行藍牙重置/配對，則略過
                if (IsAmsConnected) return;
                lock (_stateLock)
                {
                    if (_radioResetOrUnpairInProgress) return;
                }

                // Connected 事件：避免剛斷線又重連的極短時間重複觸發握手風暴
                await Task.Delay(500);
                if (_disposed || IsAmsConnected || !IsTrackedInstance(sender))
                    return;

                try
                {
                    if (sender.ConnectionStatus != BluetoothConnectionStatus.Connected)
                        return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!await IsDevicePairedLiveAsync(sender))
                {
                    return;
                }

                lock (_stateLock)
                {
                    if (_radioResetOrUnpairInProgress || !_trackedDevices.ContainsKey(devId))
                        return;

                    ulong addr = 0;
                    try { addr = sender.BluetoothAddress; } catch (ObjectDisposedException) { return; }
                    if (addr != 0 && _activePairingAddresses.Contains(addr))
                        return;

                    if (_lastConnectAttempt.TryGetValue(devId, out var last) &&
                        (DateTime.UtcNow - last).TotalSeconds < 2.5)
                    {
                        Logger.Log($"[ConnectionStatusChanged] '{devName}' 連線狀態短時間重複觸發，略過本次握手");
                        return;
                    }
                }

                var outcome = await SetupAmsGattAsync(sender, expectedToken: null, forceUncachedOnRetry: true,
                    allowWake: false, respectBackoff: true);
                if (outcome == SetupOutcome.StuckAtBaseMtu)
                {
                    bool shouldAutoReset = false;
                    int postResetCount = 0;
                    lock (_stateLock)
                    {
                        if (_radioResetCompletedSinceLastSuccess)
                        {
                            _postResetStuckAtBaseMtuCount++;
                            postResetCount = _postResetStuckAtBaseMtuCount;
                        }

                        if (!_autoRadioResetUsed)
                        {
                            _autoRadioResetUsed = true;
                            shouldAutoReset = true;
                        }
                    }

                    if (shouldAutoReset)
                    {
                        await ResetBluetoothRadioAsync("連線事件偵測到首次 BLE GATT MTU=23 逾時死鎖");
                    }
                    else if (postResetCount >= 1)
                    {
                        SetStickyWarningStatus("⚠️ BLE 金鑰失效 (重設藍牙後仍卡在 MTU=23)：請右鍵「解除手機舊配對」，並在 iPhone 藍牙點「忘記此裝置」後重新配對");
                    }
                    else
                    {
                        SetStickyWarningStatus("⚠️ 藍牙卡在 MTU=23：請右鍵點「解除手機舊配對」或「重置電腦藍牙」");
                    }
                }
            }
            catch (ObjectDisposedException)
            {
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
            Func<IAsyncOperation<T>> operation, CancellationToken token, double timeoutSeconds = 6.0)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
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
                Logger.Log($"[GATT] {name} 逾時 ({elapsed.ElapsedMilliseconds}ms, 上限 {timeoutSeconds:0.#}s)");
                throw new TimeoutException($"{name} 超過 {timeoutSeconds:0.#} 秒 ({elapsed.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                Logger.Log($"[GATT] {name} 中止 ({elapsed.ElapsedMilliseconds}ms): {ex.Message}");
                throw;
            }
        }

        private static async Task WaitForMtuNegotiationAsync(GattSession session, CancellationToken token)
        {
            if (session.MaxPduSize > 23) return;

            var tcs = new TaskCompletionSource<ushort>(TaskCreationOptions.RunContinuationsAsynchronously);
            TypedEventHandler<GattSession, object> handler = (s, _) =>
            {
                ushort pdu = s.MaxPduSize;
                if (pdu > 23)
                {
                    tcs.TrySetResult(pdu);
                }
            };

            session.MaxPduSizeChanged += handler;
            try
            {
                if (session.MaxPduSize > 23) return;

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(2500, delayCts.Token));
                delayCts.Cancel();

                if (completed == tcs.Task)
                {
                    Logger.Log($"[GATT] MTU 協商完成: MaxPdu={await tcs.Task}");
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    Logger.Log($"[GATT] 等待 MTU 協商 2500ms 後仍維持基礎值 MaxPdu={session.MaxPduSize}");
                }
            }
            finally
            {
                session.MaxPduSizeChanged -= handler;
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
            UnreachableWhileConnected,
            StuckAtBaseMtu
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
                return await GattStepAsync($"查詢 {targetName} (強制空中)", () => query(BluetoothCacheMode.Uncached), token, timeoutSeconds: 6.0);
            }

            try
            {
                // 快取查詢僅讀取本機快取，上限設 2 秒避免系統尚未完成列舉時卡死整個 10 秒連線視窗
                var cached = await GattStepAsync($"查詢 {targetName} (快取)", () => query(BluetoothCacheMode.Cached), token, timeoutSeconds: 2.0);
                var status = getStatus(cached);
                if (status == GattCommunicationStatus.Success && getCount(cached) > 0)
                {
                    return cached;
                }

                disposeUnused(cached);
                Logger.Log($"[GATT] 快取未命中 {targetName} ({status})，嘗試非快取空中查詢...");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log($"[GATT] 快取查詢 {targetName} 逾時或失敗 ({ex.Message})，改走非快取空中查詢...");
            }

            return await GattStepAsync($"查詢 {targetName} (空中)", () => query(BluetoothCacheMode.Uncached), token, timeoutSeconds: 6.0);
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
            bool shouldEvictDevice = false;
            TypedEventHandler<GattSession, GattSessionStatusChangedEventArgs>? handshakeSessionLogger = null;
            var handshakeStopwatch = Stopwatch.StartNew();
            string deviceId = "";
            string deviceName = "";

            try
            {
                await _setupGate.WaitAsync();
                entered = true;

                if (_disposed || IsAmsConnected) return SetupOutcome.Connected;
                if (!IsTrackedInstance(bleDev)) return SetupOutcome.Failed;

                lock (_stateLock)
                {
                    if (_radioResetOrUnpairInProgress) return SetupOutcome.Failed;
                }

                try
                {
                    deviceId = bleDev.DeviceId;
                    deviceName = bleDev.Name ?? "";
                }
                catch (ObjectDisposedException)
                {
                    return SetupOutcome.Failed;
                }

                if (!await IsDevicePairedLiveAsync(bleDev))
                {
                    Logger.Log($"[GATT] 略過未配對裝置 '{deviceName}'");
                    return SetupOutcome.Failed;
                }

                if (respectBackoff && IsInBackoff(deviceId))
                {
                    return SetupOutcome.Failed;
                }

                BluetoothConnectionStatus currentStatus;
                try
                {
                    currentStatus = bleDev.ConnectionStatus;
                }
                catch (ObjectDisposedException)
                {
                    return SetupOutcome.Failed;
                }

                if (!allowWake && currentStatus != BluetoothConnectionStatus.Connected)
                {
                    return SetupOutcome.Failed;
                }

                handshakeStopwatch.Restart();
                bool hasCachedAms = IsKnownAmsDevice(deviceId);

                CancellationToken token;
                using var opLinked = LinkWithOperationToken(expectedToken);
                lock (_stateLock)
                {
                    _lastConnectAttempt[deviceId] = DateTime.UtcNow;
                    if (_activeBleDevice != null && !ReferenceEquals(_activeBleDevice, bleDev))
                    {
                        ResetActiveAmsConnection(clearMetadata: false);
                    }
                    _activeBleDevice = bleDev;
                    _pendingTruncatedAttrs.Clear();
                    token = expectedToken ?? _connectionLifetime.Token;
                }

                using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(token, opLinked.Token);
                var handshakeToken = combinedCts.Token;
                handshakeToken.ThrowIfCancellationRequested();

                bool initialConnected = currentStatus == BluetoothConnectionStatus.Connected;
                Logger.Log($"[GATT] 準備連線 '{deviceName}' (Conn={currentStatus}, Addr={bleDev.BluetoothAddress:X12}, Type={bleDev.BluetoothAddressType}, HasCachedAms={hasCachedAms})");

                try
                {
                    localSession = await GattSession.FromDeviceIdAsync(bleDev.BluetoothDeviceId);
                    if (localSession != null)
                    {
                        var sessionTimer = Stopwatch.StartNew();
                        handshakeSessionLogger = (s, e) =>
                            Logger.Log($"[GATT] 握手中 GattSession 狀態變更: {e.Status}, Error={e.Error} (+{sessionTimer.ElapsedMilliseconds}ms)");
                        localSession.SessionStatusChanged += handshakeSessionLogger;
                        if (!initialConnected && allowWake)
                        {
                            localSession.MaintainConnection = true;
                        }
                        Logger.Log($"[GATT] GattSession 就緒 (Status={localSession.SessionStatus}, MaxPdu={localSession.MaxPduSize}, CanMaintain={localSession.CanMaintainConnection})");

                        // 若連結剛建立且 MTU 仍在預設 23，稍候 iOS 完成加密與 MTU 交換，避免與系統 BthLEEnum 初始列舉相撞
                        if (localSession.MaxPduSize <= 23)
                        {
                            await WaitForMtuNegotiationAsync(localSession, handshakeToken);
                        }

                        if (localSession.MaxPduSize > 23)
                        {
                            lock (_stateLock)
                            {
                                _gattQueuePoisoned = false;
                            }
                            localSession.MaintainConnection = true;
                        }
                    }
                }
                catch (OperationCanceledException) when (handshakeToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Log($"[GATT] 啟用 GattSession 略過: {ex.Message}");
                }

                bool isPoisoned;
                lock (_stateLock)
                {
                    isPoisoned = _gattQueuePoisoned;
                }

                if (isPoisoned && (localSession == null || localSession.MaxPduSize <= 23) && !hasCachedAms)
                {
                    Logger.Log("[GATT] 先前 Uncached 查詢已在 MaxPdu=23 逾時卡死，略過重複送出空中查詢以免加深 bthserv 阻塞 (等待 MTU>23 或藍牙軟重置)");
                    shouldEvictDevice = true;
                    RecordFailureBackoff(deviceId);
                    return SetupOutcome.StuckAtBaseMtu;
                }

                bool sawUnreachable = false;
                bool sawTimeout = false;
                // 若系統從未快取過此裝置的 AMS 服務，第 1 次就不要呼叫 Cached（否則 BthLEEnum 未列舉完成時 Cached 會直接卡死）
                int maxAttempts = (forceUncachedOnRetry && hasCachedAms) ? 2 : 1;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    handshakeToken.ThrowIfCancellationRequested();

                    if (attempt > 1 && SafeGetConnectionStatus(bleDev) != BluetoothConnectionStatus.Connected)
                    {
                        Logger.Log($"[GATT] '{deviceName}' 已處於 {SafeGetConnectionStatus(bleDev)}，中止後續重試");
                        break;
                    }

                    bool useCachedFirst = (attempt == 1 && hasCachedAms);

                    GattDeviceService? service = null;
                    GattCharacteristic? update = null;

                    try
                    {
                        Logger.Log($"[GATT] 讀取 '{deviceName}' AMS 服務 (嘗試 {attempt}/{maxAttempts}, mode={(useCachedFirst ? "Cached->Uncached" : "Uncached")})...");

                        var services = await QueryGattAsync(
                            "AMS 服務",
                            mode => bleDev.GetGattServicesForUuidAsync(AmsServiceUuid, mode),
                            r => r.Status,
                            r => r.Services.Count,
                            r => { foreach (var s in r.Services) s.Dispose(); },
                            useCachedFirst,
                            handshakeToken);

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
                            handshakeToken);

                        Logger.Log($"[GATT] AMS 特徵碼結果: {chars.Status}, 數量: {chars.Characteristics.Count}");
                        if (chars.Status == GattCommunicationStatus.Unreachable) sawUnreachable = true;

                        RequireSuccess(chars.Status, "查詢 AMS 特徵碼");
                        var remote = chars.Characteristics.FirstOrDefault(c => c.Uuid == RemoteCommandCharUuid);
                        update = chars.Characteristics.FirstOrDefault(c => c.Uuid == EntityUpdateCharUuid);
                        var entityAttr = chars.Characteristics.FirstOrDefault(c => c.Uuid == EntityAttributeCharUuid);
                        if (remote == null || update == null)
                            throw new InvalidOperationException("未找齊 AMS 特徵碼");

                        RequireSuccess(await GattStepAsync("RemoteCommand 通知訂閱", () =>
                            remote.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.Notify), handshakeToken), "RemoteCommand 通知訂閱");

                        update.ValueChanged += EntityUpdateChar_ValueChanged;

                        RequireSuccess(await GattStepAsync("EntityUpdate 通知訂閱", () =>
                            update.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.Notify), handshakeToken), "EntityUpdate 通知訂閱");

                        RequireSuccess(await GattStepAsync("Track 屬性訂閱", () =>
                            update.WriteValueAsync(new byte[] { 2, 0, 1, 2, 3 }.AsBuffer(),
                                GattWriteOption.WriteWithResponse), handshakeToken), "Track 屬性訂閱");

                        RequireSuccess(await GattStepAsync("Player 屬性訂閱", () =>
                            update.WriteValueAsync(new byte[] { 0, 1, 2 }.AsBuffer(),
                                GattWriteOption.WriteWithResponse), handshakeToken), "Player 屬性訂閱");

                        List<(byte EntityId, byte AttrId)> pendingTruncated;
                        CancellationToken activeLifetimeToken;
                        lock (_stateLock)
                        {
                            handshakeToken.ThrowIfCancellationRequested();
                            if (!ReferenceEquals(bleDev, _activeBleDevice))
                                throw new OperationCanceledException("連線已失效");

                            _knownAmsDeviceIds.Add(deviceId);
                            _gattQueuePoisoned = false;
                            _autoRadioResetUsed = false;
                            _radioResetCompletedSinceLastSuccess = false;
                            _postResetStuckAtBaseMtuCount = 0;
                            _activeStickyWarning = null;
                            if (!string.IsNullOrWhiteSpace(deviceName) && !IsGenericOrEmptyPhoneName(deviceName))
                            {
                                _lastKnownTargetPhoneName = deviceName;
                            }

                            _amsService = service;
                            _remoteCommandChar = remote;
                            _entityUpdateChar = update;
                            _entityAttributeChar = entityAttr;
                            _gattSession = localSession;
                            if (_gattSession != null)
                            {
                                _gattSession.MaintainConnection = true;
                                _gattSession.SessionStatusChanged += GattSession_SessionStatusChanged;
                            }
                            pendingTruncated = _pendingTruncatedAttrs.ToList();
                            _pendingTruncatedAttrs.Clear();
                            activeLifetimeToken = _connectionLifetime.Token;
                            service = null;
                            update = null;
                            transferSessionOwnership = true;
                        }

                        ClearBackoff(deviceId);
                        Logger.Log($"[GATT] AMS 握手完全成功！(MaxPdu={localSession?.MaxPduSize}, EntityAttr={entityAttr != null})");
                        OnStatusMessage?.Invoke(this, $"AMS 已連線: {deviceName}");
                        OnAmsConnectionChanged?.Invoke(this, true);
                        _ = SetupBatteryServiceAsync(bleDev, activeLifetimeToken);
                        _ = HydrateInitialAmsAttributesAsync(activeLifetimeToken);
                        if (pendingTruncated.Count > 0 && entityAttr != null)
                        {
                            _ = FlushPendingTruncatedAttributesAsync(pendingTruncated, activeLifetimeToken);
                        }
                        return SetupOutcome.Connected;
                    }
                    catch (OperationCanceledException) when (handshakeToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (TimeoutException ex)
                    {
                        sawTimeout = true;
                        if (localSession == null || localSession.MaxPduSize <= 23)
                        {
                            lock (_stateLock)
                            {
                                _gattQueuePoisoned = true;
                            }
                        }
                        Logger.Log($"[SetupAmsGatt] 嘗試 {attempt}/{maxAttempts} 逾時 (MaxPdu={localSession?.MaxPduSize}): {ex.Message}");
                        break;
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
                        await Task.Delay(400, handshakeToken);
                    }
                }

                shouldEvictDevice = true;
                RecordFailureBackoff(deviceId);

                if (initialConnected && sawTimeout && (localSession == null || localSession.MaxPduSize <= 23))
                {
                    return SetupOutcome.StuckAtBaseMtu;
                }

                return (initialConnected && (sawUnreachable || sawTimeout))
                    ? SetupOutcome.UnreachableWhileConnected
                    : SetupOutcome.Failed;
            }
            catch (ObjectDisposedException)
            {
                return SetupOutcome.Failed;
            }
            catch (OperationCanceledException)
            {
                bool resetInProgress;
                lock (_stateLock)
                {
                    resetInProgress = _disposed || _radioResetOrUnpairInProgress;
                }
                if (resetInProgress)
                {
                    Logger.Log("[GATT] 藍牙重置或已處置，中止舊握手");
                    return SetupOutcome.Failed;
                }

                long elapsedMs = handshakeStopwatch.ElapsedMilliseconds;
                bool allowImmediateRetry = false;
                if (!string.IsNullOrEmpty(deviceId))
                {
                    if (elapsedMs < 2500)
                    {
                        lock (_stateLock)
                        {
                            int shortCount = _shortAbortCounts.TryGetValue(deviceId, out var prev) ? prev + 1 : 1;
                            if (shortCount <= 1)
                            {
                                _shortAbortCounts[deviceId] = shortCount;
                                _lastConnectAttempt.Remove(deviceId);
                                allowImmediateRetry = true;
                            }
                            else
                            {
                                _shortAbortCounts.Remove(deviceId);
                            }
                        }
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            _shortAbortCounts.Remove(deviceId);
                        }
                    }
                }

                if (allowImmediateRetry)
                {
                    // 若剛開始握手不到 2.5 秒就遇到舊連線尾端斷線，保留一次機會接住隨後的全新 Connected 事件完整視窗
                    Logger.Log($"[GATT] 握手初期即遇連線切換 ({elapsedMs}ms)，保留監聽等待下一次完整連線視窗");
                    return SetupOutcome.Failed;
                }

                Logger.Log($"[GATT] 連線已變更，取消舊握手 ({elapsedMs}ms, MaxPdu={localSession?.MaxPduSize})");
                shouldEvictDevice = !string.IsNullOrEmpty(deviceId);
                if (!string.IsNullOrEmpty(deviceId))
                {
                    RecordFailureBackoff(deviceId);
                }
                return (localSession != null && localSession.MaxPduSize <= 23)
                    ? SetupOutcome.StuckAtBaseMtu
                    : SetupOutcome.Failed;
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

                    if (shouldEvictDevice && !string.IsNullOrEmpty(deviceId))
                    {
                        EvictTrackedDevice(deviceId, bleDev);
                    }
                }

                if (entered) _setupGate.Release();
            }
        }

        private void EntityUpdateChar_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                DateTime sampleUtc = DateTime.UtcNow;
                byte[] data = args.CharacteristicValue.ToArray();
                if (data.Length < 3) return;

                byte entityId = data[0];
                byte attrId = data[1];
                byte flags = data[2];
                bool isTruncated = (flags & 0x01) != 0;
                string val = data.Length > 3 ? Encoding.UTF8.GetString(data, 3, data.Length - 3) : "";

                Logger.Log($"[AMS Track Data] Entity={entityId}, Attr={attrId}, Flags=0x{flags:X2}, Value='{val}'");

                ApplyAmsAttributeUpdate(entityId, attrId, val, sampleUtc, "Notify");

                if (isTruncated)
                {
                    CancellationToken? readToken = null;
                    lock (_stateLock)
                    {
                        if (_disposed) return;
                        if (_entityAttributeChar != null && !_connectionLifetime.IsCancellationRequested)
                        {
                            readToken = _connectionLifetime.Token;
                        }
                        else if (_remoteCommandChar == null)
                        {
                            _pendingTruncatedAttrs.Add((entityId, attrId));
                        }
                    }

                    if (readToken.HasValue)
                    {
                        _ = FetchTruncatedEntityAttributeAsync(entityId, attrId, readToken.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS ValueChanged] 解析錯誤: {ex.Message}");
            }
        }

        private bool ApplyAmsAttributeUpdate(byte entityId, byte attrId, string val, DateTime sampleUtc, string source)
        {
            bool shouldNotify = false;
            bool parsedValid = false;
            bool scheduleStateFollowUp = false;
            bool scheduleVolumeFollowUp = false;
            double? freshElapsed = null;
            DateTime? freshElapsedTs = null;
            bool logPlaying = false;
            double logRate = 0;
            double? logVolume = null;

            lock (_stateLock)
            {
                if (entityId == 2) // Track
                {
                    switch (attrId)
                    {
                        case 0:
                            _artist = val;
                            parsedValid = true;
                            shouldNotify = true;
                            break;
                        case 1:
                            _album = val;
                            parsedValid = true;
                            shouldNotify = true;
                            break;
                        case 2:
                            _title = val;
                            parsedValid = true;
                            shouldNotify = true;
                            break;
                        case 3:
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
                            {
                                _duration = Math.Max(0, duration);
                                parsedValid = true;
                                shouldNotify = true;
                            }
                            break;
                    }
                }
                else if (entityId == 0 && attrId == 1) // PlaybackInfo
                {
                    if (!string.IsNullOrEmpty(val))
                    {
                        var parts = val.Split(',');
                        if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int st))
                        {
                            bool prevPlaying = _isPlaying;
                            _isPlaying = (st == 1);
                            if (prevPlaying != _isPlaying)
                            {
                                _playbackStateSeq++;
                            }

                            if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double rate))
                            {
                                _playbackRate = rate;
                            }
                            else
                            {
                                _playbackRate = _isPlaying ? 1.0 : 0.0;
                            }

                            if (parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double elapsedTime))
                            {
                                freshElapsed = Math.Max(0, elapsedTime);
                                freshElapsedTs = sampleUtc;
                            }

                            parsedValid = true;
                            _hasPlaybackInfoSinceConnect = true;
                            shouldNotify = true;
                            logPlaying = _isPlaying;
                            logRate = _playbackRate;

                            if (string.Equals(source, "Notify", StringComparison.Ordinal) &&
                                (prevPlaying != _isPlaying || (_isPlaying && _playbackRate <= 0)))
                            {
                                scheduleStateFollowUp = true;
                            }
                        }
                    }
                }
                else if (entityId == 0 && attrId == 2) // Volume (0.0～1.0)
                {
                    if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume))
                    {
                        _volume = Math.Clamp(volume, 0, 1);
                        logVolume = _volume;
                        parsedValid = true;
                        shouldNotify = true;
                        if (string.Equals(source, "Notify", StringComparison.Ordinal))
                        {
                            scheduleVolumeFollowUp = true;
                        }
                    }
                }
            }

            if (entityId == 0 && attrId == 1 && parsedValid)
            {
                Logger.Log($"[AMS PlaybackState] ({source}) 播放狀態更新為: {(logPlaying ? "Playing" : "Paused")}, Rate={logRate}, Elapsed={freshElapsed?.ToString("F3", CultureInfo.InvariantCulture) ?? "null"}");
            }
            else if (entityId == 0 && attrId == 2 && parsedValid)
            {
                Logger.Log($"[AMS Volume] ({source}) 手機音量更新為: {logVolume:P0}");
            }

            if (shouldNotify)
            {
                TriggerMediaUpdated(freshElapsed, freshElapsedTs);
            }

            if (scheduleStateFollowUp)
            {
                ScheduleDelayedPlaybackRefresh(600, "StateTransition");
            }
            else if (scheduleVolumeFollowUp)
            {
                ScheduleDelayedPlaybackRefresh(350, "VolumeChange");
            }

            return parsedValid;
        }

        private void TriggerMediaUpdated(double? freshElapsedTime = null, DateTime? freshElapsedTimestampUtc = null)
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
                    ElapsedTime = freshElapsedTime,
                    ElapsedTimeTimestampUtc = freshElapsedTime.HasValue ? freshElapsedTimestampUtc : null,
                    PlaybackRate = _playbackRate,
                    Sequence = ++_mediaEventSeq
                };
            }
            OnMediaUpdated?.Invoke(this, snapshot);
        }

        private void ScheduleDelayedPlaybackRefresh(int delayMs, string reason)
        {
            CancellationTokenSource localCts;
            CancellationToken token;
            lock (_stateLock)
            {
                if (_disposed || _remoteCommandChar == null || _connectionLifetime.IsCancellationRequested)
                {
                    return;
                }
                _delayedRefreshCts?.Cancel();
                localCts = CancellationTokenSource.CreateLinkedTokenSource(_connectionLifetime.Token);
                _delayedRefreshCts = localCts;
                token = localCts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token);
                    if (_disposed || token.IsCancellationRequested) return;
                    await RefreshPlaybackInfoAsync(reason);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Log($"[AMS PlaybackRefresh] 延遲更新 ({reason}) 異常: {ex.Message}");
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_delayedRefreshCts, localCts))
                        {
                            _delayedRefreshCts = null;
                        }
                    }
                    localCts.Dispose();
                }
            });
        }

        private async Task FlushPendingTruncatedAttributesAsync(List<(byte EntityId, byte AttrId)> items, CancellationToken token)
        {
            foreach (var (entityId, attrId) in items)
            {
                if (_disposed || token.IsCancellationRequested) return;
                await FetchTruncatedEntityAttributeAsync(entityId, attrId, token);
            }
        }

        private async Task HydrateInitialAmsAttributesAsync(CancellationToken token)
        {
            try
            {
                if (_disposed || token.IsCancellationRequested) return;
                await Task.Delay(220, token);
                if (_disposed || token.IsCancellationRequested) return;

                bool entered = false;
                try
                {
                    await _gattIoGate.WaitAsync(token);
                    entered = true;

                    GattCharacteristic? entityAttrChar;
                    CancellationToken activeToken;
                    List<(byte EntityId, byte AttrId)> needed = new();
                    lock (_stateLock)
                    {
                        entityAttrChar = _entityAttributeChar;
                        activeToken = _connectionLifetime.Token;
                        if (_disposed ||
                            token.IsCancellationRequested ||
                            activeToken.IsCancellationRequested ||
                            entityAttrChar == null ||
                            _remoteCommandChar == null ||
                            _entityUpdateChar == null)
                        {
                            return;
                        }

                        if (string.IsNullOrWhiteSpace(_artist)) needed.Add((2, 0));
                        if (string.IsNullOrEmpty(_album)) needed.Add((2, 1));
                        if (!_duration.HasValue) needed.Add((2, 3));
                        if (string.IsNullOrWhiteSpace(_title)) needed.Add((2, 2));
                        if (!_volume.HasValue) needed.Add((0, 2));
                        if (!_hasPlaybackInfoSinceConnect) needed.Add((0, 1));
                    }

                    if (needed.Count == 0) return;

                    Logger.Log($"[AMS Hydrate] 補齊初次連線缺少的屬性 ({needed.Count} 項)...");
                    var hydratedResults = new List<(byte EntityId, byte AttrId, string Value, DateTime SampleUtc)>();

                    foreach (var (entityId, attrId) in needed)
                    {
                        if (_disposed || token.IsCancellationRequested || activeToken.IsCancellationRequested)
                        {
                            return;
                        }

                        try
                        {
                            var writeRes = await GattStepAsync(
                                $"補齊寫入 EntityAttribute (Entity={entityId}, Attr={attrId})",
                                () => entityAttrChar.WriteValueAsync(
                                    new byte[] { entityId, attrId }.AsBuffer(),
                                    GattWriteOption.WriteWithResponse),
                                activeToken,
                                timeoutSeconds: 4.0);

                            if (writeRes != GattCommunicationStatus.Success)
                            {
                                Logger.Log($"[AMS Hydrate] 寫入 ({entityId},{attrId}) 失敗: {writeRes}");
                                continue;
                            }

                            var readRes = await GattStepAsync(
                                $"補齊讀取 EntityAttribute (Entity={entityId}, Attr={attrId})",
                                () => entityAttrChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                                activeToken,
                                timeoutSeconds: 4.0);
                            DateTime sampleUtc = DateTime.UtcNow;

                            if (readRes.Status == GattCommunicationStatus.Success && readRes.Value != null)
                            {
                                string val = Encoding.UTF8.GetString(readRes.Value.ToArray());
                                Logger.Log($"[AMS Hydrate] 取得 ({entityId},{attrId})='{val}'");
                                hydratedResults.Add((entityId, attrId, val, sampleUtc));
                            }
                            else
                            {
                                Logger.Log($"[AMS Hydrate] 讀取 ({entityId},{attrId}) 失敗: {readRes.Status}");
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested || activeToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (ObjectDisposedException) when (token.IsCancellationRequested || activeToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"[AMS Hydrate] 讀取 ({entityId},{attrId}) 略過: {ex.Message}");
                        }
                    }

                    if (hydratedResults.Count == 0 || _disposed || token.IsCancellationRequested || activeToken.IsCancellationRequested)
                    {
                        return;
                    }

                    bool anyApplied = false;
                    double? freshElapsed = null;
                    DateTime? freshElapsedTs = null;

                    lock (_stateLock)
                    {
                        if (_disposed || token.IsCancellationRequested || activeToken.IsCancellationRequested ||
                            _remoteCommandChar == null || _entityUpdateChar == null)
                        {
                            return;
                        }

                        foreach (var (entityId, attrId, val, sampleUtc) in hydratedResults)
                        {
                            if (entityId == 2)
                            {
                                switch (attrId)
                                {
                                    case 0:
                                        _artist = val;
                                        anyApplied = true;
                                        break;
                                    case 1:
                                        _album = val;
                                        anyApplied = true;
                                        break;
                                    case 2:
                                        _title = val;
                                        anyApplied = true;
                                        break;
                                    case 3:
                                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
                                        {
                                            _duration = Math.Max(0, duration);
                                            anyApplied = true;
                                        }
                                        break;
                                }
                            }
                            else if (entityId == 0 && attrId == 2)
                            {
                                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume))
                                {
                                    _volume = Math.Clamp(volume, 0, 1);
                                    anyApplied = true;
                                }
                            }
                            else if (entityId == 0 && attrId == 1)
                            {
                                if (!string.IsNullOrEmpty(val))
                                {
                                    var parts = val.Split(',');
                                    if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int st))
                                    {
                                        bool prevPlaying = _isPlaying;
                                        _isPlaying = (st == 1);
                                        if (prevPlaying != _isPlaying)
                                        {
                                            _playbackStateSeq++;
                                        }
                                        _hasPlaybackInfoSinceConnect = true;

                                        if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double rate))
                                        {
                                            _playbackRate = rate;
                                        }
                                        else
                                        {
                                            _playbackRate = _isPlaying ? 1.0 : 0.0;
                                        }

                                        if (parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double elapsedTime))
                                        {
                                            freshElapsed = Math.Max(0, elapsedTime);
                                            freshElapsedTs = sampleUtc;
                                        }

                                        anyApplied = true;
                                    }
                                }
                            }
                        }
                    }

                    if (anyApplied)
                    {
                        TriggerMediaUpdated(freshElapsed, freshElapsedTs);
                    }
                }
                finally
                {
                    if (entered) _gattIoGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS Hydrate] 初次屬性補齊異常: {ex.Message}");
            }
        }

        private async Task FetchTruncatedEntityAttributeAsync(byte entityId, byte attrId, CancellationToken token)
        {
            if (_disposed || token.IsCancellationRequested) return;

            bool entered = false;
            try
            {
                await _gattIoGate.WaitAsync(token);
                entered = true;

                GattCharacteristic? entityAttrChar;
                CancellationToken activeToken;
                lock (_stateLock)
                {
                    entityAttrChar = _entityAttributeChar;
                    activeToken = _connectionLifetime.Token;
                }

                if (_disposed || entityAttrChar == null || token.IsCancellationRequested || activeToken.IsCancellationRequested)
                {
                    return;
                }

                var writeRes = await GattStepAsync(
                    $"寫入 EntityAttribute (Entity={entityId}, Attr={attrId})",
                    () => entityAttrChar.WriteValueAsync(new byte[] { entityId, attrId }.AsBuffer(), GattWriteOption.WriteWithResponse),
                    activeToken,
                    timeoutSeconds: 4.0);

                if (writeRes != GattCommunicationStatus.Success)
                {
                    Logger.Log($"[AMS EntityAttr] 寫入完整讀取請求失敗 ({writeRes})");
                    return;
                }

                var readRes = await GattStepAsync(
                    $"讀取完整 EntityAttribute (Entity={entityId}, Attr={attrId})",
                    () => entityAttrChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                    activeToken,
                    timeoutSeconds: 4.0);
                DateTime sampleUtc = DateTime.UtcNow;

                if (readRes.Status == GattCommunicationStatus.Success && readRes.Value != null)
                {
                    string fullVal = Encoding.UTF8.GetString(readRes.Value.ToArray());
                    Logger.Log($"[AMS EntityAttr] 補讀完整屬性 Entity={entityId}, Attr={attrId}, Value='{fullVal}'");
                    ApplyAmsAttributeUpdate(entityId, attrId, fullVal, sampleUtc, "EntityAttr");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS EntityAttr] 補讀截斷屬性失敗: {ex.Message}");
            }
            finally
            {
                if (entered) _gattIoGate.Release();
            }
        }

        public async Task<bool> RefreshPlaybackInfoAsync(string reason = "Manual")
        {
            if (_disposed || !IsAmsConnected) return false;

            if (Interlocked.CompareExchange(ref _playbackRefreshQueued, 1, 0) != 0)
            {
                return true;
            }

            CancellationToken lifetimeToken;
            lock (_stateLock)
            {
                if (_disposed || _remoteCommandChar == null || _entityUpdateChar == null)
                {
                    Volatile.Write(ref _playbackRefreshQueued, 0);
                    return false;
                }
                lifetimeToken = _connectionLifetime.Token;
            }

            bool entered = false;
            try
            {
                await _gattIoGate.WaitAsync(lifetimeToken);
                entered = true;
                Volatile.Write(ref _playbackRefreshQueued, 0);

                GattCharacteristic? entityAttrChar;
                GattCharacteristic? entityUpdateChar;
                CancellationToken activeToken;
                lock (_stateLock)
                {
                    entityAttrChar = _entityAttributeChar;
                    entityUpdateChar = _entityUpdateChar;
                    activeToken = _connectionLifetime.Token;
                }

                if (_disposed || entityUpdateChar == null || activeToken.IsCancellationRequested)
                {
                    return false;
                }

                if (entityAttrChar != null)
                {
                    try
                    {
                        var writeRes = await GattStepAsync(
                            $"主動查詢 PlaybackInfo ({reason})",
                            () => entityAttrChar.WriteValueAsync(new byte[] { 0, 1 }.AsBuffer(), GattWriteOption.WriteWithResponse),
                            activeToken,
                            timeoutSeconds: 4.0);

                        if (writeRes == GattCommunicationStatus.Success)
                        {
                            var readRes = await GattStepAsync(
                                $"讀取 PlaybackInfo ({reason})",
                                () => entityAttrChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                                activeToken,
                                timeoutSeconds: 4.0);
                            DateTime sampleUtc = DateTime.UtcNow;

                            if (readRes.Status == GattCommunicationStatus.Success && readRes.Value != null)
                            {
                                string val = Encoding.UTF8.GetString(readRes.Value.ToArray());
                                Logger.Log($"[AMS PlaybackRefresh] ({reason}) EntityAttribute 回傳: '{val}'");
                                if (ApplyAmsAttributeUpdate(0, 1, val, sampleUtc, "EntityAttr"))
                                {
                                    return true;
                                }
                            }
                            else if (readRes.Status == GattCommunicationStatus.Unreachable ||
                                     readRes.Status == GattCommunicationStatus.AccessDenied)
                            {
                                HandleDeadConnection($"讀取 PlaybackInfo 失敗 ({readRes.Status})");
                                return false;
                            }
                        }
                        else if (writeRes == GattCommunicationStatus.Unreachable ||
                                 writeRes == GattCommunicationStatus.AccessDenied)
                        {
                            HandleDeadConnection($"查詢 PlaybackInfo 失敗 ({writeRes})");
                            return false;
                        }
                    }
                    catch (OperationCanceledException) when (activeToken.IsCancellationRequested)
                    {
                        return false;
                    }
                    catch (ObjectDisposedException) when (activeToken.IsCancellationRequested)
                    {
                        return false;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[AMS PlaybackRefresh] EntityAttribute 路徑失敗 ({reason}): {ex.Message}，改用 EntityUpdate 訂閱重刷");
                    }
                }

                if (activeToken.IsCancellationRequested) return false;

                // 備援：以 {0, 1, 2} 重新觸發 Player 推送（必須同時帶上 Attr=2 以保留音量訂閱）
                var fallbackRes = await GattStepAsync(
                    $"備援重訂 Player 屬性 ({reason})",
                    () => entityUpdateChar.WriteValueAsync(new byte[] { 0, 1, 2 }.AsBuffer(), GattWriteOption.WriteWithResponse),
                    activeToken,
                    timeoutSeconds: 4.0);

                if (fallbackRes == GattCommunicationStatus.Success)
                {
                    return true;
                }

                if (fallbackRes == GattCommunicationStatus.Unreachable ||
                    fallbackRes == GattCommunicationStatus.AccessDenied)
                {
                    HandleDeadConnection($"重訂 Player 屬性失敗 ({fallbackRes})");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS PlaybackRefresh] 主動更新異常 ({reason}): {ex.Message}");
            }
            finally
            {
                if (!entered) Volatile.Write(ref _playbackRefreshQueued, 0);
                if (entered) _gattIoGate.Release();
            }

            return false;
        }

        public async Task<bool> NextTrackAsync()
        {
            bool ok = await SendCommandAsync(3);
            if (ok) ScheduleDelayedPlaybackRefresh(550, "CommandFollowUp");
            return ok;
        }

        public async Task<bool> PreviousTrackAsync()
        {
            bool ok = await SendCommandAsync(4);
            if (ok) ScheduleDelayedPlaybackRefresh(550, "CommandFollowUp");
            return ok;
        }

        public async Task<bool> VolumeUpAsync()
        {
            bool ok = await SendCommandAsync(5);
            if (ok) ScheduleDelayedPlaybackRefresh(350, "VolumeCommand");
            return ok;
        }

        public async Task<bool> VolumeDownAsync()
        {
            bool ok = await SendCommandAsync(6);
            if (ok) ScheduleDelayedPlaybackRefresh(350, "VolumeCommand");
            return ok;
        }

        // 先送冪等明確指令 (Pause=1 / Play=0)，若 iOS 未變更狀態再查實況並視需要補送 Toggle (2)
        public async Task<bool> TogglePlayPauseAsync()
        {
            bool wasPlaying;
            long seqBefore;
            CancellationToken token;
            lock (_stateLock)
            {
                if (_remoteCommandChar == null) return false;
                wasPlaying = _isPlaying;
                seqBefore = _playbackStateSeq;
                token = _connectionLifetime.Token;
            }

            byte explicitCmd = wasPlaying ? (byte)1 : (byte)0;
            Logger.Log($"[AMS Toggle] 發送明確狀態命令: {explicitCmd} ({(explicitCmd == 1 ? "Pause" : "Play")})...");
            bool ok = await SendCommandAsync(explicitCmd);
            if (!ok) return false;

            try
            {
                await Task.Delay(250, token);
            }
            catch (OperationCanceledException)
            {
                return true;
            }

            long seqAfterDelay;
            lock (_stateLock)
            {
                seqAfterDelay = _playbackStateSeq;
            }

            if (seqAfterDelay == seqBefore)
            {
                await RefreshPlaybackInfoAsync("ToggleVerify");
                bool stillSameState;
                lock (_stateLock)
                {
                    stillSameState = (_playbackStateSeq == seqBefore) && (_isPlaying == wasPlaying);
                }

                if (stillSameState && !token.IsCancellationRequested)
                {
                    Logger.Log("[AMS Toggle] 明確命令未觸發狀態變更，改送 TogglePlayPause (2)...");
                    ok = await SendCommandAsync(2);
                }
            }

            ScheduleDelayedPlaybackRefresh(550, "ToggleFollowUp");
            return ok;
        }

        private async Task<bool> SendCommandAsync(byte cmdId)
        {
            CancellationToken lifetimeToken;
            lock (_stateLock)
            {
                if (_disposed || _remoteCommandChar == null) return false;
                lifetimeToken = _connectionLifetime.Token;
            }

            bool entered = false;
            try
            {
                await _gattIoGate.WaitAsync(lifetimeToken);
                entered = true;

                GattCharacteristic? remoteChar;
                CancellationToken activeToken;
                lock (_stateLock)
                {
                    remoteChar = _remoteCommandChar;
                    activeToken = _connectionLifetime.Token;
                }

                if (_disposed || remoteChar == null || activeToken.IsCancellationRequested)
                {
                    return false;
                }

                byte[] payload = new byte[] { cmdId };
                var writeOption = remoteChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                    ? GattWriteOption.WriteWithoutResponse
                    : GattWriteOption.WriteWithResponse;

                var res = await GattStepAsync(
                    $"寫入 RemoteCommand ({cmdId})",
                    () => remoteChar.WriteValueAsync(payload.AsBuffer(), writeOption),
                    activeToken,
                    timeoutSeconds: 4.0);
                Logger.Log($"[AMS SendCommand] 指令 {cmdId} 發送 ({writeOption}) 結果: {res}");
                if (res == GattCommunicationStatus.Success)
                {
                    return true;
                }

                if (!activeToken.IsCancellationRequested &&
                    (res == GattCommunicationStatus.Unreachable || res == GattCommunicationStatus.AccessDenied))
                {
                    HandleDeadConnection($"寫入指令失敗 ({res})");
                }
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (lifetimeToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[AMS SendCommand] 異常: {ex.Message}");
                if (!lifetimeToken.IsCancellationRequested)
                {
                    HandleDeadConnection($"寫入指令異常 ({ex.Message})");
                }
            }
            finally
            {
                if (entered) _gattIoGate.Release();
            }

            return false;
        }

        private void HandleDeadConnection(string reason)
        {
            Logger.Log($"[DeviceManager] 偵測到 AMS 連線失效 ({reason})，重設連線以利自動重連");
            string? deadDeviceId;
            bool wasConnected;
            lock (_stateLock)
            {
                wasConnected = _remoteCommandChar != null;
                deadDeviceId = _activeBleDevice?.DeviceId;
                ResetActiveAmsConnection(clearMetadata: false);
                if (deadDeviceId != null)
                {
                    _everAttemptedWake.Remove(deadDeviceId);
                }
            }
            if (deadDeviceId != null)
            {
                EvictTrackedDevice(deadDeviceId);
            }
            if (wasConnected)
            {
                OnAmsConnectionChanged?.Invoke(this, false);
            }
            OnStatusMessage?.Invoke(this, "AMS 連線失效，正在重新連線...");
        }

        private async Task EnsurePeripheralAdvertisingAsync()
        {
            if (_disposed) return;
            lock (_stateLock)
            {
                if (_radioResetOrUnpairInProgress) return;
            }

            await _peripheralGate.WaitAsync();
            try
            {
                if (_disposed) return;
                lock (_stateLock)
                {
                    if (_radioResetOrUnpairInProgress) return;
                }

                if (_peripheralProvider != null &&
                    _peripheralAdvertisingStarted &&
                    _peripheralProvider.AdvertisementStatus == GattServiceProviderAdvertisementStatus.Started)
                {
                    return;
                }

                StopPeripheralAdvertisingCore();

                var res = await GattServiceProvider.CreateAsync(CompanionPeripheralServiceUuid);
                if (res.Error != BluetoothError.Success || res.ServiceProvider == null)
                {
                    Logger.Log($"[Peripheral] 建立 GattServiceProvider 失敗: {res.Error}");
                    return;
                }

                var cp = new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
                    ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
                    UserDescription = "BT Media Controller Link"
                };

                var charRes = await res.ServiceProvider.Service.CreateCharacteristicAsync(CompanionHandshakeCharUuid, cp);
                if (charRes.Error != BluetoothError.Success || charRes.Characteristic == null)
                {
                    Logger.Log($"[Peripheral] 建立特徵碼失敗: {charRes.Error}");
                    return;
                }

                _peripheralChar = charRes.Characteristic;
                _peripheralChar.ReadRequested += PeripheralChar_ReadRequested;
                _peripheralChar.SubscribedClientsChanged += PeripheralChar_SubscribedClientsChanged;

                _peripheralProvider = res.ServiceProvider;
                _peripheralProvider.AdvertisementStatusChanged += PeripheralProvider_AdvertisementStatusChanged;
                _peripheralProvider.StartAdvertising(new GattServiceProviderAdvertisingParameters
                {
                    IsConnectable = true,
                    IsDiscoverable = true
                });

                _peripheralAdvertisingStarted = true;
                Logger.Log("[Peripheral] 已啟動可連線 BLE 周邊廣播 (IsConnectable=True, IsDiscoverable=True)");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Peripheral] 啟動 BLE 周邊廣播異常: {ex.Message}");
                StopPeripheralAdvertisingCore();
            }
            finally
            {
                _peripheralGate.Release();
            }
        }

        private async Task StopPeripheralAdvertisingAsync()
        {
            await _peripheralGate.WaitAsync();
            try
            {
                StopPeripheralAdvertisingCore();
            }
            finally
            {
                _peripheralGate.Release();
            }
        }

        private void StopPeripheralAdvertisingCore()
        {
            if (_peripheralChar != null)
            {
                _peripheralChar.ReadRequested -= PeripheralChar_ReadRequested;
                _peripheralChar.SubscribedClientsChanged -= PeripheralChar_SubscribedClientsChanged;
                _peripheralChar = null;
            }

            if (_peripheralProvider != null)
            {
                _peripheralProvider.AdvertisementStatusChanged -= PeripheralProvider_AdvertisementStatusChanged;
                if (_peripheralAdvertisingStarted)
                {
                    try
                    {
                        _peripheralProvider.StopAdvertising();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[Peripheral] 停止 BLE 廣播異常: {ex.Message}");
                    }
                }
                _peripheralProvider = null;
                _peripheralAdvertisingStarted = false;
            }
        }

        private void PeripheralProvider_AdvertisementStatusChanged(
            GattServiceProvider sender,
            GattServiceProviderAdvertisementStatusChangedEventArgs args)
        {
            Logger.Log($"[Peripheral] BLE 周邊廣播狀態變更: {args.Status}, Error={args.Error}");
        }

        private async void PeripheralChar_ReadRequested(
            GattLocalCharacteristic sender,
            GattReadRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var req = await args.GetRequestAsync();
                string deviceId = args.Session.DeviceId.Id;
                ushort maxPdu = args.Session.MaxPduSize;
                Logger.Log($"[Peripheral] 收到連入讀取請求: DeviceId={deviceId}, MaxPdu={maxPdu}");

                req?.RespondWithValue(Encoding.UTF8.GetBytes("BTMediaController").AsBuffer());
                _ = TryConnectFromPeripheralSessionAsync(deviceId);
            }
            catch (Exception ex)
            {
                Logger.Log($"[Peripheral] ReadRequested 異常: {ex.Message}");
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void PeripheralChar_SubscribedClientsChanged(GattLocalCharacteristic sender, object args)
        {
            try
            {
                foreach (var client in sender.SubscribedClients)
                {
                    string deviceId = client.Session.DeviceId.Id;
                    Logger.Log($"[Peripheral] 收到連入訂閱: DeviceId={deviceId}, MaxPdu={client.Session.MaxPduSize}");
                    _ = TryConnectFromPeripheralSessionAsync(deviceId);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Peripheral] SubscribedClientsChanged 異常: {ex.Message}");
            }
        }

        private async Task TryConnectFromPeripheralSessionAsync(string deviceId)
        {
            if (_disposed || IsAmsConnected || string.IsNullOrEmpty(deviceId)) return;
            lock (_stateLock)
            {
                if (_radioResetOrUnpairInProgress) return;
            }

            try
            {
                BluetoothLEDevice? dev = null;
                lock (_stateLock)
                {
                    _trackedDevices.TryGetValue(deviceId, out dev);
                }

                if (dev == null)
                {
                    var created = await BluetoothLEDevice.FromIdAsync(deviceId);
                    if (created == null) return;

                    if (!await IsDevicePairedLiveAsync(created))
                    {
                        created.Dispose();
                        return;
                    }

                    bool duplicate = false;
                    lock (_stateLock)
                    {
                        if (_radioResetOrUnpairInProgress)
                        {
                            created.Dispose();
                            return;
                        }
                        if (_trackedDevices.TryGetValue(deviceId, out var existing))
                        {
                            duplicate = true;
                            dev = existing;
                        }
                        else
                        {
                            _trackedDevices[deviceId] = created;
                            created.ConnectionStatusChanged += BleDev_ConnectionStatusChanged;
                            dev = created;
                        }
                    }

                    if (duplicate)
                    {
                        created.Dispose();
                    }
                }

                if (dev == null || _disposed || IsAmsConnected || !IsTrackedInstance(dev)) return;
                if (!await IsDevicePairedLiveAsync(dev)) return;

                try
                {
                    lock (_stateLock)
                    {
                        if (_radioResetOrUnpairInProgress) return;
                        if (dev.BluetoothAddress != 0 && _activePairingAddresses.Contains(dev.BluetoothAddress))
                        {
                            return;
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                Logger.Log($"[Peripheral] 由連入工作階段反向連接 AMS: '{dev.Name}' ({SafeGetConnectionStatus(dev)})");
                await SetupAmsGattAsync(dev, expectedToken: null, forceUncachedOnRetry: true,
                    allowWake: false, respectBackoff: false);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[Peripheral] 反向連接 AMS 異常: {ex.Message}");
            }
        }

        public async Task<bool> ResetBluetoothRadioAsync(string reason)
        {
            if (_disposed) return false;
            if (!await _radioResetGate.WaitAsync(0)) return false;

            try
            {
                return await ResetBluetoothRadioCoreAsync(reason);
            }
            finally
            {
                _radioResetGate.Release();
            }
        }

        // Caller must hold _radioResetGate.
        private async Task<bool> ResetBluetoothRadioCoreAsync(string reason)
        {
            bool radioOnSucceeded = false;
            try
            {
                Logger.Log($"[RadioReset] 啟動免管理員藍牙軟重置 (原因: {reason})...");
                OnStatusMessage?.Invoke(this, "⚡ 正在重置電腦藍牙以解除 GATT 卡死...");

                bool wasConnected;
                lock (_stateLock)
                {
                    _radioResetOrUnpairInProgress = true;
                    _activeStickyWarning = null;
                    wasConnected = _remoteCommandChar != null;
                    ResetActiveAmsConnection(clearMetadata: false);
                }
                CancelAndReplaceOperationCts();

                if (wasConnected)
                {
                    RaiseBatteryUpdated(null, false);
                    OnAmsConnectionChanged?.Invoke(this, false);
                }

                await StopPeripheralAdvertisingAsync();

                await _setupGate.WaitAsync();
                try
                {
                    EvictAllTrackedDevices();
                }
                finally
                {
                    _setupGate.Release();
                }

                var access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed)
                {
                    Logger.Log($"[RadioReset] Radio.RequestAccessAsync 被拒絕: {access}");
                    OnStatusMessage?.Invoke(this, $"⚠️ 無法存取藍牙開關 ({access})");
                    return false;
                }

                var adapter = await BluetoothAdapter.GetDefaultAsync();
                var radio = adapter != null ? await adapter.GetRadioAsync() : null;
                if (radio == null)
                {
                    Logger.Log("[RadioReset] 找不到預設藍牙 Radio");
                    OnStatusMessage?.Invoke(this, "⚠️ 找不到電腦藍牙介面卡");
                    return false;
                }

                var offRes = await radio.SetStateAsync(RadioState.Off);
                Logger.Log($"[RadioReset] Radio Off 結果: {offRes}");
                await Task.Delay(1800);

                var onRes = await radio.SetStateAsync(RadioState.On);
                Logger.Log($"[RadioReset] Radio On 結果: {onRes}");
                await Task.Delay(1500);

                lock (_stateLock)
                {
                    _gattQueuePoisoned = false;
                    _radioResetCompletedSinceLastSuccess = true;
                    _deviceFailCounts.Clear();
                    _shortAbortCounts.Clear();
                    _deviceBackoffUntil.Clear();
                    _lastConnectAttempt.Clear();
                }

                radioOnSucceeded = (onRes == RadioAccessStatus.Allowed);
            }
            catch (Exception ex)
            {
                Logger.Log($"[RadioReset] 藍牙軟重置異常: {ex.Message}");
                OnStatusMessage?.Invoke(this, $"⚠️ 藍牙重置失敗: {ex.Message}");
                return false;
            }
            finally
            {
                lock (_stateLock)
                {
                    _radioResetOrUnpairInProgress = false;
                }
            }

            if (!_disposed)
            {
                await EnsurePeripheralAdvertisingAsync();
                await ScanAndConnectPairedDevicesCoreAsync(force: false, waitForScanGate: false, GetOperationToken());

                if (!IsAmsConnected && !HasStickyWarning())
                {
                    OnStatusMessage?.Invoke(this, "📡 藍牙已重置且 BLE 廣播就緒，請確認 iPhone 藍牙已連線");
                }
            }

            return radioOnSucceeded;
        }

        public async Task<(Guid? ContainerId, string Name)> FindTargetPhoneContainerAsync()
        {
            string[] props = { "System.Devices.Aep.ContainerId" };
            var blePaired = await DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                props);
            var classicPaired = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                props);
            var amsContainerIds = await GetCachedAmsContainerIdsAsync();
            var hidContainerIds = await GetCachedHidContainerIdsAsync();

            bool IsHidOrExcludedBle(DeviceInformation d)
            {
                if (IsExcludedAppleDeviceName(d.Name) || IsKnownHidDevice(d.Id)) return true;
                if (d.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                    raw is Guid cid &&
                    hidContainerIds.Contains(cid) &&
                    !amsContainerIds.Contains(cid))
                {
                    return true;
                }
                return false;
            }

            DeviceInformation? chosen = null;
            string? activeId;
            lock (_stateLock)
            {
                activeId = _activeBleDevice?.DeviceId;
            }

            if (activeId != null)
            {
                chosen = blePaired.FirstOrDefault(d => string.Equals(d.Id, activeId, StringComparison.Ordinal));
            }

            chosen ??= blePaired.FirstOrDefault(d =>
                !IsHidOrExcludedBle(d) &&
                (IsKnownAmsDevice(d.Id) ||
                 (d.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                  raw is Guid cid &&
                  amsContainerIds.Contains(cid))));

            if (chosen == null)
            {
                foreach (var info in classicPaired)
                {
                    try
                    {
                        using var classicDev = await BluetoothDevice.FromIdAsync(info.Id);
                        if (classicDev?.ClassOfDevice?.MajorClass == BluetoothMajorClass.Phone ||
                            IsLikelyPhoneName(classicDev?.Name) ||
                            IsLikelyPhoneName(info.Name))
                        {
                            chosen = info;
                            break;
                        }
                    }
                    catch
                    {
                        if (IsLikelyPhoneName(info.Name))
                        {
                            chosen = info;
                            break;
                        }
                    }
                }
            }

            chosen ??= blePaired.FirstOrDefault(d => IsLikelyPhoneName(d.Name) && !IsHidOrExcludedBle(d))
                    ?? blePaired.FirstOrDefault(d => !IsHidOrExcludedBle(d));
            if (chosen == null)
            {
                return (null, "");
            }

            Guid? containerId = null;
            if (chosen.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var rawCid) && rawCid is Guid targetCid)
            {
                containerId = targetCid;
            }

            return (containerId, chosen.Name ?? "");
        }

        public async Task<string> UnpairPhoneAndResetBleAsync(Guid? targetContainerId, string targetName)
        {
            if (_disposed) return "已處置";

            await _radioResetGate.WaitAsync();
            try
            {
                bool wasConnected;
                lock (_stateLock)
                {
                    _radioResetOrUnpairInProgress = true;
                    _activeStickyWarning = null;
                    wasConnected = _remoteCommandChar != null;
                    ResetActiveAmsConnection(clearMetadata: true);
                    _knownAmsDeviceIds.Clear();
                    _everAttemptedWake.Clear();
                    _autoClassicBleAssistUsed = false;
                    _autoRadioResetUsed = false;
                    _radioResetCompletedSinceLastSuccess = false;
                    _postResetStuckAtBaseMtuCount = 0;
                    _lastKnownTargetPhoneName = null;
                }
                CancelAndReplaceOperationCts();

                if (wasConnected)
                {
                    OnAmsConnectionChanged?.Invoke(this, false);
                }
                RaiseBatteryUpdated(null, false);

                await StopPeripheralAdvertisingAsync();

                await _setupGate.WaitAsync();
                try
                {
                    EvictAllTrackedDevices();
                }
                finally
                {
                    _setupGate.Release();
                }

                string[] props = { "System.Devices.Aep.ContainerId" };
                var blePaired = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), props);
                var classicPaired = await DeviceInformation.FindAllAsync(
                    BluetoothDevice.GetDeviceSelectorFromPairingState(true), props);

                var targets = blePaired.Concat(classicPaired)
                    .Where(info =>
                    {
                        if (targetContainerId.HasValue &&
                            info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                            raw is Guid cid &&
                            cid == targetContainerId.Value)
                        {
                            return true;
                        }

                        return !string.IsNullOrWhiteSpace(targetName) &&
                               string.Equals(info.Name, targetName, StringComparison.Ordinal);
                    })
                    .GroupBy(info => info.Id, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();

                int unpairedCount = 0;
                foreach (var info in targets)
                {
                    try
                    {
                        var res = await info.Pairing.UnpairAsync();
                        Logger.Log($"[Unpair] Id={info.Id}, Name='{info.Name}', Result={res.Status}");
                        if (res.Status == DeviceUnpairingResultStatus.Unpaired ||
                            res.Status == DeviceUnpairingResultStatus.AlreadyUnpaired)
                        {
                            unpairedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[Unpair] Id={info.Id} 失敗: {ex.Message}");
                    }
                }

                await ResetBluetoothRadioCoreAsync("解除舊配對後重置藍牙並啟動 BLE 廣播");
                string status = "🔗 已清除電腦舊配對！請在 iPhone 藍牙對電腦點「忘記此裝置」後重新配對";
                SetStickyWarningStatus(status);
                return $"已解除 {unpairedCount}/{targets.Count} 個配對項目";
            }
            finally
            {
                lock (_stateLock)
                {
                    _radioResetOrUnpairInProgress = false;
                }
                _radioResetGate.Release();
            }
        }

        private async Task<T> RunBatteryGattStepAsync<T>(
            string name,
            Func<IAsyncOperation<T>> operation,
            CancellationToken token,
            double timeoutSeconds = 5.0)
        {
            await _gattIoGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                return await GattStepAsync(name, operation, token, timeoutSeconds);
            }
            finally
            {
                _gattIoGate.Release();
            }
        }

        private static bool IsIphoneUsbDeviceId(string? id, string? name)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            if (!id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (!id.Contains("VID_05AC", StringComparison.OrdinalIgnoreCase)) return false;

            bool hasIphonePid =
                id.Contains("PID_12A8", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("PID_129", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("PID_12A", StringComparison.OrdinalIgnoreCase);
            if (!hasIphonePid) return false;

            if (!string.IsNullOrWhiteSpace(name) &&
                (name.Contains("Keyboard", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Mouse", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Headset", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        }

        private static async Task<bool> IsIphoneUsbPluggedInAsync()
        {
            try
            {
                string[] props = { "System.Devices.DeviceInstanceId", "System.Devices.Present" };
                var devices = await WithTimeoutAsync(
                    DeviceInformation.FindAllAsync(
                        "System.Devices.Present:=System.StructuredQueryType.Boolean#True",
                        props,
                        DeviceInformationKind.Device),
                    timeoutSeconds: 2.5);

                foreach (var dev in devices)
                {
                    if (!dev.IsEnabled) continue;
                    bool isPresent = !dev.Properties.TryGetValue("System.Devices.Present", out var rawPresent) ||
                                     (rawPresent is bool p && p);
                    if (!isPresent) continue;

                    string instanceId = dev.Properties.TryGetValue("System.Devices.DeviceInstanceId", out var rawInst) &&
                                        rawInst is string inst
                        ? inst
                        : dev.Id;

                    if (IsIphoneUsbDeviceId(instanceId, dev.Name) || IsIphoneUsbDeviceId(dev.Id, dev.Name))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 檢查 USB iPhone 狀態略過: {ex.Message}");
            }

            return false;
        }

        private async Task SetupBatteryServiceAsync(BluetoothLEDevice bleDev, CancellationToken token)
        {
            GattDeviceService? service = null;
            GattCharacteristic? batteryChar = null;
            GattCharacteristic? powerStateChar = null;
            GattCharacteristic? levelStateChar = null;

            try
            {
                if (_disposed || token.IsCancellationRequested || !IsTrackedInstance(bleDev)) return;

                var servicesResult = await RunBatteryGattStepAsync(
                    "查詢 Battery 服務",
                    () => bleDev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Uncached),
                    token,
                    timeoutSeconds: 5.0);

                foreach (var candidate in servicesResult.Services)
                {
                    if (service == null && candidate.Uuid == BatteryServiceUuid) service = candidate;
                    else candidate.Dispose();
                }

                if (servicesResult.Status != GattCommunicationStatus.Success || service == null)
                {
                    Logger.Log($"[Battery] 裝置未提供 Battery Service ({servicesResult.Status})");
                    return;
                }

                var charsResult = await RunBatteryGattStepAsync(
                    "查詢 Battery 特徵碼",
                    () => service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached),
                    token,
                    timeoutSeconds: 5.0);

                if (charsResult.Status != GattCommunicationStatus.Success)
                {
                    Logger.Log($"[Battery] 查詢 Battery 特徵碼失敗 ({charsResult.Status})");
                    return;
                }

                batteryChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == BatteryLevelCharUuid);
                powerStateChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == BatteryPowerStateCharUuid);
                levelStateChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == BatteryLevelStateCharUuid);
                if (batteryChar == null)
                {
                    Logger.Log("[Battery] 找不到 BatteryLevel (0x2A19) 特徵碼");
                    return;
                }

                bool usbCharging = await IsIphoneUsbPluggedInAsync();
                lock (_stateLock)
                {
                    if (_disposed || token.IsCancellationRequested) return;
                    _usbChargingDetected = usbCharging;
                }

                async Task<GattCharacteristic?> InitOptionalStateCharAsync(GattCharacteristic? stateChar, string label)
                {
                    if (stateChar == null) return null;

                    if (stateChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                    {
                        var stateRead = await RunBatteryGattStepAsync(
                            $"讀取 {label}",
                            () => stateChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                            token,
                            timeoutSeconds: 4.0);
                        if (stateRead.Status == GattCommunicationStatus.Success)
                        {
                            UpdateBatteryPowerStateFromBuffer(stateRead.Value, stateChar.Uuid, "Read");
                        }
                    }

                    if (stateChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                    {
                        stateChar.ValueChanged += BatteryStateChar_ValueChanged;
                        var cccd = await RunBatteryGattStepAsync(
                            $"{label} 通知訂閱",
                            () => stateChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.Notify),
                            token,
                            timeoutSeconds: 4.0);
                        if (cccd != GattCommunicationStatus.Success)
                        {
                            stateChar.ValueChanged -= BatteryStateChar_ValueChanged;
                            return null;
                        }
                        return stateChar;
                    }

                    return null;
                }

                powerStateChar = await InitOptionalStateCharAsync(powerStateChar, "BatteryPowerState (0x2A1A)");
                levelStateChar = await InitOptionalStateCharAsync(levelStateChar, "BatteryLevelState (0x2A1B)");

                if (batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                {
                    var readRes = await RunBatteryGattStepAsync(
                        "讀取初始手機電量",
                        () => batteryChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                        token,
                        timeoutSeconds: 5.0);

                    if (readRes.Status == GattCommunicationStatus.Success)
                    {
                        UpdateBatteryFromBuffer(readRes.Value, "Read", usbCharging);
                    }
                    else
                    {
                        Logger.Log($"[Battery] 讀取初始電量失敗: {readRes.Status}");
                    }
                }

                if (batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                {
                    batteryChar.ValueChanged += BatteryChar_ValueChanged;
                    var cccdRes = await RunBatteryGattStepAsync(
                        "BatteryLevel 通知訂閱",
                        () => batteryChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.Notify),
                        token,
                        timeoutSeconds: 5.0);

                    if (cccdRes != GattCommunicationStatus.Success)
                    {
                        Logger.Log($"[Battery] 訂閱電量通知失敗 ({cccdRes})，將依賴定時輪詢更新");
                    }
                }

                lock (_stateLock)
                {
                    if (_disposed ||
                        token.IsCancellationRequested ||
                        !ReferenceEquals(bleDev, _activeBleDevice) ||
                        _remoteCommandChar == null)
                    {
                        return;
                    }

                    if (_batteryChar != null)
                    {
                        _batteryChar.ValueChanged -= BatteryChar_ValueChanged;
                    }
                    if (_batteryPowerStateChar != null)
                    {
                        _batteryPowerStateChar.ValueChanged -= BatteryStateChar_ValueChanged;
                    }
                    if (_batteryLevelStateChar != null)
                    {
                        _batteryLevelStateChar.ValueChanged -= BatteryStateChar_ValueChanged;
                    }
                    _batteryService?.Dispose();

                    _batteryService = service;
                    _batteryChar = batteryChar;
                    _batteryPowerStateChar = powerStateChar;
                    _batteryLevelStateChar = levelStateChar;
                    service = null;
                    batteryChar = null;
                    powerStateChar = null;
                    levelStateChar = null;
                }
            }
            catch (OperationCanceledException)
            {
                // 連線已變更或中斷，安靜略過
            }
            catch (ObjectDisposedException)
            {
                // 裝置或服務在背景設定期間已被釋放，安靜略過
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 設定手機電量監控略過: {ex.Message}");
            }
            finally
            {
                if (batteryChar != null)
                {
                    batteryChar.ValueChanged -= BatteryChar_ValueChanged;
                }
                if (powerStateChar != null)
                {
                    powerStateChar.ValueChanged -= BatteryStateChar_ValueChanged;
                }
                if (levelStateChar != null)
                {
                    levelStateChar.ValueChanged -= BatteryStateChar_ValueChanged;
                }
                service?.Dispose();
            }
        }

        private void BatteryChar_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                UpdateBatteryFromBuffer(args.CharacteristicValue, "Notify");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 處理電量通知異常: {ex.Message}");
            }
        }

        private void BatteryStateChar_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                UpdateBatteryPowerStateFromBuffer(args.CharacteristicValue, sender.Uuid, "Notify");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 處理電源狀態通知異常: {ex.Message}");
            }
        }

        private void UpdateBatteryPowerStateFromBuffer(IBuffer? buffer, Guid charUuid, string source)
        {
            if (buffer == null) return;
            byte[] data = buffer.ToArray();
            if (data.Length == 0) return;

            byte powerByte = (charUuid == BatteryLevelStateCharUuid && data.Length >= 2) ? data[1] : data[0];
            int chargeBits = (powerByte >> 4) & 0x03;

            int? levelToEmit = null;
            bool effectiveCharging = false;
            bool shouldEmit = false;

            lock (_stateLock)
            {
                bool prevCharging = GetEffectiveBatteryChargingLocked();
                if (chargeBits == 2 || chargeBits == 3)
                {
                    _hasExplicitChargingState = true;
                    _explicitIsCharging = (chargeBits == 3);
                }
                else
                {
                    _hasExplicitChargingState = false;
                    _explicitIsCharging = false;
                }

                effectiveCharging = GetEffectiveBatteryChargingLocked();
                if (_batteryLevel.HasValue && (prevCharging != effectiveCharging || string.Equals(source, "Read", StringComparison.Ordinal)))
                {
                    levelToEmit = _batteryLevel.Value;
                    shouldEmit = true;
                }
            }

            Logger.Log($"[Battery] 電源狀態 ({source}): Raw=0x{powerByte:X2}, ChargeBits={chargeBits}, Charging={effectiveCharging}");
            if (shouldEmit && levelToEmit.HasValue)
            {
                RaiseBatteryUpdated(levelToEmit, effectiveCharging);
            }
        }

        private void UpdateBatteryFromBuffer(IBuffer? buffer, string source, bool? usbChargingOverride = null)
        {
            if (buffer == null) return;
            byte[] data = buffer.ToArray();
            if (data.Length == 0) return;

            int level = Math.Clamp((int)data[0], 0, 100);
            bool shouldEmit;
            bool effectiveCharging;
            lock (_stateLock)
            {
                int? prevLevel = _batteryLevel;
                bool prevCharging = GetEffectiveBatteryChargingLocked();

                if (usbChargingOverride.HasValue)
                {
                    _usbChargingDetected = usbChargingOverride.Value;
                }

                if (prevLevel.HasValue)
                {
                    if (level > prevLevel.Value)
                    {
                        _inferredBleCharging = true;
                        _lastBatteryRiseUtc = DateTime.UtcNow;
                    }
                    else if (level < prevLevel.Value)
                    {
                        _inferredBleCharging = false;
                    }
                    else if (_inferredBleCharging &&
                             level < 99 &&
                             (DateTime.UtcNow - _lastBatteryRiseUtc) > TimeSpan.FromMinutes(15))
                    {
                        _inferredBleCharging = false;
                    }
                }

                _batteryLevel = level;
                effectiveCharging = GetEffectiveBatteryChargingLocked();
                shouldEmit = (prevLevel != level) ||
                             (prevCharging != effectiveCharging) ||
                             string.Equals(source, "Read", StringComparison.Ordinal);
            }

            Logger.Log($"[Battery] 手機電量 ({source}): {level}% (Charging={effectiveCharging})");
            if (shouldEmit)
            {
                RaiseBatteryUpdated(level, effectiveCharging);
            }
        }

        private void UpdateUsbChargingStateOnly(bool usbCharging)
        {
            int? levelToEmit = null;
            bool effectiveCharging = false;
            bool shouldEmit = false;
            lock (_stateLock)
            {
                bool prevCharging = GetEffectiveBatteryChargingLocked();
                _usbChargingDetected = usbCharging;
                effectiveCharging = GetEffectiveBatteryChargingLocked();
                if (_batteryLevel.HasValue && prevCharging != effectiveCharging)
                {
                    levelToEmit = _batteryLevel.Value;
                    shouldEmit = true;
                }
            }

            if (shouldEmit && levelToEmit.HasValue)
            {
                RaiseBatteryUpdated(levelToEmit, effectiveCharging);
            }
        }

        public async Task RefreshBatteryAsync()
        {
            if (_disposed || !IsAmsConnected) return;

            CancellationToken lifetimeToken;
            lock (_stateLock)
            {
                if (_disposed || _batteryChar == null) return;
                lifetimeToken = _connectionLifetime.Token;
            }

            bool usbCharging = await IsIphoneUsbPluggedInAsync();
            if (_disposed || lifetimeToken.IsCancellationRequested) return;

            bool entered = false;
            try
            {
                await _gattIoGate.WaitAsync(lifetimeToken);
                entered = true;

                GattCharacteristic? batteryChar;
                GattCharacteristic? powerStateChar;
                GattCharacteristic? levelStateChar;
                CancellationToken activeToken;
                lock (_stateLock)
                {
                    batteryChar = _batteryChar;
                    powerStateChar = _batteryPowerStateChar;
                    levelStateChar = _batteryLevelStateChar;
                    activeToken = _connectionLifetime.Token;
                }

                if (_disposed || activeToken.IsCancellationRequested)
                {
                    return;
                }

                if (powerStateChar != null && powerStateChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                {
                    var stateRes = await GattStepAsync(
                        "輪詢 BatteryPowerState",
                        () => powerStateChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                        activeToken,
                        timeoutSeconds: 4.0);
                    if (stateRes.Status == GattCommunicationStatus.Success)
                    {
                        UpdateBatteryPowerStateFromBuffer(stateRes.Value, powerStateChar.Uuid, "Poll");
                    }
                }
                else if (levelStateChar != null && levelStateChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                {
                    var stateRes = await GattStepAsync(
                        "輪詢 BatteryLevelState",
                        () => levelStateChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                        activeToken,
                        timeoutSeconds: 4.0);
                    if (stateRes.Status == GattCommunicationStatus.Success)
                    {
                        UpdateBatteryPowerStateFromBuffer(stateRes.Value, levelStateChar.Uuid, "Poll");
                    }
                }

                if (batteryChar != null && batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                {
                    var res = await GattStepAsync(
                        "輪詢手機電量",
                        () => batteryChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                        activeToken,
                        timeoutSeconds: 4.0);
                    if (res.Status == GattCommunicationStatus.Success)
                    {
                        UpdateBatteryFromBuffer(res.Value, "Poll", usbCharging);
                        return;
                    }
                }

                UpdateUsbChargingStateOnly(usbCharging);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (lifetimeToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 輪詢電量異常: {ex.Message}");
                UpdateUsbChargingStateOnly(usbCharging);
            }
            finally
            {
                if (entered) _gattIoGate.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            CancelAndReplaceOperationCts();

            if (_peripheralGate.Wait(500))
            {
                try
                {
                    StopPeripheralAdvertisingCore();
                }
                finally
                {
                    _peripheralGate.Release();
                }
            }
            else
            {
                StopPeripheralAdvertisingCore();
            }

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
            _gattIoGate.Dispose();
            _peripheralGate.Dispose();
            _radioResetGate.Dispose();
            _blePairGate.Dispose();
        }
    }
}
