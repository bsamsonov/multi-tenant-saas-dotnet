namespace OneBiz.Gateway.Bff;

// Non-static only so it can be the log category: ILogger<BffLog>.
internal sealed partial class BffLog
{
    private BffLog()
    {
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Back-channel logout for sid {Sid}, session removed: {Removed}")]
    public static partial void BackchannelLogout(ILogger logger, string sid, bool removed);
}
