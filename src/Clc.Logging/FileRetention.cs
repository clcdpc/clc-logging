using System.Globalization;
using System.Runtime.InteropServices;
using NLog.Common;
using NLog.Layouts;
using NLog.Targets;

namespace Clc.Logging;

// NLog's native retention wildcard is wider than our daily filename convention.
internal sealed class FileRetention(string logsDirectory, string directory) : FileLifecycleHooks
{
    internal const string LockFileName = ".clc-logging-writer.lock";
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly HashSet<string> _openFiles = new(StringComparer.Ordinal);
    private readonly object _leaseLock = new();
    private readonly Dictionary<string, FileStream> _leases = new(StringComparer.FromComparison(PathComparison));
    private bool _closing;
    private int _activeWrites;
    private int _retentionDays;
    private int _originalArchiveLimit;
    private FileTarget? _startupReset;
    private bool _deleteOnStartup;

    public override void OnTargetInitialize(FileTarget target)
    {
        _closing = false;
        _retentionDays = target.MaxArchiveDays;
        _originalArchiveLimit = target.MaxArchiveFiles;
        _deleteOnStartup = target.DeleteOldFileOnStartup;
        _startupReset = _deleteOnStartup ? target : null;
        // Keep native wildcard cleanup disabled. Zero resets just the first output path.
        target.DeleteOldFileOnStartup = false;
        target.MaxArchiveDays = 0;
        target.MaxArchiveFiles = _deleteOnStartup ? 0 : -1;
    }

    public override void OnTargetClose(FileTarget target)
    {
        target.MaxArchiveDays = _retentionDays;
        target.MaxArchiveFiles = _originalArchiveLimit;
        target.DeleteOldFileOnStartup = _deleteOnStartup;
        _startupReset = null;
        lock (_leaseLock)
        {
            _closing = true;
            ReleaseIfClosed();
        }
    }

    public override Stream OnFileOpened(string filePath, Stream underlyingStream)
    {
        var reset = _startupReset is not null;
        if (_startupReset is { } target)
        {
            target.MaxArchiveFiles = -1;
            _startupReset = null;
        }
        var firstOpen = _openFiles.Add(filePath);
        if (firstOpen && Path.GetDirectoryName(filePath) == directory && IsOwned(Path.GetFileName(filePath), out _))
        {
            CleanArchives(reset);
        }
        return underlyingStream;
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
            Acquire(directory);
            _activeWrites++;
        }
    }

    private void Acquire(string destination)
    {
        if (_leases.ContainsKey(destination)) { return; }
        RejectLink(logsDirectory);
        if (destination != logsDirectory) { RejectLink(destination); }
        Directory.CreateDirectory(destination);
        var path = Path.Combine(destination, LockFileName);
        RejectLink(path);
        var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            if (OperatingSystem.IsWindows()) { lease.Lock(0, 1); }
            else if (Flock(lease.SafeFileHandle.DangerousGetHandle().ToInt32(), LockExclusive | LockNonBlocking) != 0)
            {
                throw new IOException("The conventional file writer is unavailable.");
            }
            _leases.Add(destination, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static void RejectLink(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("A managed logging path is a link.");
        }
    }

    // Check the rendered name before NLog can reset or open it. OnFileOpened is too late for either.
    internal Layout GuardFileName(Layout name) => new CheckedFileName(name, this);

    private sealed class CheckedFileName(Layout name, FileRetention owner) : Layout
    {
        public Layout Inner { get; } = name;
        protected override string GetFormattedMessage(NLog.LogEventInfo logEvent) => owner.CheckPath(Inner.Render(logEvent));
    }

    private string CheckPath(string path)
    {
        // NLog rewrites these characters even in literal Unix directory names. Empty paths invoke stderr fallback.
        if (path.Length == 0 || path.AsSpan().ContainsAny("\0\a\b\f\n\r\t\v\"|<>")) { return string.Empty; }
        if (_openFiles.Contains(path)) { return path; }
        var fullPath = Path.GetFullPath(path, AppContext.BaseDirectory);
        var destination = Path.GetDirectoryName(fullPath);
        var file = Path.GetFileName(fullPath);
        if (destination is null || file.Equals(LockFileName, StringComparison.OrdinalIgnoreCase) ||
            file.AsSpan().ContainsAny(Path.GetInvalidFileNameChars())) { return string.Empty; }
        if (directory != logsDirectory && destination != directory) { return string.Empty; }

        RejectLink(logsDirectory);
        if (destination != logsDirectory) { RejectLink(destination); }
        RejectLink(fullPath);
        // Legacy FileName overrides may address a worker's daily file. Protect it without
        // extending the root writer's cleanup to the child directory.
        if (directory == logsDirectory && logsDirectory.Equals(Path.GetDirectoryName(destination), PathComparison) &&
            IsOwned(file, out _, PathComparison))
        {
            lock (_leaseLock)
            {
                if (_activeWrites != 0) { Acquire(destination); }
            }
        }
        return fullPath;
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
        foreach (var lease in _leases.Values) { lease.Dispose(); }
        _leases.Clear();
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
            if (_openFiles.Contains(file.FullName) || !IsOwned(file.Name, out var date) ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) { continue; }
            if (!reset && date.DayNumber >= cutoff) { continue; }
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                InternalLogger.Warn(ex, "Could not delete log archive {0}", file.FullName);
            }
        }
    }

    private static bool IsOwned(string name, out DateOnly date, StringComparison comparison = StringComparison.Ordinal)
    {
        date = default;
        return name.Length == 14 && name.EndsWith(".log", comparison) &&
            DateOnly.TryParseExact(name.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
