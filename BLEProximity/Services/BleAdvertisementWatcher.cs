using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace BLEProximity.Services;

internal interface IBleAdvertisementWatcher : IDisposable
{
    BluetoothLEAdvertisementWatcherStatus Status { get; }
    event EventHandler<BluetoothLEAdvertisementReceivedEventArgs>? Received;
    event EventHandler<BluetoothError>? Stopped;
    void Start();
}

internal sealed class BleAdvertisementWatcher : IBleAdvertisementWatcher
{
    private readonly BluetoothLEAdvertisementWatcher _watcher = new()
    {
        ScanningMode = BluetoothLEScanningMode.Passive
    };

    public BleAdvertisementWatcher()
    {
        _watcher.Received += OnReceived;
        _watcher.Stopped += OnStopped;
    }

    public BluetoothLEAdvertisementWatcherStatus Status => _watcher.Status;
    public event EventHandler<BluetoothLEAdvertisementReceivedEventArgs>? Received;
    public event EventHandler<BluetoothError>? Stopped;

    public void Start() => _watcher.Start();

    public void Dispose()
    {
        _watcher.Received -= OnReceived;
        _watcher.Stopped -= OnStopped;
        _watcher.Stop();
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args) =>
        Received?.Invoke(this, args);

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args) =>
        Stopped?.Invoke(this, args.Error);
}
