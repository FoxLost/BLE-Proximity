using System.Collections.ObjectModel;
using BLEProximity.Models;
using BLEProximity.Services;

namespace BLEProximity.Tests.Properties;

public class DeviceCollectionTests
{
    [Fact]
    public void Apply_CoalescesAddressAndUsesNewestTimestamp()
    {
        var devices = new ObservableCollection<ScannedDevice>();
        var batch = new ScannedDeviceBatch(devices);
        var newest = DateTime.UtcNow;

        batch.QueueSample("Newest", 1, "000000000001", -45, -46, newest);
        batch.QueueSample("Older", 1, "000000000001", -80, -81, newest.AddSeconds(-1));

        Assert.True(batch.Apply());
        var device = Assert.Single(devices);
        Assert.Equal("Newest", device.Name);
        Assert.Equal(-45, device.RawRssi);
        Assert.Equal(-46, device.SmoothedRssi);
        Assert.Equal(newest, device.LastSeen);
    }

    [Fact]
    public void Apply_IgnoresOlderSampleAlreadyDisplayed()
    {
        var shownAt = DateTime.UtcNow;
        var devices = new ObservableCollection<ScannedDevice>
        {
            new()
            {
                Name = "Current",
                BluetoothAddress = 7,
                MacAddress = "000000000007",
                RawRssi = -50,
                SmoothedRssi = -51,
                LastSeen = shownAt
            }
        };
        var batch = new ScannedDeviceBatch(devices);

        batch.QueueSample("Old", 7, "000000000007", -90, -91, shownAt.AddMilliseconds(-1));

        Assert.False(batch.Apply());
        Assert.Equal("Current", devices[0].Name);
        Assert.Equal(-50, devices[0].RawRssi);
        Assert.Equal(shownAt, devices[0].LastSeen);
    }

    [Fact]
    public void NameEnrichment_ChangesOnlyName()
    {
        var timestamp = DateTime.UtcNow;
        var devices = new ObservableCollection<ScannedDevice>();
        var batch = new ScannedDeviceBatch(devices);
        batch.QueueSample("Unknown", 2, "000000000002", -61, -62.5, timestamp);
        Assert.True(batch.Apply());

        batch.QueueName(2, "Keyboard");

        Assert.True(batch.Apply());
        Assert.Equal("Keyboard", devices[0].Name);
        Assert.Equal(-61, devices[0].RawRssi);
        Assert.Equal(-62.5, devices[0].SmoothedRssi);
        Assert.Equal(timestamp, devices[0].LastSeen);
    }

    [Fact]
    public void Apply_ReportsOneChangedBatchForManySamples()
    {
        var devices = new ObservableCollection<ScannedDevice>();
        var batch = new ScannedDeviceBatch(devices);
        var timestamp = DateTime.UtcNow;
        for (ulong address = 1; address <= 20; address++)
            batch.QueueSample("Device", address, address.ToString("X12"), -60, -60, timestamp);

        Assert.True(batch.Apply());
        Assert.False(batch.Apply());
        Assert.Equal(20, devices.Count);
    }

    [Fact]
    public void PendingState_IsBounded()
    {
        var batch = new ScannedDeviceBatch(new ObservableCollection<ScannedDevice>());
        for (ulong address = 1; address <= 10_000; address++)
            batch.QueueSample("Device", address, address.ToString("X12"), -60, -60, DateTime.UtcNow);

        Assert.InRange(batch.PendingCount, 1, 2048);
    }

    [Fact]
    public void RemoveStale_UsesIndexedProductionCollection()
    {
        var now = DateTime.UtcNow;
        var devices = new ObservableCollection<ScannedDevice>();
        var batch = new ScannedDeviceBatch(devices);
        batch.QueueSample("Stale", 1, "000000000001", -60, -60, now.AddSeconds(-61));
        batch.QueueSample("Fresh", 2, "000000000002", -60, -60, now.AddSeconds(-60));
        batch.Apply();

        Assert.True(batch.RemoveStale(now, TimeSpan.FromSeconds(60)));
        Assert.Equal(2UL, Assert.Single(devices).BluetoothAddress);
    }
}
