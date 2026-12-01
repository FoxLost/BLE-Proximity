namespace BLEProximity.Services;

public enum CommandExecutionResultKind
{
    Succeeded,
    InvalidConfiguration,
    LockFailed,
    StartFailed,
    NonZeroExit,
    TimedOut,
    Cancelled
}

public sealed record CommandExecutionResult(CommandExecutionResultKind Kind, string Message)
{
    public bool IsSuccess => Kind == CommandExecutionResultKind.Succeeded;
}
