using Clc.Configuration;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Layouts;
using NLog.Targets;
using NLog.Targets.Wrappers;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Filter = System.Func<string?, string?, Microsoft.Extensions.Logging.LogLevel, bool>;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Clc.Logging;

/// <summary>Owns one logging instance. Create before host construction; dispose after the host.</summary>
public sealed class ClcLogging : IDisposable
{
    private readonly LogFactory _factory = new() { AutoShutdown = false };
    private readonly Action<ClcLoggingOptions>? _configure;
    private readonly ConditionalWeakTable<Exception, object> _reportedExceptions = new();
    private readonly object _lifetime = new();
    private readonly StartupFilters _filters = new();
    private readonly LoggerFactory _startup;
    private StartupPolicy? _startupPolicy;
    private Func<LogLevel, bool?>? _startupTeardownPolicy;
    private bool _disposingHost;
    private TimeSpan _flushTimeout = TimeSpan.FromSeconds(5);
    private int _disposed;
    private int _registered;

    public string ApplicationName { get; }
    public string DirectoryPath { get; }
    /// <summary>Logs to this instance's NLog output. Existing references follow registration and host filter reloads.</summary>
    public ILogger Logger => _startup.CreateLogger("Clc.Logging.Startup");

    private ClcLogging(string applicationDataDirectory, Action<ClcLoggingOptions>? configure, bool callerOwned = true)
    {
        ApplicationName = Path.GetFileName(Path.TrimEndingDirectorySeparator(applicationDataDirectory));
        if (string.IsNullOrWhiteSpace(ApplicationName)) { throw new ArgumentException("An application data directory with a name is required.", nameof(applicationDataDirectory)); }
        DirectoryPath = Path.Combine(applicationDataDirectory, "Logs");
        _configure = configure;
        _startup = new LoggerFactory([], _filters);
        try
        {
            if (!callerOwned)
            {
                _factory.Configuration = new LoggingConfiguration(_factory);
                _startup.AddProvider(CreateProvider());
                return;
            }
            var options = ClcLoggingOptions.Read(null, configure);
            var filters = new LoggerFilterOptions { MinLevel = LogLevel.Information };
            options.ApplyOverrides(filters);
            ClcLoggingOptions.ApplyDefaults(filters);
            _filters.Update(filters);
            _factory.Configuration = PrepareTargets(options, bootstrap: true);
            _startup.AddProvider(CreateProvider());
            _flushTimeout = options.FlushTimeout;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Creates caller-owned stderr bootstrap logging.</summary>
    /// <remarks>The options callback runs now and again with configuration-derived settings at registration.</remarks>
    public static ClcLogging Create(string applicationDirectoryName, Action<ClcLoggingOptions>? configure = null) =>
        Create(ClcApplicationPaths.Resolve(applicationDirectoryName), configure);

    public static ClcLogging Create(ClcApplicationPaths paths, Action<ClcLoggingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new ClcLogging(paths.ApplicationDataDirectory, configure);
    }

    internal static ClcLogging CreateOwned(ClcApplicationPaths paths, Action<ClcLoggingOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new(paths.ApplicationDataDirectory, configure, callerOwned: false);
    }

    /// <summary>Uses an existing, absolute application data directory; its final segment is the application identity.</summary>
    public static ClcLogging CreateForDirectory(string applicationDataDirectory, Action<ClcLoggingOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDataDirectory);
        if (!Path.IsPathFullyQualified(applicationDataDirectory)) { throw new ArgumentException("The application data directory must be absolute.", nameof(applicationDataDirectory)); }
        return new ClcLogging(Path.GetFullPath(applicationDataDirectory), configure);
    }

    /// <summary>Writes a fatal failure once per exception object through the current NLog targets,
    /// bypassing Microsoft category, provider, and minimum-level filters, then flushes.</summary>
    public void LogFatal(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_reportedExceptions)
        {
            if (_reportedExceptions.TryGetValue(exception, out _)) { return; }
            _reportedExceptions.Add(exception, new object());
        }
        _factory.GetLogger("Clc.Logging.Startup").Fatal(exception, "Application startup or execution failed.");
        Flush();
    }

    /// <summary>Caller-controlled last resort: writes raw exception text without a custom layout or sanitization.</summary>
    public static void WriteStartupFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Console.Error.WriteLine("Clc.Logging: application startup failed before logging was available.");
        Console.Error.WriteLine(exception);
    }

    public void Flush()
    {
        if (Volatile.Read(ref _disposed) == 0) { _factory.Flush(_flushTimeout); }
    }

    internal void Register(IConfiguration configuration, Action<ClcLoggingOptions, LoggingConfiguration> register)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _registered, 1, 0) != 0)
        {
            throw new InvalidOperationException("This ClcLogging instance is already registered with a host.");
        }
        lock (_lifetime)
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                var options = ClcLoggingOptions.Read(configuration, _configure);
                register(options, PrepareTargets(options));
            }
            catch
            {
                Volatile.Write(ref _registered, 0);
                throw;
            }
        }
    }

    internal void ActivateCaller(LoggingConfiguration configuration, ClcLoggingOptions options, LoggerFilterOptions filters)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var bootstrap = _factory.Configuration;
        var previousFilters = _filters.CurrentValue;
        try
        {
            _filters.Update(filters);
            _factory.Configuration = configuration;
            _flushTimeout = options.FlushTimeout;
            _startupTeardownPolicy = options.StartupTeardownPolicy;
        }
        catch
        {
            _filters.Update(previousFilters);
            if (!ReferenceEquals(_factory.Configuration, bootstrap)) { _factory.Configuration = bootstrap; }
            throw;
        }
    }

    internal void ActivateOwned(LoggingConfiguration configuration, TimeSpan timeout)
    {
        try
        {
            _factory.Configuration = configuration;
            _flushTimeout = timeout;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void UpdateFilters(LoggerFilterOptions filters, bool rememberDecisions)
    {
        lock (_lifetime)
        {
            if (_disposed != 0) { return; }
            _ = Logger; // Validate native category selection on refresh even if the host cleared providers.
            StartupPolicy? policy = null;
            if (rememberDecisions && filters.Rules.Any(rule => rule.Filter is not null))
            {
                policy = new StartupPolicy(filters);
                var previous = _startupPolicy;
                var current = policy;
                filters = MapPredicates(filters, rule =>
                {
                    var key = PredicateRule.From(rule);
                    if (!current.Decisions.TryGetValue(key, out var allowed))
                    {
                        allowed = previous?.Decisions.GetValueOrDefault(key) ?? new bool[(int)LogLevel.None];
                        current.Decisions.Add(key, allowed);
                    }
                    return (provider, category, level) =>
                    {
                        try
                        {
                            var teardownDecision = _startupTeardownPolicy is { } teardown && Volatile.Read(ref _disposingHost)
                                ? teardown(level) : null;
                            var enabled = teardownDecision ?? key.Predicate(provider, category, level);
                            if ((uint)level < allowed.Length) { Volatile.Write(ref allowed[(int)level], enabled); }
                            return enabled;
                        }
                        catch (ObjectDisposedException) when (Volatile.Read(ref _disposingHost))
                        {
                            return (uint)level < allowed.Length && Volatile.Read(ref allowed[(int)level]);
                        }
                    };
                });
            }
            _filters.Update(filters);
            _startupPolicy = policy;
        }
    }

    internal void PrepareForHostDisposal()
    {
        lock (_lifetime)
        {
            if (_disposed != 0) { return; }
            Volatile.Write(ref _disposingHost, true);
            if (_startupTeardownPolicy is null && _startupPolicy is not null) { SampleDecisions(Logger); }
        }
    }

    internal void DetachHostFilters(bool samplePredicates)
    {
        lock (_lifetime)
        {
            if (_disposed != 0 || _startupPolicy is not { } policy) { return; }
            if (samplePredicates && !_disposingHost) { SampleDecisions(Logger); }
            var teardownDecisions = _disposingHost && _startupTeardownPolicy is { } teardown
                ? ReadTeardownDecisions(teardown) : null;
            _filters.Update(MapPredicates(policy.Options, rule =>
            {
                var decisions = policy.Decisions[PredicateRule.From(rule)];
                var saved = new bool[decisions.Length];
                for (var i = 0; i < saved.Length; i++)
                {
                    saved[i] = teardownDecisions?[i] ?? Volatile.Read(ref decisions[i]);
                }
                return (_, _, level) => (uint)level < saved.Length && saved[(int)level];
            }));
            _startupPolicy = null;
        }
    }

    private static bool?[] ReadTeardownDecisions(Func<LogLevel, bool?> teardown)
    {
        var decisions = new bool?[(int)LogLevel.None];
        for (var level = LogLevel.Trace; level < LogLevel.None; level++)
        {
            try { decisions[(int)level] = teardown(level); }
            catch (Exception) { /* Keep the last recorded decision if the teardown policy is unavailable. */ }
        }
        return decisions;
    }

    private static void SampleDecisions(ILogger startup)
    {
        for (var level = LogLevel.Trace; level < LogLevel.None; level++)
        {
            try { startup.IsEnabled(level); }
            catch (Exception) { /* Keep the last successful predicate result if a dependency is unavailable. */ }
        }
    }

    private sealed class StartupPolicy(LoggerFilterOptions options)
    {
        public LoggerFilterOptions Options { get; } = options;
        public Dictionary<PredicateRule, bool[]> Decisions { get; } = new();
    }

    private readonly record struct PredicateRule(string? Provider, string? Category, LogLevel? Level, Filter Predicate)
    {
        public static PredicateRule From(LoggerFilterRule rule) =>
            new(rule.ProviderName, rule.CategoryName, rule.LogLevel, rule.Filter!);
    }

    private static LoggerFilterOptions MapPredicates(LoggerFilterOptions policy, Func<LoggerFilterRule, Filter> map)
    {
        var copy = new LoggerFilterOptions { MinLevel = policy.MinLevel, CaptureScopes = policy.CaptureScopes };
        foreach (var rule in policy.Rules)
        {
            copy.Rules.Add(rule.Filter is null ? rule :
                new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel, map(rule)));
        }
        return copy;
    }

    internal NLogLoggerProvider CreateProvider() => new(new NLogProviderOptions
    {
        IncludeScopes = true,
        CaptureMessageTemplates = true,
        CaptureMessageProperties = true,
        CaptureEventId = EventIdCaptureType.EventId | EventIdCaptureType.EventName,
        IgnoreEmptyEventId = false,
        RemoveLoggerFactoryFilter = false,
        ShutdownOnDispose = false,
        AutoShutdown = false,
        RegisterServiceProvider = false,
        LoggingConfigurationSectionName = ""
    }, _factory);

    private LoggingConfiguration PrepareTargets(ClcLoggingOptions options, bool bootstrap = false)
    {
        var configuration = new LoggingConfiguration(_factory);
        var layout = options.Layout ?? new SimpleLayout(
            @"${date:universalTime=false:format=yyyy-MM-dd HH\:mm\:ss.fff zzz} [${level:uppercase=true}] ${logger} - ${message}${onexception:inner=${newline}${exception:format=tostring}}");
        var stderr = new ConsoleTarget("stderr")
        {
            Layout = layout,
            StdErr = true,
            DetectConsoleAvailable = false,
            ForceWriteLine = true,
            AutoFlush = true
        };
        configuration.AddTarget(stderr);
        Target target = stderr;
        if (!bootstrap && options.File.Enabled)
        {
            var file = new FileTarget(new FileRetention(DirectoryPath, ApplicationName))
            {
                Name = "file",
                FileName = ConventionalFileName(),
                Layout = layout,
                Encoding = new System.Text.UTF8Encoding(false),
                ArchiveAboveSize = options.File.MaxFileSizeBytes,
                ArchiveSuffixFormat = ".{0:000}",
                MaxArchiveDays = options.File.RetentionDays,
                MaxArchiveFiles = options.File.MaxArchiveFiles,
                ArchiveOldFileOnStartup = false,
                DeleteOldFileOnStartup = false,
                ReplaceFileContentsOnEachWrite = false,
                AutoFlush = true,
                CreateDirs = true,
                KeepFileOpen = true,
                OpenFileCacheSize = 1
            };
            configuration.AddTarget(file);
            var fallback = new FallbackGroupTarget("file-with-stderr-fallback") { ReturnToFirstOnSuccess = true };
            fallback.Targets.Add(file);
            fallback.Targets.Add(stderr);
            target = fallback;
        }
        configuration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        if (!bootstrap) { options.ConfigureNLog?.Invoke(configuration); }
        return configuration;
    }

    private Layout ConventionalFileName()
    {
        // NLog rewrites these characters even in literal Unix directory names. An empty rendered path invokes stderr fallback.
        if (DirectoryPath.AsSpan().ContainsAny("\0\a\b\f\n\r\t\v\"|<>")) { return Layout.FromMethod(_ => string.Empty); }
        return new CompoundLayout
        {
            Layouts = { Layout.FromLiteral(Path.Combine(DirectoryPath, ApplicationName + "-")), new SimpleLayout("${shortdate}.log") }
        };
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            try { _factory.Flush(_flushTimeout); }
            finally
            {
                _filters.Update(new LoggerFilterOptions { MinLevel = LogLevel.None });
                _startup.Dispose();
                _factory.Dispose();
            }
        }
    }

    // One instance-local LoggerFactory subscribes for its entire lifetime. Its cached
    // loggers are refreshed by Microsoft's own rule selector on each policy change.
    private sealed class StartupFilters : IOptionsMonitor<LoggerFilterOptions>
    {
        private Action<LoggerFilterOptions, string?>? _refresh;
        public LoggerFilterOptions CurrentValue { get; private set; } = new();
        public LoggerFilterOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<LoggerFilterOptions, string?> listener)
        {
            _refresh = listener;
            return null;
        }

        public void Update(LoggerFilterOptions filters)
        {
            _refresh?.Invoke(filters, Options.DefaultName);
            CurrentValue = filters;
        }
    }
}
