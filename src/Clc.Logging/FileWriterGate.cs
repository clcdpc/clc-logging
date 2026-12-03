using NLog.Common;
using NLog.Targets.Wrappers;

namespace Clc.Logging;

// Gate writes before NLog's native FileTarget can open, roll, or clean any file.
internal sealed class FileWriterGate(FileRetention retention) : WrapperTargetBase
{
    protected override void Write(AsyncLogEventInfo logEvent)
    {
        retention.BeginWrite();
        try { WrappedTarget!.WriteAsyncLogEvent(logEvent); }
        finally { retention.EndWrite(); }
    }

    protected override void Write(IList<AsyncLogEventInfo> logEvents)
    {
        retention.BeginWrite();
        try { WrappedTarget!.WriteAsyncLogEvents(logEvents); }
        finally { retention.EndWrite(); }
    }
}
