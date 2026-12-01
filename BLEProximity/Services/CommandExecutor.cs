using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BLEProximity.Models;

namespace BLEProximity.Services;

public class CommandExecutor : ICommandExecutor
{
    private const int MaxExecutablePathLength = 260;
    private const int MaxArgumentsLength = 8191;
    private static readonly TimeSpan DefaultProcessTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _processTimeout;

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    public CommandExecutor()
        : this(DefaultProcessTimeout)
    {
    }

    internal CommandExecutor(TimeSpan processTimeout)
    {
        if (processTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processTimeout));
        _processTimeout = processTimeout;
    }

    public static string SubstitutePlaceholders(string arguments, DeviceContext context)
    {
        if (string.IsNullOrEmpty(arguments))
            return arguments;

        return arguments
            .Replace("{mac}", context.MacAddress, StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", context.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("{rssi}", context.SmoothedRssi.ToString("F1"), StringComparison.OrdinalIgnoreCase)
            .Replace("{timestamp}", context.Timestamp.ToString("o"), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<CommandExecutionResult> ExecuteAsync(
        string preset,
        CommandConfig config,
        DeviceContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(context);

        if (cancellationToken.IsCancellationRequested)
        {
            return new(CommandExecutionResultKind.Cancelled, "Command execution was cancelled.");
        }

        if (string.Equals(preset, "LockWorkstation", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return LockWorkStation()
                    ? new(CommandExecutionResultKind.Succeeded, "Workstation locked.")
                    : new(CommandExecutionResultKind.LockFailed, "Windows could not lock the workstation.");
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return new(CommandExecutionResultKind.LockFailed, "Workstation locking is not available on this system.");
            }
        }

        var executablePath = config.ExecutablePath?.Trim() ?? string.Empty;
        var arguments = config.Arguments ?? string.Empty;
        if (executablePath.Length == 0)
        {
            return new(CommandExecutionResultKind.InvalidConfiguration, "Choose an executable before running this command.");
        }
        if (executablePath.Length > MaxExecutablePathLength)
        {
            return new(CommandExecutionResultKind.InvalidConfiguration, "The executable path is too long.");
        }
        if (arguments.Length > MaxArgumentsLength)
        {
            return new(CommandExecutionResultKind.InvalidConfiguration, "The command arguments are too long.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = SubstitutePlaceholders(arguments, context),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return new(CommandExecutionResultKind.StartFailed, "The command could not be started.");
            }

            using var timeout = new CancellationTokenSource(_processTimeout);
            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            try
            {
                await process.WaitForExitAsync(waitCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                await WaitForCleanupAsync(process);

                return cancellationToken.IsCancellationRequested
                    ? new(CommandExecutionResultKind.Cancelled, "Command execution was cancelled.")
                    : new(CommandExecutionResultKind.TimedOut, "The command timed out and was stopped.");
            }

            return process.ExitCode == 0
                ? new(CommandExecutionResultKind.Succeeded, "Command completed successfully.")
                : new(CommandExecutionResultKind.NonZeroExit, $"The command exited with code {process.ExitCode}.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            return new(CommandExecutionResultKind.StartFailed, $"The command could not be started: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // The process may have exited between the timeout and cleanup.
        }
    }

    private static async Task WaitForCleanupAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // No process handle remains to wait on.
        }
    }
}
