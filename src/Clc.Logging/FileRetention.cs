using System.Globalization;
using System.Runtime.InteropServices;
using NLog.Common;
using NLog.Targets;

namespace Clc.Logging;

// NLog's native retention wildcard is wider than our daily filename convention.
internal sealed class FileRetention(string directory) : FileLifecycleHooks
{
    internal const string LockFileName = ".clc-logging-writer.lock";
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private readonly HashSet<string> _openFiles = new(StringComparer.Ordinal);
    private readonly object _leaseLock = new();
    private FileStream? _lease;
    private bool _closing;
    private int _activeWrites;
    private int _retentionDays;
    private (FileTarget Target, int OriginalLimit)? _startupReset;
    private bool _deleteOnStartup;

    public override void OnTargetInitialize(FileTarget target)
    {
        _closing = false;
        _retentionDays = target.MaxArchiveDays;
        target.MaxArchiveDays = 0;
        _deleteOnStartup = target.DeleteOldFileOnStartup;
        if (_deleteOnStartup)
        {
            // Use NLog's exact-path reset for the first open instead of its startup wildcard.
            _startupReset = (target, target.MaxArchiveFiles);
            target.DeleteOldFileOnStartup = false;
            target.MaxArchiveFiles = 0;
        }
    }

    public override void OnTargetClose(FileTarget target)
    {
        target.MaxArchiveDays = _retentionDays;
        FinishStartupReset();
        target.DeleteOldFileOnStartup = _deleteOnStartup;
        lock (_leaseLock)
        {
            _closing = true;
            ReleaseIfClosed();
        }
    }

    public override Stream OnFileOpened(string filePath, Stream underlyingStream)
    {
        var reset = FinishStartupReset();
        var firstOpen = _openFiles.Add(filePath);
        if (firstOpen && Path.GetDirectoryName(filePath) == directory && IsOwned(Path.GetFileName(filePath), out _))
        {
            CleanArchives(reset);
        }
        return underlyingStream;
    }

    private bool FinishStartupReset()
    {
        if (_startupReset is not { } reset) { return false; }
        reset.Target.MaxArchiveFiles = reset.OriginalLimit;
        _startupReset = null;
        return true;
    }

    public override void OnFileClosed(string filePath)
    {
        lock (_leaseLock)
        {
            _openFiles.Remove(filePath);
            ReleaseIfClosed();
        }
    }

    internal void BeginWrite()
    {
        lock (_leaseLock)
        {
            if (_lease is null)
            {
                Directory.CreateDirectory(directory);
                var lease = new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.ReadWrite);
                try
                {
                    if (OperatingSystem.IsWindows()) { lease.Lock(0, 1); }
                    else if (Flock(lease.SafeFileHandle.DangerousGetHandle().ToInt32(), LockExclusive | LockNonBlocking) != 0)
                    {
                        throw new IOException("The conventional file writer is unavailable.");
                    }
                    _lease = lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
            _activeWrites++;
        }
    }

    internal void EndWrite()
    {
        lock (_leaseLock)
        {
            _activeWrites--;
            ReleaseIfClosed();
        }
    }

    private void ReleaseIfClosed()
    {
        if (!_closing || _activeWrites != 0 || _openFiles.Count != 0) { return; }
        var lease = _lease;
        _lease = null;
        lease?.Dispose();
    }

    // Unix flock is tied to this open file description; FileStream.Lock uses process-wide fcntl locks there.
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int handle, int operation);

    private void CleanArchives(bool reset)
    {
        if (!reset && _retentionDays <= 0) { return; }
        var cutoff = DateOnly.FromDateTime(DateTime.Today).DayNumber - _retentionDays;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            if (_openFiles.Contains(file.FullName) || !IsOwned(file.Name, out var date)) { continue; }
            if (!reset && date.DayNumber >= cutoff) { continue; }
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                InternalLogger.Warn(ex, "Could not delete log archive {0}", file.FullName);
            }
        }
    }

    private static bool IsOwned(string name, out DateOnly date)
    {
        date = default;
        return name.Length == 14 && name.EndsWith(".log", StringComparison.Ordinal) &&
            DateOnly.TryParseExact(name.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
