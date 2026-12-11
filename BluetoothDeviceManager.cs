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
        public double PlaybackRate { get; set; }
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

        private readonly Dictionary<string, BluetoothLEDevice> _trackedDevices = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _deviceFailCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _shortAbortCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _deviceBackoffUntil = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _lastConnectAttempt = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownAmsDeviceIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _everAttemptedWake = new(StringComparer.Ordinal);

        private BluetoothLEDevice? _activeBleDevice;
        private GattCharacteristic? _remoteCommandChar;
        private GattCharacteristic? _entityUpdateChar;
        private GattDeviceService? _amsService;
        private GattSession? _gattSession;
        private GattDeviceService? _batteryService;
        private GattCharacteristic? _batteryChar;
        private int? _batteryLevel;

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
        private readonly SemaphoreSlim _peripheralGate = new(1, 1);
        private readonly SemaphoreSlim _radioResetGate = new(1, 1);
        private readonly SemaphoreSlim _blePairGate = new(1, 1);
        private readonly object _stateLock = new();
        private CancellationTokenSource _connectionLifetime = new();
        private GattServiceProvider? _peripheralProvider;
        private GattLocalCharacteristic? _peripheralChar;
        private bool _peripheralAdvertisingStarted;
        private bool _autoRadioResetUsed;
        private bool _autoClassicBleAssistUsed;
        private bool _gattQueuePoisoned;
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
        public event EventHandler<int?>? OnBatteryUpdated;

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
                        _ = RefreshBatteryAsync();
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
            else
            {
                lock (_stateLock)
                {
                    ResetActiveAmsConnection(clearMetadata: true);
                }
            }

            await _setupGate.WaitAsync();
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

            await EnsurePeripheralAdvertisingAsync();
            await ScanAndConnectPairedDevicesAsync(force: true);
        }

        private async Task ScanAndConnectPairedDevicesAsync(bool force)
        {
            if (_disposed) return;
            if (!await _scanGate.WaitAsync(0)) return;

            bool triggerAutoRadioReset = false;
            string? autoBlePairTargetName = null;

            try
            {
                if (IsAmsConnected) return;

                await EnsurePeripheralAdvertisingAsync();

                Logger.Log("[DeviceManager] 開始掃描已配對 BLE 裝置...");
                await LogAdapterInfoOnceAsync();
                string[] aepProps =
                {
                    "System.Devices.Aep.ContainerId",
                    "System.Devices.Aep.IsConnected",
                    "System.Devices.Aep.Bluetooth.Le.IsConnectable"
                };
                var pairedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                    aepProps);
                var connectedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected),
                    aepProps);

                var pairedBleContainerIds = new HashSet<Guid>();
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
                foreach (var info in connectedDevices)
                {
                    if (!mergedMap.ContainsKey(info.Id))
                    {
                        mergedMap[info.Id] = info;
                    }
                }
                var discoveredDevices = mergedMap.Values.ToList();
                Logger.Log($"[BLE] 找到 {pairedDevices.Count} 個已配對 BLE 裝置，目前連線中 {connectedDevices.Count} 個");

                // 查詢系統目前已知的 AMS GATT 服務介面，優先嘗試曾提供過 AMS 的裝置容器
                var amsContainerIds = await GetCachedAmsContainerIdsAsync();

                var candidates = await SyncTrackedDevicesAsync(discoveredDevices, amsContainerIds, force);

                bool anyUnreachableWhileConnected = false;
                bool anyStuckAtBaseMtu = false;
                bool poisoned;
                lock (_stateLock)
                {
                    poisoned = _gattQueuePoisoned;
                }

                if (candidates.Count > 0)
                {
                    // 排序：1. 已知有 AMS 快取  2. 目前 ConnectionStatus == Connected  3. 其他裝置
                    var ordered = candidates
                        .OrderByDescending(d => IsKnownAmsDevice(d.DeviceId))
                        .ThenByDescending(d => d.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        .ToList();

                    foreach (var bleDev in ordered)
                    {
                        if (_disposed || IsAmsConnected) return;

                        if (!force && IsInBackoff(bleDev.DeviceId))
                        {
                            continue;
                        }

                        bool allowWake = (force && !poisoned) ||
                                         (IsKnownAmsDevice(bleDev.DeviceId) && ConsumeInitialWakeQuota(bleDev.DeviceId));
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

                if (!IsAmsConnected)
                {
                    if (anyStuckAtBaseMtu)
                    {
                        bool shouldAutoReset = false;
                        lock (_stateLock)
                        {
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
                        else
                        {
                            OnStatusMessage?.Invoke(this, "⚠️ 藍牙卡在 MTU=23：請右鍵點「解除手機舊配對」或「重置電腦藍牙」");
                        }
                    }
                    else if (anyUnreachableWhileConnected)
                    {
                        OnStatusMessage?.Invoke(this, "BLE GATT 無法存取，請確認 iPhone 藍芽連線或右鍵重置藍牙");
                    }
                    else
                    {
                        var classicOnlyPhones = await FindClassicOnlyPairedPhonesAsync(pairedBleContainerIds);
                        if (classicOnlyPhones.Count > 0)
                        {
                            var phone = classicOnlyPhones[0];
                            Logger.Log($"[BLE] 偵測到手機 '{phone.Name}' (Addr={phone.Address:X12}, ClassicConn={phone.IsConnected}, Container={phone.ContainerId}) 僅配對傳統藍牙，缺少 BLE 配對通道");

                            if (phone.ContainerId.HasValue)
                            {
                                await TryPairSameContainerBleAsync(phone.ContainerId.Value);
                            }

                            if (!IsAmsConnected)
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
                                    OnStatusMessage?.Invoke(this, $"⚠️ {phone.Name} 僅連上傳統藍牙（無 BLE），請右鍵點「主動配對 iPhone BLE 通道」");
                                }
                            }
                        }
                        else if (discoveredDevices.Count == 0)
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
            catch (Exception ex)
            {
                Logger.Log($"[DeviceManager] 掃描異常: {ex}");
            }
            finally
            {
                _scanGate.Release();
            }

            if (triggerAutoRadioReset && !_disposed && !IsAmsConnected)
            {
                await ResetBluetoothRadioAsync("首次偵測到 BLE GATT MTU=23 逾時死鎖");
            }
            else if (autoBlePairTargetName != null && !_disposed && !IsAmsConnected)
            {
                await ScanAndPairNearbyIphoneBleAsync(autoBlePairTargetName, isAutoAssist: !force);
            }
        }

        private static bool IsLikelyPhoneName(string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            (name.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("iOS", StringComparison.OrdinalIgnoreCase));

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

        private async Task TryPairSameContainerBleAsync(Guid containerId)
        {
            try
            {
                string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(false) +
                                  $" AND System.Devices.Aep.ContainerId:=\"{{{containerId}}}\"";
                var sameContainerUnpaired = await DeviceInformation.FindAllAsync(selector);
                if (sameContainerUnpaired.Count == 0) return;

                Logger.Log($"[BLEPair] 在同 ContainerId={containerId} 找到 {sameContainerUnpaired.Count} 個未配對 BLE 節點，嘗試配對...");
                foreach (var bleInfo in sameContainerUnpaired)
                {
                    if (_disposed || IsAmsConnected) return;

                    BluetoothLEDevice? bleDev = null;
                    try
                    {
                        bleDev = await BluetoothLEDevice.FromIdAsync(bleInfo.Id);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[BLEPair] 開啟同容器 BLE 節點失敗: {ex.Message}");
                        continue;
                    }

                    if (bleDev == null) continue;

                    var pairStatus = await TryPairBleDeviceAsync(bleDev);
                    if (pairStatus == DevicePairingResultStatus.Paired ||
                        pairStatus == DevicePairingResultStatus.AlreadyPaired)
                    {
                        var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: false);
                        var outcome = await SetupAmsGattAsync(tracked, expectedToken: null, forceUncachedOnRetry: true,
                            allowWake: true, respectBackoff: false);
                        if (outcome == SetupOutcome.Connected || IsAmsConnected)
                        {
                            return;
                        }
                    }
                    else
                    {
                        bleDev.Dispose();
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

            try
            {
                if (_disposed) return false;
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
                    await Task.Delay(5500);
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

                if (_disposed) return false;

                var ranked = candidates.Values
                    .Where(c => c.IsConnectable && c.MaxRssi >= -82)
                    .Where(c => c.AdvertisesAms ||
                                c.HasAppleNearbyInfo ||
                                (c.IsApple && !c.IsAppleAccessoryBeacon) ||
                                IsLikelyPhoneName(c.LocalName) ||
                                (!string.IsNullOrWhiteSpace(targetPhoneName) &&
                                 string.Equals(c.LocalName, targetPhoneName, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(c => !string.IsNullOrWhiteSpace(targetPhoneName) &&
                                            string.Equals(c.LocalName, targetPhoneName, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(c => c.AdvertisesAms)
                    .ThenByDescending(c => IsLikelyPhoneName(c.LocalName))
                    .ThenByDescending(c => c.HasAppleNearbyInfo)
                    .ThenByDescending(c => c.MaxRssi)
                    .Take(4)
                    .ToList();

                Logger.Log($"[BLEPair] 掃描到 {candidates.Count} 個 BLE 廣播，篩選出 {ranked.Count} 個候選");
                foreach (var c in ranked)
                {
                    Logger.Log($"[BLEPair] 候選: Addr={c.Address:X12}, Type={c.AddressType}, RSSI={c.MaxRssi}, Name='{c.LocalName}', Apple={c.IsApple}, Nearby={c.HasAppleNearbyInfo}, AdvAms={c.AdvertisesAms}");
                }

                bool sawRejectedOrAssoc = false;
                DevicePairingResultStatus lastFailStatus = DevicePairingResultStatus.Failed;

                foreach (var cand in ranked)
                {
                    if (_disposed || IsAmsConnected) break;

                    BluetoothLEDevice? bleDev = null;
                    try
                    {
                        bleDev = await WithTimeoutAsync(
                            BluetoothLEDevice.FromBluetoothAddressAsync(cand.Address, cand.AddressType),
                            timeoutSeconds: 4.0);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[BLEPair] 無法開啟 BLE 候選 {cand.Address:X12}: {ex.Message}");
                        continue;
                    }

                    if (bleDev == null) continue;

                    bool keepOwnership = false;
                    try
                    {
                        bool hasAms = false;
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
                            Logger.Log($"[BLEPair] 探測 '{bleDev.Name}' ({cand.Address:X12}) AMS: Status={status}, Count={count}");
                            hasAms = (status == GattCommunicationStatus.Success && count > 0) ||
                                     status == GattCommunicationStatus.AccessDenied;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"[BLEPair] 探測 '{bleDev.Name}' ({cand.Address:X12}) AMS 略過: {ex.Message}");
                        }

                        bool exactName = !string.IsNullOrWhiteSpace(targetPhoneName) &&
                                         string.Equals(bleDev.Name, targetPhoneName, StringComparison.OrdinalIgnoreCase);

                        if (!hasAms && !exactName)
                        {
                            Logger.Log($"[BLEPair] 略過非 AMS 候選 '{bleDev.Name}' ({cand.Address:X12})");
                            continue;
                        }

                        var pairStatus = await TryPairBleDeviceAsync(bleDev);
                        if (pairStatus == DevicePairingResultStatus.Paired ||
                            pairStatus == DevicePairingResultStatus.AlreadyPaired)
                        {
                            var tracked = RegisterTrackedBleDevice(bleDev, markKnownAms: true);
                            keepOwnership = ReferenceEquals(tracked, bleDev);

                            var outcome = await SetupAmsGattAsync(tracked, expectedToken: null,
                                forceUncachedOnRetry: true, allowWake: true, respectBackoff: false);
                            if (outcome == SetupOutcome.Connected || IsAmsConnected)
                            {
                                return true;
                            }

                            await Task.Delay(1000);
                            await ScanAndConnectPairedDevicesAsync(force: false);
                            if (IsAmsConnected)
                            {
                                return true;
                            }
                        }
                        else
                        {
                            sawRejectedOrAssoc = true;
                            lastFailStatus = pairStatus;
                        }
                    }
                    finally
                    {
                        if (!keepOwnership)
                        {
                            bleDev.Dispose();
                        }
                    }
                }

                if (!IsAmsConnected)
                {
                    if (sawRejectedOrAssoc)
                    {
                        if (lastFailStatus == DevicePairingResultStatus.RemoteDeviceHasAssociation ||
                            lastFailStatus == DevicePairingResultStatus.ConnectionRejected ||
                            lastFailStatus == DevicePairingResultStatus.AuthenticationFailure)
                        {
                            OnStatusMessage?.Invoke(this, $"⚠️ iPhone 拒絕 BLE 配對 ({lastFailStatus})：請右鍵「解除手機舊配對」並在手機忘記此電腦後重試");
                        }
                        else
                        {
                            OnStatusMessage?.Invoke(this, $"⚠️ iPhone BLE 配對未完成 ({lastFailStatus})，請解鎖手機後右鍵重試");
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
            catch (Exception ex)
            {
                Logger.Log($"[BLEPair] 主動 BLE 配對異常: {ex}");
                OnStatusMessage?.Invoke(this, $"⚠️ BLE 配對異常: {ex.Message}");
                return false;
            }
            finally
            {
                _blePairGate.Release();
            }
        }

        private async Task<DevicePairingResultStatus> TryPairBleDeviceAsync(BluetoothLEDevice bleDev)
        {
            var devInfo = bleDev.DeviceInformation ?? await DeviceInformation.CreateFromIdAsync(bleDev.DeviceId);
            if (devInfo?.Pairing == null)
            {
                return DevicePairingResultStatus.Failed;
            }

            if (devInfo.Pairing.IsPaired)
            {
                return DevicePairingResultStatus.AlreadyPaired;
            }

            TypedEventHandler<DeviceInformationCustomPairing, DevicePairingRequestedEventArgs> handler =
                (sender, args) =>
                {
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
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                string label = string.IsNullOrWhiteSpace(bleDev.Name) ? "iPhone" : bleDev.Name;
                OnStatusMessage?.Invoke(this, $"📲 已向 {label} 發送 BLE 配對請求，請留意手機螢幕並點「配對」...");

                var res = await devInfo.Pairing.Custom.PairAsync(
                    DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch,
                    DevicePairingProtectionLevel.Encryption).AsTask(cts.Token);

                Logger.Log($"[BLEPair] PairAsync 完成: Status={res.Status}, Protection={res.ProtectionLevelUsed}");
                return res.Status;
            }
            catch (OperationCanceledException)
            {
                Logger.Log("[BLEPair] PairAsync 等待 25 秒逾時");
                return DevicePairingResultStatus.AuthenticationTimeout;
            }
            catch (Exception ex)
            {
                Logger.Log($"[BLEPair] PairAsync 異常: {ex.Message}");
                return DevicePairingResultStatus.Failed;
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

        private async Task<List<BluetoothLEDevice>> SyncTrackedDevicesAsync(
            IReadOnlyList<DeviceInformation> pairedDevices,
            HashSet<Guid> amsContainerIds,
            bool force)
        {
            var currentIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var info in pairedDevices)
            {
                currentIds.Add(info.Id);
                if (info.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                    raw is Guid cid &&
                    amsContainerIds.Contains(cid))
                {
                    lock (_stateLock)
                    {
                        _knownAmsDeviceIds.Add(info.Id);
                    }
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
                    _shortAbortCounts.Remove(staleId);
                    _deviceBackoffUntil.Remove(staleId);
                    _lastConnectAttempt.Remove(staleId);
                    _knownAmsDeviceIds.Remove(staleId);
                    _everAttemptedWake.Remove(staleId);
                }
            }
            foreach (var dev in removed)
            {
                dev.Dispose();
            }

            // 取得或建立每個已配對 BLE 裝置的追蹤物件；處於退避冷卻中的裝置暫不重開控制代碼，讓 bthserv 徹底釋放資源
            var list = new List<BluetoothLEDevice>();
            foreach (var info in pairedDevices)
            {
                if (!force && IsInBackoff(info.Id))
                {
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

                if (dev != null) list.Add(dev);
            }

            return list;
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
            var previous = _connectionLifetime;
            _connectionLifetime = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();

            if (_entityUpdateChar != null)
                _entityUpdateChar.ValueChanged -= EntityUpdateChar_ValueChanged;

            if (_batteryChar != null)
                _batteryChar.ValueChanged -= BatteryChar_ValueChanged;

            if (_gattSession != null)
                _gattSession.SessionStatusChanged -= GattSession_SessionStatusChanged;

            _remoteCommandChar = null;
            _entityUpdateChar = null;
            _batteryChar = null;
            _batteryService?.Dispose();
            _batteryService = null;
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
                _batteryLevel = null;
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
                    bool resetBattery = false;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(sender, _gattSession))
                        {
                            shouldNotify = _remoteCommandChar != null;
                            resetBattery = true;
                            ResetActiveAmsConnection(clearMetadata: true);
                        }
                    }

                    if (resetBattery)
                    {
                        OnBatteryUpdated?.Invoke(this, null);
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
                        OnBatteryUpdated?.Invoke(this, null);
                        OnStatusMessage?.Invoke(this, "iPhone 已中斷連線，等候重連...");
                    }
                    return;
                }

                // Connected 事件：若已連上其他 AMS 則略過
                if (IsAmsConnected) return;

                // Connected 事件：避免剛斷線又重連的極短時間重複觸發握手風暴
                await Task.Delay(500);
                if (_disposed || IsAmsConnected || sender.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    return;

                lock (_stateLock)
                {
                    if (!_trackedDevices.ContainsKey(sender.DeviceId))
                        return;

                    if (_lastConnectAttempt.TryGetValue(sender.DeviceId, out var last) &&
                        (DateTime.UtcNow - last).TotalSeconds < 2.5)
                    {
                        Logger.Log($"[ConnectionStatusChanged] '{sender.Name}' 連線狀態短時間重複觸發，略過本次握手");
                        return;
                    }
                }

                var outcome = await SetupAmsGattAsync(sender, expectedToken: null, forceUncachedOnRetry: true,
                    allowWake: false, respectBackoff: true);
                if (outcome == SetupOutcome.StuckAtBaseMtu)
                {
                    bool shouldAutoReset = false;
                    lock (_stateLock)
                    {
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
                    else
                    {
                        OnStatusMessage?.Invoke(this, "⚠️ 藍牙卡在 MTU=23：請右鍵點「解除手機舊配對」或「重置電腦藍牙」");
                    }
                }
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

            try
            {
                await _setupGate.WaitAsync();
                entered = true;

                if (_disposed || IsAmsConnected) return SetupOutcome.Connected;

                if (respectBackoff && IsInBackoff(bleDev.DeviceId))
                {
                    return SetupOutcome.Failed;
                }

                if (!allowWake && bleDev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                {
                    return SetupOutcome.Failed;
                }

                handshakeStopwatch.Restart();
                bool hasCachedAms = IsKnownAmsDevice(bleDev.DeviceId);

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
                Logger.Log($"[GATT] 準備連線 '{bleDev.Name}' (Conn={bleDev.ConnectionStatus}, Addr={bleDev.BluetoothAddress:X12}, Type={bleDev.BluetoothAddressType}, HasCachedAms={hasCachedAms})");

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
                            await WaitForMtuNegotiationAsync(localSession, token);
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
                catch (OperationCanceledException) when (token.IsCancellationRequested)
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
                    RecordFailureBackoff(bleDev.DeviceId);
                    return SetupOutcome.StuckAtBaseMtu;
                }

                bool sawUnreachable = false;
                bool sawTimeout = false;
                // 若系統從未快取過此裝置的 AMS 服務，第 1 次就不要呼叫 Cached（否則 BthLEEnum 未列舉完成時 Cached 會直接卡死）
                int maxAttempts = (forceUncachedOnRetry && hasCachedAms) ? 2 : 1;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();

                    if (attempt > 1 && bleDev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    {
                        Logger.Log($"[GATT] '{bleDev.Name}' 已處於 {bleDev.ConnectionStatus}，中止後續重試");
                        break;
                    }

                    bool useCachedFirst = (attempt == 1 && hasCachedAms);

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

                            _knownAmsDeviceIds.Add(bleDev.DeviceId);
                            _gattQueuePoisoned = false;
                            _amsService = service;
                            _remoteCommandChar = remote;
                            _entityUpdateChar = update;
                            _gattSession = localSession;
                            if (_gattSession != null)
                            {
                                _gattSession.MaintainConnection = true;
                                _gattSession.SessionStatusChanged += GattSession_SessionStatusChanged;
                            }
                            service = null;
                            update = null;
                            transferSessionOwnership = true;
                        }

                        ClearBackoff(bleDev.DeviceId);
                        Logger.Log($"[GATT] AMS 握手完全成功！(MaxPdu={localSession?.MaxPduSize})");
                        OnStatusMessage?.Invoke(this, $"AMS 已連線: {bleDev.Name}");
                        _ = SetupBatteryServiceAsync(bleDev, token);
                        return SetupOutcome.Connected;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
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
                        await Task.Delay(400, token);
                    }
                }

                shouldEvictDevice = true;
                RecordFailureBackoff(bleDev.DeviceId);

                if (initialConnected && sawTimeout && (localSession == null || localSession.MaxPduSize <= 23))
                {
                    return SetupOutcome.StuckAtBaseMtu;
                }

                return (initialConnected && (sawUnreachable || sawTimeout))
                    ? SetupOutcome.UnreachableWhileConnected
                    : SetupOutcome.Failed;
            }
            catch (OperationCanceledException)
            {
                long elapsedMs = handshakeStopwatch.ElapsedMilliseconds;
                bool allowImmediateRetry = false;
                if (elapsedMs < 2500)
                {
                    lock (_stateLock)
                    {
                        int shortCount = _shortAbortCounts.TryGetValue(bleDev.DeviceId, out var prev) ? prev + 1 : 1;
                        if (shortCount <= 1)
                        {
                            _shortAbortCounts[bleDev.DeviceId] = shortCount;
                            _lastConnectAttempt.Remove(bleDev.DeviceId);
                            allowImmediateRetry = true;
                        }
                        else
                        {
                            _shortAbortCounts.Remove(bleDev.DeviceId);
                        }
                    }
                }
                else
                {
                    lock (_stateLock)
                    {
                        _shortAbortCounts.Remove(bleDev.DeviceId);
                    }
                }

                if (allowImmediateRetry)
                {
                    // 若剛開始握手不到 2.5 秒就遇到舊連線尾端斷線，保留一次機會接住隨後的全新 Connected 事件完整視窗
                    Logger.Log($"[GATT] 握手初期即遇連線切換 ({elapsedMs}ms)，保留監聽等待下一次完整連線視窗");
                    return SetupOutcome.Failed;
                }

                Logger.Log($"[GATT] 連線已變更，取消舊握手 ({elapsedMs}ms, MaxPdu={localSession?.MaxPduSize})");
                shouldEvictDevice = true;
                RecordFailureBackoff(bleDev.DeviceId);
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

                    if (shouldEvictDevice)
                    {
                        EvictTrackedDevice(bleDev.DeviceId, bleDev);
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
            string? deadDeviceId;
            lock (_stateLock)
            {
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
            OnStatusMessage?.Invoke(this, "AMS 連線失效，正在重新連線...");
        }

        private async Task EnsurePeripheralAdvertisingAsync()
        {
            if (_disposed) return;

            await _peripheralGate.WaitAsync();
            try
            {
                if (_disposed) return;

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

                res.ServiceProvider.AdvertisementStatusChanged += PeripheralProvider_AdvertisementStatusChanged;
                res.ServiceProvider.StartAdvertising(new GattServiceProviderAdvertisingParameters
                {
                    IsConnectable = true,
                    IsDiscoverable = true
                });

                _peripheralProvider = res.ServiceProvider;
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

                    bool duplicate = false;
                    lock (_stateLock)
                    {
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

                if (dev == null || _disposed || IsAmsConnected) return;

                Logger.Log($"[Peripheral] 由連入工作階段反向連接 AMS: '{dev.Name}' ({dev.ConnectionStatus})");
                await SetupAmsGattAsync(dev, expectedToken: null, forceUncachedOnRetry: true,
                    allowWake: false, respectBackoff: false);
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
                Logger.Log($"[RadioReset] 啟動免管理員藍牙軟重置 (原因: {reason})...");
                OnStatusMessage?.Invoke(this, "⚡ 正在重置電腦藍牙以解除 GATT 卡死...");

                await StopPeripheralAdvertisingAsync();

                lock (_stateLock)
                {
                    ResetActiveAmsConnection(clearMetadata: false);
                }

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
                    _deviceFailCounts.Clear();
                    _shortAbortCounts.Clear();
                    _deviceBackoffUntil.Clear();
                    _lastConnectAttempt.Clear();
                }

                await EnsurePeripheralAdvertisingAsync();
                await ScanAndConnectPairedDevicesAsync(force: false);

                if (!IsAmsConnected)
                {
                    OnStatusMessage?.Invoke(this, "📡 藍牙已重置且 BLE 廣播就緒，請確認 iPhone 藍牙已連線");
                }

                return onRes == RadioAccessStatus.Allowed;
            }
            catch (Exception ex)
            {
                Logger.Log($"[RadioReset] 藍牙軟重置異常: {ex.Message}");
                OnStatusMessage?.Invoke(this, $"⚠️ 藍牙重置失敗: {ex.Message}");
                return false;
            }
            finally
            {
                _radioResetGate.Release();
            }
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
                IsKnownAmsDevice(d.Id) ||
                (d.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var raw) &&
                 raw is Guid cid &&
                 amsContainerIds.Contains(cid)));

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

            chosen ??= blePaired.FirstOrDefault(d => IsLikelyPhoneName(d.Name)) ?? blePaired.FirstOrDefault();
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
            await StopPeripheralAdvertisingAsync();

            lock (_stateLock)
            {
                ResetActiveAmsConnection(clearMetadata: true);
                _knownAmsDeviceIds.Clear();
                _everAttemptedWake.Clear();
                _autoClassicBleAssistUsed = false;
            }
            OnBatteryUpdated?.Invoke(this, null);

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

            await ResetBluetoothRadioAsync("解除舊配對後重置藍牙並啟動 BLE 廣播");
            string status = "🔗 已清除電腦舊配對！請在 iPhone 藍牙對電腦點「忘記此裝置」後重新配對";
            OnStatusMessage?.Invoke(this, status);
            return $"已解除 {unpairedCount}/{targets.Count} 個配對項目";
        }

        private async Task SetupBatteryServiceAsync(BluetoothLEDevice bleDev, CancellationToken token)
        {
            GattDeviceService? service = null;
            GattCharacteristic? batteryChar = null;

            try
            {
                if (_disposed || token.IsCancellationRequested) return;

                var servicesResult = await GattStepAsync(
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

                var charsResult = await GattStepAsync(
                    "查詢 BatteryLevel 特徵碼",
                    () => service.GetCharacteristicsForUuidAsync(BatteryLevelCharUuid, BluetoothCacheMode.Uncached),
                    token,
                    timeoutSeconds: 5.0);

                if (charsResult.Status != GattCommunicationStatus.Success)
                {
                    Logger.Log($"[Battery] 查詢 BatteryLevel 特徵碼失敗 ({charsResult.Status})");
                    return;
                }

                batteryChar = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == BatteryLevelCharUuid);
                if (batteryChar == null)
                {
                    Logger.Log("[Battery] 找不到 BatteryLevel (0x2A19) 特徵碼");
                    return;
                }

                if (batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                {
                    var readRes = await GattStepAsync(
                        "讀取初始手機電量",
                        () => batteryChar.ReadValueAsync(BluetoothCacheMode.Uncached),
                        token,
                        timeoutSeconds: 5.0);

                    if (readRes.Status == GattCommunicationStatus.Success)
                    {
                        UpdateBatteryFromBuffer(readRes.Value, "Read");
                    }
                    else
                    {
                        Logger.Log($"[Battery] 讀取初始電量失敗: {readRes.Status}");
                    }
                }

                if (batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                {
                    batteryChar.ValueChanged += BatteryChar_ValueChanged;
                    var cccdRes = await GattStepAsync(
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
                    _batteryService?.Dispose();

                    _batteryService = service;
                    _batteryChar = batteryChar;
                    service = null;
                    batteryChar = null;
                }
            }
            catch (OperationCanceledException)
            {
                // 連線已變更或中斷，安靜略過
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

        private void UpdateBatteryFromBuffer(IBuffer? buffer, string source)
        {
            if (buffer == null) return;
            byte[] data = buffer.ToArray();
            if (data.Length == 0) return;

            int level = Math.Clamp((int)data[0], 0, 100);
            lock (_stateLock)
            {
                _batteryLevel = level;
            }
            Logger.Log($"[Battery] 手機電量 ({source}): {level}%");
            OnBatteryUpdated?.Invoke(this, level);
        }

        public async Task RefreshBatteryAsync()
        {
            if (_disposed || !IsAmsConnected) return;

            GattCharacteristic? batteryChar;
            lock (_stateLock)
            {
                batteryChar = _batteryChar;
            }

            if (batteryChar == null ||
                !batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
            {
                return;
            }

            try
            {
                var res = await batteryChar.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (res.Status == GattCommunicationStatus.Success)
                {
                    UpdateBatteryFromBuffer(res.Value, "Poll");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Battery] 輪詢電量異常: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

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
            _peripheralGate.Dispose();
            _radioResetGate.Dispose();
            _blePairGate.Dispose();
        }
    }
}
