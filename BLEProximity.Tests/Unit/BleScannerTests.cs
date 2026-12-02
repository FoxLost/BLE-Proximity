using System.Windows.Threading;
using BLEProximity.Services;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace BLEProximity.Tests.Unit;

public class BleScannerTests
{
    [Fact]
    public void PendingStartupKeepsTheWatcherAndStartsAFullDiscoveryWindowWhenReady()
    {
        var clock = new ManualTimeProvider();
        var watcher = new TestWatcher();
        using var scanner = CreateScanner(clock, () => watcher);

        scanner.Start();
        scanner.StartDiscovery(TimeSpan.FromSeconds(20));
        clock.Advance(2);
        scanner.CheckWatcherStart();
        Assert.False(scanner.IsScanning);
        Assert.False(scanner.IsDiscoveryActive);
        Assert.Equal(TimeSpan.FromSeconds(18), scanner.DiscoveryTimeRemaining);
        Assert.Equal(0, watcher.CloseCount);

        watcher.Status = BluetoothLEAdvertisementWatcherStatus.Started;
        scanner.CheckWatcherStart();
        Assert.True(scanner.IsScanning);
        Assert.True(scanner.IsDiscoveryActive);
        Assert.Equal(TimeSpan.FromSeconds(20), scanner.DiscoveryTimeRemaining);
        Assert.Equal(1, watcher.StartCount);
    }

    [Fact]
    public void TimeoutClosesStuckWatcherAndTheNextAttemptResumesDiscovery()
    {
        var clock = new ManualTimeProvider();
        var stuck = new TestWatcher();
        var recovered = new TestWatcher { Status = BluetoothLEAdvertisementWatcherStatus.Started };
        var attempts = new Queue<TestWatcher>([stuck, recovered]);
        using var scanner = CreateScanner(clock, () => attempts.Dequeue());

        scanner.StartDiscovery(TimeSpan.FromSeconds(20));
        clock.Advance(3);
        scanner.CheckWatcherStart();
        Assert.Equal(1, stuck.CloseCount);
        Assert.False(scanner.IsScanning);
        Assert.Contains("did not finish starting", scanner.ScannerIssue);

        scanner.Start();
        Assert.True(scanner.IsScanning);
        Assert.True(scanner.IsDiscoveryActive);
        Assert.Null(scanner.ScannerIssue);
    }

    [Fact]
    public void CancelDuringStartupDoesNotEnableDiscoveryWhenTheWatcherFinallyStarts()
    {
        var clock = new ManualTimeProvider();
        var watcher = new TestWatcher();
        using var scanner = CreateScanner(clock, () => watcher);

        scanner.StartDiscovery(TimeSpan.FromSeconds(20));
        scanner.StopDiscovery();
        watcher.Status = BluetoothLEAdvertisementWatcherStatus.Started;
        scanner.CheckWatcherStart();

        Assert.True(scanner.IsScanning);
        Assert.False(scanner.IsDiscoveryActive);
        Assert.Equal(TimeSpan.Zero, scanner.DiscoveryTimeRemaining);
    }

    [Fact]
    public void WatcherAbortExposesWinRtErrorAndDisablesMonitoring()
    {
        var watcher = new TestWatcher { Status = BluetoothLEAdvertisementWatcherStatus.Started };
        using var scanner = CreateScanner(new ManualTimeProvider(), () => watcher);
        scanner.StartDiscovery(TimeSpan.FromSeconds(20));

        watcher.Abort(BluetoothError.RadioNotAvailable);

        Assert.False(scanner.IsScanning);
        Assert.False(scanner.IsDiscoveryActive);
        Assert.Contains(nameof(BluetoothError.RadioNotAvailable), scanner.ScannerIssue);
        Assert.Equal(1, watcher.CloseCount);
    }

    private static BleScanner CreateScanner(ManualTimeProvider clock, Func<IBleAdvertisementWatcher> create) =>
        new(new RssiSmoother(), Dispatcher.CurrentDispatcher, create, clock);

    private sealed class TestWatcher : IBleAdvertisementWatcher
    {
        public BluetoothLEAdvertisementWatcherStatus Status { get; set; }
        public int StartCount { get; private set; }
        public int CloseCount { get; private set; }
        public event EventHandler<BluetoothLEAdvertisementReceivedEventArgs>? Received { add { } remove { } }
        public event EventHandler<BluetoothError>? Stopped;

        public void Start() => StartCount++;
        public void Dispose() => CloseCount++;
        public void Abort(BluetoothError error)
        {
            Status = BluetoothLEAdvertisementWatcherStatus.Aborted;
            Stopped?.Invoke(this, error);
        }
    }
}
