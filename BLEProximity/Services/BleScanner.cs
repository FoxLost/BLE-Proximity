using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Threading;
using BLEProximity.Helpers;
using BLEProximity.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BLEProximity.Services;

public sealed class BleScanner : IBleScanner
{
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleDeviceThreshold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan UnknownNameTtl = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NameCacheTtl = TimeSpan.FromMinutes(30);
    private const int MaximumNameCacheEntries = 512;
    private const int MaximumPendingLookups = 512;

    private readonly IRssiSmoother _rssiSmoother;
    private readonly Dispatcher _dispatcher;
    private readonly Func<IBleAdvertisementWatcher> _createWatcher;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly ScannedDeviceBatch _deviceBatch;
    private readonly SemaphoreSlim _nameLookupSlots = new(4, 4);
    private readonly ConcurrentDictionary<ulong, byte> _pendingNameResolutions = new();
    private readonly ConcurrentDictionary<ulong, NameCacheEntry> _resolvedNames = new();

    private IBleAdvertisementWatcher? _watcher;
    private DispatcherTimer? _startupTimer;
    private long _startedAt;
    private string? _scannerIssue;
    private DispatcherTimer? _batchTimer;
    private DispatcherTimer? _cleanupTimer;
    private DispatcherTimer? _discoveryTimer;
    private DispatcherTimer? _retryTimer;
    private Dictionary<ulong, string> _trustedDeviceNames = new();
    private DateTimeOffset _discoveryDeadline;
    private TimeSpan? _requestedDiscoveryDuration;
    private long _session;
    private int _isScanning;
    private int _isDiscoveryActive;
    private bool _shouldRun;
    private bool _disposed;

    public BleScanner(
        IRssiSmoother rssiSmoother,
        Dispatcher dispatcher)
        : this(rssiSmoother, dispatcher, static () => new BleAdvertisementWatcher(), TimeProvider.System)
    {
    }

    internal BleScanner(IRssiSmoother rssiSmoother, Dispatcher dispatcher,
        Func<IBleAdvertisementWatcher> createWatcher, TimeProvider clock)
    {
        _rssiSmoother = rssiSmoother ?? throw new ArgumentNullException(nameof(rssiSmoother));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _createWatcher = createWatcher;
        _clock = clock;
        _deviceBatch = new ScannedDeviceBatch(ScannedDevices);
    }

    public ObservableCollection<ScannedDevice> ScannedDevices { get; } = new();
    public bool IsScanning => Volatile.Read(ref _isScanning) != 0;
    public bool IsDiscoveryActive => Volatile.Read(ref _isDiscoveryActive) != 0;
    public string? ScannerIssue => Volatile.Read(ref _scannerIssue);

    public TimeSpan DiscoveryTimeRemaining
    {
        get
        {
            lock (_gate)
            {
                var remaining = _discoveryDeadline - _clock.GetUtcNow();
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    public event EventHandler<BleAdvertisementReceivedEventArgs>? AdvertisementReceived;
    public event EventHandler? ScanningStateChanged;
    public event EventHandler? DevicesChanged;

    public void Start()
    {
        ThrowIfDisposed();
        lock (_gate)
            _shouldRun = true;

        RunOnDispatcher(StartCore);
    }

    public void Stop()
    {
        lock (_gate)
        {
            _shouldRun = false;
            _session++;
            _discoveryDeadline = default;
            _requestedDiscoveryDuration = null;
        }

        SetScanning(false);
        SetDiscoveryActive(false);
        _rssiSmoother.ResetAll();
        _deviceBatch.DiscardPending();
        RunOnDispatcher(StopCore);
    }

    public void StartDiscovery(TimeSpan duration)
    {
        ThrowIfDisposed();
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));

        lock (_gate)
        {
            _shouldRun = true;
            _discoveryDeadline = _clock.GetUtcNow() + duration;
            _requestedDiscoveryDuration = duration;
        }

        RunOnDispatcher(() =>
        {
            StartCore();
            ResumeDiscoveryIfRequested();
            if (!IsDiscoveryActive)
                ConfigureDiscoveryTimer();
        });
    }

    public void StopDiscovery()
    {
        lock (_gate)
        {
            _discoveryDeadline = default;
            _requestedDiscoveryDuration = null;
        }
        SetDiscoveryActive(false);
        RunOnDispatcher(() =>
        {
            _discoveryTimer?.Stop();
            _discoveryTimer = null;
        });
    }

    public void SetTrustedDevices(IEnumerable<TrustedDevice> trustedDevices)
    {
        ArgumentNullException.ThrowIfNull(trustedDevices);
        var names = new Dictionary<ulong, string>();
        foreach (var device in trustedDevices)
        {
            if (!TryParseBluetoothAddress(device.MacAddress, out var address) || names.ContainsKey(address))
                continue;
            names[address] = string.IsNullOrWhiteSpace(device.Name)
                ? BluetoothAddressFormatter.Format(address)
                : device.Name.Trim();
        }

        lock (_gate)
            _trustedDeviceNames = names;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
        RunOnDispatcher(() =>
        {
            if (_deviceBatch.Clear())
                DevicesChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void StartCore()
    {
        lock (_gate)
        {
            if (!_shouldRun || _disposed || _watcher is not null)
                return;
        }

        IBleAdvertisementWatcher? watcher = null;
        try
        {
            watcher = _createWatcher();
            watcher.Received += OnAdvertisementReceived;
            watcher.Stopped += OnWatcherStopped;

            bool shouldStart;
            lock (_gate)
            {
                shouldStart = _shouldRun && !_disposed;
                if (shouldStart)
                {
                    _watcher = watcher;
                    _session++;
                    _startedAt = _clock.GetTimestamp();
                }
            }
            if (!shouldStart)
            {
                CloseWatcher(watcher);
                return;
            }

            watcher.Start();
            CheckWatcherStart();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or
                                   UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            var issue = $"Cannot start Bluetooth scan (0x{ex.HResult:X8})";
            if (watcher is not null)
                HandleWatcherStopped(watcher, issue);
            else
                ReportScannerIssue(issue);
        }
    }

    internal void CheckWatcherStart()
    {
        IBleAdvertisementWatcher? watcher;
        lock (_gate)
            watcher = _watcher;
        if (watcher is null || IsScanning)
            return;

        BluetoothLEAdvertisementWatcherStatus status;
        try
        {
            status = watcher.Status;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            HandleWatcherStopped(watcher, $"Cannot read Bluetooth scan status (0x{ex.HResult:X8})");
            return;
        }
        switch (status)
        {
            case BluetoothLEAdvertisementWatcherStatus.Started:
                lock (_gate)
                {
                    if (!ReferenceEquals(_watcher, watcher) || !_shouldRun)
                        return;
                    Volatile.Write(ref _isScanning, 1);
                    Volatile.Write(ref _scannerIssue, null);
                }
                StopStartupTimer();
                StopRetryTimer();
                EnsureCollectionTimers();
                ResumeDiscoveryIfRequested();
                RaiseScanningStateChanged();
                break;
            case BluetoothLEAdvertisementWatcherStatus.Created:
                // Start() returns before some adapters transition to Started.
                if (_clock.GetElapsedTime(_startedAt) >= StartupTimeout)
                {
                    HandleWatcherStopped(watcher, "Bluetooth scanner did not finish starting");
                    return;
                }
                if (_startupTimer is null)
                {
                    _startupTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(100)
                    };
                    _startupTimer.Tick += (_, _) => CheckWatcherStart();
                    _startupTimer.Start();
                }
                break;
            default:
                HandleWatcherStopped(watcher, $"Bluetooth scanner status: {status}");
                break;
        }
    }

    private void StopStartupTimer()
    {
        _startupTimer?.Stop();
        _startupTimer = null;
    }

    private void ReportScannerIssue(string issue)
    {
        if (Interlocked.Exchange(ref _scannerIssue, issue) != issue)
            RaiseScanningStateChanged();
        ScheduleRetry();
    }

    private void StopCore()
    {
        StopRetryTimer();
        StopStartupTimer();
        _batchTimer?.Stop();
        _batchTimer = null;
        _cleanupTimer?.Stop();
        _cleanupTimer = null;
        _discoveryTimer?.Stop();
        _discoveryTimer = null;

        IBleAdvertisementWatcher? watcher;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
        }
        if (watcher is not null)
            CloseWatcher(watcher);
    }

    private void CloseWatcher(IBleAdvertisementWatcher watcher)
    {
        watcher.Received -= OnAdvertisementReceived;
        watcher.Stopped -= OnWatcherStopped;
        try
        {
            watcher.Dispose();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException)
        {
            // The adapter may already have disappeared.
        }
    }

    private void OnAdvertisementReceived(
        object? sender,
        BluetoothLEAdvertisementReceivedEventArgs args)
    {
        long session;
        var address = args.BluetoothAddress;
        var rawRssi = (double)args.RawSignalStrengthInDBm;
        if (rawRssi >= 0 || rawRssi <= -127)
            return;

        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher) || !IsScanning)
                return;
            _trustedDeviceNames.TryGetValue(address, out var trustedName);
            var discoveryActive = IsDiscoveryActive;
            if (trustedName is null && !discoveryActive)
                return;

            session = _session;
            var timestamp = args.Timestamp.UtcDateTime;
            var smoothedRssi = _rssiSmoother.Smooth(address, rawRssi);
            var macAddress = BluetoothAddressFormatter.Format(address);
            // Only the discovery surface needs the advertisement's display name.
            var advertisedName = discoveryActive
                ? NormalizeDeviceName(args.Advertisement.LocalName) ?? GetNameFromAdvertisementDataSections(args.Advertisement)
                : null;
            var cachedName = advertisedName is null && trustedName is null ? GetCachedName(address) : null;
            var deviceName = advertisedName ?? trustedName ?? cachedName ?? "Unknown";
            if (advertisedName is not null)
                CacheName(address, advertisedName);
            _deviceBatch.QueueSample(deviceName, address, macAddress, rawRssi, smoothedRssi, timestamp);

            // Publish before releasing the session gate; Stop cannot reset the session
            // and let a callback from the old watcher publish into a new one.
            if (trustedName is not null)
            {
                AdvertisementReceived?.Invoke(this, new BleAdvertisementReceivedEventArgs
                {
                    Name = trustedName,
                    BluetoothAddress = address,
                    MacAddress = macAddress,
                    RawRssi = rawRssi,
                    SmoothedRssi = smoothedRssi,
                    Timestamp = timestamp
                });
            }

            if (!discoveryActive || deviceName != "Unknown" || cachedName is not null)
                return;
        }
        _ = ResolveDeviceNameForDiscoveryAsync(address, session);
    }

    private async Task ResolveDeviceNameForDiscoveryAsync(ulong bluetoothAddress, long session)
    {
        if (_pendingNameResolutions.Count >= MaximumPendingLookups ||
            !_pendingNameResolutions.TryAdd(bluetoothAddress, 0))
        {
            return;
        }

        try
        {
            await _nameLookupSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrentDiscoverySession(session))
                    return;

                var deviceName = await ResolveNameFromDeviceInformationAsync(bluetoothAddress)
                    .ConfigureAwait(false);
                if (deviceName == null)
                {
                    try
                    {
                        using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
                        deviceName = NormalizeDeviceName(device?.Name)
                            ?? NormalizeDeviceName(device?.DeviceInformation?.Name)
                            ?? GetNameFromDeviceInformationProperties(device?.DeviceInformation);
                    }
                    catch
                    {
                        // Name enrichment is best effort.
                    }
                }

                lock (_gate)
                {
                    if (!_disposed && _shouldRun && session == _session && IsDiscoveryActive)
                    {
                        CacheName(bluetoothAddress, deviceName ?? "Unknown");
                        if (deviceName is not null)
                            _deviceBatch.QueueName(bluetoothAddress, deviceName);
                    }
                }
            }
            finally
            {
                _nameLookupSlots.Release();
            }
        }
        finally
        {
            _pendingNameResolutions.TryRemove(bluetoothAddress, out _);
        }
    }

    private bool IsCurrentDiscoverySession(long session)
    {
        lock (_gate)
            return !_disposed && _shouldRun && session == _session && IsDiscoveryActive;
    }

    private void OnWatcherStopped(object? sender, BluetoothError error)
    {
        if (sender is IBleAdvertisementWatcher watcher)
            HandleWatcherStopped(watcher, $"Bluetooth scan stopped: {error}");
    }

    private void HandleWatcherStopped(IBleAdvertisementWatcher sender, string issue)
    {
        long stoppedSession;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher))
                return;
            // Detach before notifying the UI; late callbacks cannot affect a new watcher.
            _watcher = null;
            stoppedSession = ++_session;
            Volatile.Write(ref _isScanning, 0);
            Volatile.Write(ref _isDiscoveryActive, 0);
            Volatile.Write(ref _scannerIssue, issue);
            _rssiSmoother.ResetAll();
            _deviceBatch.DiscardPending();
        }

        RunOnDispatcher(() =>
        {
            CloseWatcher(sender);
            lock (_gate)
            {
                if (stoppedSession != _session)
                    return;
            }
            StopStartupTimer();
            _batchTimer?.Stop();
            _batchTimer = null;
            _cleanupTimer?.Stop();
            _cleanupTimer = null;
            RaiseScanningStateChanged();
            ScheduleRetry();
        });
    }

    private void EnsureCollectionTimers()
    {
        _batchTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = BatchInterval
        };
        _batchTimer.Tick -= OnBatchTimerTick;
        _batchTimer.Tick += OnBatchTimerTick;
        _batchTimer.Start();

        _cleanupTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = CleanupInterval
        };
        _cleanupTimer.Tick -= OnCleanupTimerTick;
        _cleanupTimer.Tick += OnCleanupTimerTick;
        _cleanupTimer.Start();
    }

    private void OnBatchTimerTick(object? sender, EventArgs e)
    {
        if (_deviceBatch.Apply())
            DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCleanupTimerTick(object? sender, EventArgs e)
    {
        if (_deviceBatch.RemoveStale(DateTime.UtcNow, StaleDeviceThreshold))
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        PruneNameCache();
    }

    private void ScheduleRetry()
    {
        lock (_gate)
        {
            if (!_shouldRun || _disposed)
                return;
        }
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(ScheduleRetry);
            return;
        }

        _retryTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = RetryInterval
        };
        _retryTimer.Tick -= OnRetryTimerTick;
        _retryTimer.Tick += OnRetryTimerTick;
        _retryTimer.Start();
    }

    private void OnRetryTimerTick(object? sender, EventArgs e) => StartCore();

    private void StopRetryTimer()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
    }

    private void ConfigureDiscoveryTimer()
    {
        _discoveryTimer?.Stop();
        var remaining = DiscoveryTimeRemaining;
        if (remaining <= TimeSpan.Zero)
        {
            StopDiscovery();
            return;
        }

        _discoveryTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = remaining
        };
        _discoveryTimer.Tick += OnDiscoveryTimerTick;
        _discoveryTimer.Start();
    }

    private void OnDiscoveryTimerTick(object? sender, EventArgs e) => StopDiscovery();

    private void ResumeDiscoveryIfRequested()
    {
        lock (_gate)
        {
            if (!IsScanning || _discoveryDeadline <= _clock.GetUtcNow())
                return;
            if (_requestedDiscoveryDuration is { } duration)
            {
                _discoveryDeadline = _clock.GetUtcNow() + duration;
                _requestedDiscoveryDuration = null;
            }
            Volatile.Write(ref _isDiscoveryActive, 1);
        }
        ConfigureDiscoveryTimer();
    }

    private void SetScanning(bool value)
    {
        var changed = Interlocked.Exchange(ref _isScanning, value ? 1 : 0) != (value ? 1 : 0);
        if (changed)
            RaiseScanningStateChanged();
    }

    private void SetDiscoveryActive(bool value)
    {
        var changed = Interlocked.Exchange(ref _isDiscoveryActive, value ? 1 : 0) != (value ? 1 : 0);
        if (changed)
            RaiseScanningStateChanged();
    }

    private void RaiseScanningStateChanged()
    {
        if (_dispatcher.CheckAccess())
            ScanningStateChanged?.Invoke(this, EventArgs.Empty);
        else
            _dispatcher.InvokeAsync(() => ScanningStateChanged?.Invoke(this, EventArgs.Empty));
    }


    private string? GetCachedName(ulong address)
    {
        if (!_resolvedNames.TryGetValue(address, out var entry))
            return null;
        if (DateTime.UtcNow - entry.CachedAtUtc <= GetNameTtl(entry))
            return entry.Name;
        _resolvedNames.TryRemove(address, out _);
        return null;
    }

    private void CacheName(ulong address, string name)
    {
        if (_resolvedNames.Count >= MaximumNameCacheEntries && !_resolvedNames.ContainsKey(address))
            PruneNameCache(forceOne: true);
        if (_resolvedNames.Count < MaximumNameCacheEntries || _resolvedNames.ContainsKey(address))
            _resolvedNames[address] = new NameCacheEntry(name, DateTime.UtcNow);
    }

    private void PruneNameCache(bool forceOne = false)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in _resolvedNames)
        {
            if (now - entry.Value.CachedAtUtc > GetNameTtl(entry.Value))
                _resolvedNames.TryRemove(entry.Key, out _);
        }
        if (forceOne && _resolvedNames.Count >= MaximumNameCacheEntries)
        {
            var oldest = _resolvedNames.OrderBy(pair => pair.Value.CachedAtUtc).FirstOrDefault();
            if (!oldest.Equals(default(KeyValuePair<ulong, NameCacheEntry>)))
                _resolvedNames.TryRemove(oldest.Key, out _);
        }
    }

    private static TimeSpan GetNameTtl(NameCacheEntry entry) => entry.Name == "Unknown" ? UnknownNameTtl : NameCacheTtl;

    private static bool TryParseBluetoothAddress(string? value, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        Span<char> normalized = stackalloc char[12];
        var length = 0;
        foreach (var character in value)
        {
            if (character is ':' or '-' or ' ')
                continue;
            if (length >= normalized.Length || !Uri.IsHexDigit(character))
                return false;
            normalized[length++] = character;
        }
        return length == 12 &&
            ulong.TryParse(normalized, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
    }

    private static string? GetNameFromAdvertisementDataSections(BluetoothLEAdvertisement advertisement)
    {
        foreach (var section in advertisement.DataSections)
        {
            if (section.DataType is not (0x08 or 0x09))
                continue;
            var length = (int)section.Data.Length;
            if (length <= 0 || length > 248)
                continue;
            try
            {
                var bytes = new byte[length];
                using var reader = DataReader.FromBuffer(section.Data);
                reader.ReadBytes(bytes);
                var name = NormalizeDeviceName(Encoding.UTF8.GetString(bytes));
                if (name != null)
                    return name;
            }
            catch
            {
                // Ignore malformed advertisement data.
            }
        }
        return null;
    }

    private static async Task<string?> ResolveNameFromDeviceInformationAsync(ulong bluetoothAddress)
    {
        try
        {
            var selector = BluetoothLEDevice.GetDeviceSelectorFromBluetoothAddress(bluetoothAddress);
            var devices = await DeviceInformation.FindAllAsync(selector, DeviceNameProperties);
            foreach (var deviceInfo in devices)
            {
                var name = NormalizeDeviceName(deviceInfo.Name)
                    ?? GetNameFromDeviceInformationProperties(deviceInfo);
                if (name != null)
                    return name;
            }
        }
        catch
        {
            // Transient advertisements may not exist in the device database.
        }
        return null;
    }

    private static string? GetNameFromDeviceInformationProperties(DeviceInformation? deviceInformation)
    {
        if (deviceInformation == null)
            return null;
        foreach (var propertyName in DeviceNameProperties)
        {
            if (deviceInformation.Properties.TryGetValue(propertyName, out var value) &&
                NormalizeDeviceName(value as string) is { } name)
            {
                return name;
            }
        }
        return null;
    }

    private static string? NormalizeDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var trimmed = name.Trim('\0', ' ', '\t', '\r', '\n');
        return trimmed.Length == 0 ||
               trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Bluetooth ", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private void RunOnDispatcher(Action action)
    {
        if (_dispatcher.CheckAccess())
            action();
        else
            _dispatcher.InvokeAsync(action);
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(BleScanner));
        }
    }

    private static readonly string[] DeviceNameProperties =
    [
        "System.ItemNameDisplay",
        "System.Devices.FriendlyName",
        "System.Devices.Name"
    ];

    private sealed record NameCacheEntry(string Name, DateTime CachedAtUtc);
}
