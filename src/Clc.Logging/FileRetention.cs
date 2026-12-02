using System.Globalization;
using NLog.Common;
using NLog.Targets;

namespace Clc.Logging;

// NLog rolls and writes the files. Its native retention wildcard is wider than our filename convention.
internal sealed class FileRetention(string directory, string applicationName) : FileLifecycleHooks
{
    private readonly string _prefix = applicationName + "-";
    private readonly HashSet<string> _openFiles = new(StringComparer.Ordinal);
    private int _retentionDays;
    private int _maxArchives;
    private FileTarget? _startupReset;
    private bool _deleteOnStartup;
    private bool _rollDailyInPlace;

    public override void OnTargetInitialize(FileTarget target)
    {
        _retentionDays = target.MaxArchiveDays;
        _maxArchives = target.MaxArchiveFiles;
        _deleteOnStartup = target.DeleteOldFileOnStartup;
        _startupReset = _deleteOnStartup ? target : null;
        // With a one-file cap, NLog keeps the daily name across size rollovers.
        _rollDailyInPlace = _maxArchives == 1 && target.ArchiveFileName is null;
        if (_rollDailyInPlace) { target.ArchiveFileName = target.FileName; }
        // With startup deletion disabled, NLog's zero-archive mode resets only the exact output path.
        target.DeleteOldFileOnStartup = false;
        target.MaxArchiveDays = 0;
        target.MaxArchiveFiles = _deleteOnStartup || _maxArchives == 0 ? 0 : -1;
    }

    public override void OnTargetClose(FileTarget target)
    {
        if (_rollDailyInPlace) { target.ArchiveFileName = null; }
        target.MaxArchiveDays = _retentionDays;
        target.MaxArchiveFiles = _maxArchives;
        target.DeleteOldFileOnStartup = _deleteOnStartup;
        _startupReset = null;
    }

    public override Stream OnFileOpened(string filePath, Stream underlyingStream)
    {
        var reset = _startupReset is not null;
        if (_startupReset is { } target)
        {
            target.MaxArchiveFiles = _maxArchives == 0 ? 0 : -1;
            _startupReset = null;
        }
        if (Path.GetDirectoryName(filePath) == directory && IsOwned(Path.GetFileName(filePath), out var date, out var sequence) && _openFiles.Add(filePath))
        {
            CleanArchives(reset, date, sequence);
        }
        return underlyingStream;
    }

    public override void OnFileClosed(string filePath) => _openFiles.Remove(filePath);

    private void CleanArchives(bool reset, DateOnly activeDate, int activeSequence)
    {
        var today = DateTime.Today;
        var sizeRollover = activeSequence > 0;
        var archives = new List<(FileInfo File, DateTime Created, DateOnly Date, int Sequence)>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            if (_openFiles.Contains(file.FullName) || !IsOwned(file.Name, out var date, out var sequence)) { continue; }
            if (_rollDailyInPlace && date == activeDate && sequence > 0) { sizeRollover = true; }
            var created = file.CreationTime;
            // Some Unix filesystems expose no usable birth time.
            if (!OperatingSystem.IsWindows() && created.Year < 1980) { created = file.LastWriteTime; }
            archives.Add((file, created.Date, date, sequence));
        }

        // A size rollover reserves one slot for the active file.
        var count = sizeRollover ? 1 : 0;
        foreach (var archive in archives.OrderByDescending(a => a.Created)
                     .ThenByDescending(a => a.Date).ThenByDescending(a => a.Sequence))
        {
            count++;
            var expired = _retentionDays > 0 && (today - archive.Created).Days > _retentionDays;
            if (!reset && !expired && (_maxArchives < 0 || count <= _maxArchives)) { continue; }
            try { archive.File.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                InternalLogger.Warn(ex, "Could not delete log archive {0}", archive.File.FullName);
            }
        }
    }

    private bool IsOwned(string name, out DateOnly date, out int sequence)
    {
        date = default;
        sequence = 0;
        if (!name.StartsWith(_prefix, StringComparison.Ordinal) || !name.EndsWith(".log", StringComparison.Ordinal)) { return false; }
        var parts = name[_prefix.Length..^4].Split('.');
        if (!DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) { return false; }
        return parts.Length == 1 || (parts.Length == 2 &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) &&
            sequence > 0 && parts[1] == sequence.ToString("000", CultureInfo.InvariantCulture));
    }
}
