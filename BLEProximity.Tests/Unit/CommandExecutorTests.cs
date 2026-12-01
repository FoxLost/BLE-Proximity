using System.IO;
using BLEProximity.Models;
using BLEProximity.Services;

namespace BLEProximity.Tests.Unit;

public class CommandExecutorTests
{
    private static readonly DeviceContext Context = new()
    {
        MacAddress = "AABBCCDDEEFF",
        Name = "Phone",
        SmoothedRssi = -72.5,
        Timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
    };

    [Fact]
    public async Task ExecuteAsync_BlankExecutableDoesNotFallBackToLocking()
    {
        var result = await new CommandExecutor().ExecuteAsync(
            "CustomScript",
            new CommandConfig("", ""),
            Context,
            CancellationToken.None);

        Assert.Equal(CommandExecutionResultKind.InvalidConfiguration, result.Kind);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task ExecuteAsync_FailedStartReturnsTypedResult()
    {
        var result = await new CommandExecutor().ExecuteAsync(
            "CustomScript",
            new CommandConfig(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe"), ""),
            Context,
            CancellationToken.None);

        Assert.Equal(CommandExecutionResultKind.StartFailed, result.Kind);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public async Task ExecuteAsync_NonZeroExitIsNotReportedAsSuccess()
    {
        var result = await new CommandExecutor().ExecuteAsync(
            "CustomScript",
            new CommandConfig("cmd.exe", "/d /c \"exit 7\""),
            Context,
            CancellationToken.None);

        Assert.Equal(CommandExecutionResultKind.NonZeroExit, result.Kind);
        Assert.Contains("7", result.Message);
    }

    [Fact]
    public async Task ExecuteAsync_TimeoutIsDifferentiatedFromCancellation()
    {
        var command = new CommandConfig("cmd.exe", "/d /c \"ping 127.0.0.1 -n 6 > nul\"");
        var timedOut = await new CommandExecutor(TimeSpan.FromMilliseconds(50)).ExecuteAsync(
            "CustomScript",
            command,
            Context,
            CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await new CommandExecutor().ExecuteAsync(
            "CustomScript",
            command,
            Context,
            cancellation.Token);

        Assert.Equal(CommandExecutionResultKind.TimedOut, timedOut.Kind);
        Assert.Equal(CommandExecutionResultKind.Cancelled, cancelled.Kind);
    }
}
