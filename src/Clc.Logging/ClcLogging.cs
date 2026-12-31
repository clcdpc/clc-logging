using Clc.Configuration;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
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
    internal const string StartupCategory = "Clc.Logging.Startup";
    private static readonly Filter Deny = static (_, _, _) => false;
    private readonly LogFactory _factory = new() { AutoShutdown = false };
    private readonly Action<ClcLoggingOptions>? _configure;
    private readonly string _logsDirectory;
    private readonly ConditionalWeakTable<Exception, object> _reportedExceptions = new();
    private readonly object _lifetime = new();
    private readonly LocalFilterOptions _filters = new();
    private readonly LoggerFactory _startup;
    private StartupPolicy? _startupPolicy;
    private Func<LogLevel, bool?>? _startupTeardownPolicy;
    private bool _disposingHost;
    private bool _hostDetached;
    private long _decisionRevision;
    private TimeSpan _flushTimeout = TimeSpan.FromSeconds(5);
    private int _disposed;
    private int _registered;

    public string ApplicationName { get; }
    /// <summary>The conventional output directory selected by the current options.</summary>
    public string DirectoryPath { get; private set; }
    /// <summary>Logs to this instance's NLog output. Existing references follow registration and host filter reloads.</summary>
    /// <remarks>Caller-owned logging retains the host's static policy and applicable predicate decisions after host disposal.</remarks>
    public ILogger Logger => _startup.CreateLogger(StartupCategory);

    private ClcLogging(string applicationDataDirectory, Action<ClcLoggingOptions>? configure, bool callerOwned = true)
    {
        ApplicationName = Path.GetFileName(Path.TrimEndingDirectorySeparator(applicationDataDirectory));
        if (string.IsNullOrWhiteSpace(ApplicationName)) { throw new ArgumentException("An application data directory with a name is required.", nameof(applicationDataDirectory)); }
        _logsDirectory = Path.Combine(applicationDataDirectory, "Logs");
        DirectoryPath = _logsDirectory;
        _configure = configure;
        _startup = new LoggerFactory([], _filters);
        var startupProvider = CreateProvider();
        try
        {
            _startup.AddProvider(startupProvider);
            if (callerOwned)
            {
                var options = ClcLoggingOptions.Read(null, configure);
                DirectoryPath = OutputDirectory(options);
                var filters = new LoggerFilterOptions { MinLevel = LogLevel.Information };
                options.ApplyOverrides(filters);
                ClcLoggingOptions.ApplyDefaults(filters);
                _filters.Update(filters);
                _factory.Configuration = PrepareTargets(options, bootstrap: true);
                _flushTimeout = options.FlushTimeout;
            }
            else { _factory.Configuration = new LoggingConfiguration(_factory); }
            // Cache the provider logger before publishing any reloadable filters.
            _ = Logger;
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
        _factory.GetLogger(StartupCategory).Fatal(exception, "Application startup or execution failed.");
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
        var previousDirectory = DirectoryPath;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var options = ClcLoggingOptions.Read(configuration, _configure);
            DirectoryPath = OutputDirectory(options);
            register(options, PrepareTargets(options));
        }
        catch
        {
            DirectoryPath = previousDirectory;
            Volatile.Write(ref _registered, 0);
            throw;
        }
    }

    internal void ActivateCaller(LoggingConfiguration configuration, ClcLoggingOptions options, LoggerFilterOptions filters)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var bootstrap = _factory.Configuration;
        var previousFilters = _filters.CurrentValue;
        try
        {
            lock (_lifetime)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _filters.Update(filters);
            }
            _factory.Configuration = configuration;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _flushTimeout = options.FlushTimeout;
            _startupTeardownPolicy = options.StartupTeardownPolicy;
        }
        catch
        {
            lock (_lifetime)
            {
                if (_disposed == 0) { _filters.Update(previousFilters); }
            }
            if (!ReferenceEquals(_factory.Configuration, bootstrap)) { _factory.Configuration = bootstrap; }
            if (Volatile.Read(ref _disposed) != 0) { _factory.Configuration = null; }
            throw;
        }
    }

    internal void ActivateOwned(LoggingConfiguration configuration, TimeSpan timeout)
    {
        _factory.Configuration = configuration;
        _flushTimeout = timeout;
    }

    internal void UpdateFilters(LoggerFilterOptions filters, bool rememberDecisions)
    {
        var hasPredicates = rememberDecisions && filters.Rules.Any(rule => rule.Filter is not null);
        var selected = hasPredicates ? SelectStartupPredicate(filters) : null;
        lock (_lifetime)
        {
            if (_disposed != 0 || _hostDetached) { return; }
            StartupPolicy? policy = null;
            if (hasPredicates)
            {
                var replacement = Deny;
                if (selected is { Filter: { } predicate })
                {
                    var allowed = _startupPolicy is { } previous && SameRule(previous.Rule, selected)
                        ? previous.Decisions : new PredicateDecision[(int)LogLevel.None];
                    policy = new StartupPolicy(filters, selected, allowed);
                    replacement = (provider, category, level) =>
                    {
                        try
                        {
                            var teardownDecision = Volatile.Read(ref _disposingHost) ? _startupTeardownPolicy?.Invoke(level) : null;
                            var enabled = teardownDecision ?? predicate(provider, category, level);
                            lock (_lifetime)
                            {
                                if ((uint)level < allowed.Length)
                                {
                                    allowed[(int)level] = new PredicateDecision(enabled, ++_decisionRevision);
                                }
                            }
                            return enabled;
                        }
                        catch (ObjectDisposedException) when (Volatile.Read(ref _disposingHost))
                        {
                            lock (_lifetime) { return (uint)level < allowed.Length && allowed[(int)level].Enabled; }
                        }
                    };
                }
                filters = MapPredicates(filters, rule => ReferenceEquals(rule, selected) ? replacement : Deny);
            }
            _filters.Update(filters);
            _startupPolicy = policy;
        }
    }

    // Marker predicates let Microsoft's selector identify the rule without calling application code.
    private static LoggerFilterRule? SelectStartupPredicate(LoggerFilterOptions filters)
    {
        LoggerFilterRule? selected = null;
        var markers = new LoggerFilterOptions { MinLevel = LogLevel.None, CaptureScopes = false };
        foreach (var rule in filters.Rules)
        {
            markers.Rules.Add(new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel, (_, _, _) =>
            {
                selected = rule;
                return false;
            }));
        }

        // Select against an empty factory so this path never runs application NLog configuration.
        using var factory = new LogFactory { AutoShutdown = false };
        factory.Configuration = new LoggingConfiguration(factory);
        using var provider = CreateProvider(factory);
        using var selector = new LoggerFactory([provider], markers);
        _ = selector.CreateLogger(StartupCategory).IsEnabled(LogLevel.Critical);
        return selected?.Filter is not null ? selected : null;
    }

    private static bool SameRule(LoggerFilterRule first, LoggerFilterRule second) =>
        first.ProviderName == second.ProviderName && first.CategoryName == second.CategoryName &&
        first.LogLevel == second.LogLevel && first.Filter == second.Filter;

    internal void PrepareForHostDisposal()
    {
        StartupPolicy? policy;
        lock (_lifetime)
        {
            if (_disposed != 0) { return; }
            Volatile.Write(ref _disposingHost, true);
            policy = _startupTeardownPolicy is null ? _startupPolicy : null;
        }
        if (policy is null) { return; }

        // Sample only the native-selected rule, without going through a logger that can switch policies mid-sample.
        var sampled = ReadDecisions(level => policy.Rule.LogLevel is { } minimum && level < minimum
            ? null : policy.Rule.Filter!(typeof(NLogLoggerProvider).FullName, StartupCategory, level));
        lock (_lifetime)
        {
            if (_disposed == 0 && !_hostDetached && ReferenceEquals(policy, _startupPolicy))
            {
                for (var i = 0; i < sampled.Length; i++)
                {
                    if (sampled[i] is { } decision && policy.Decisions[i].Revision <= decision.Revision)
                    {
                        policy.Decisions[i] = new PredicateDecision(decision.Enabled, ++_decisionRevision);
                    }
                }
            }
        }
    }

    internal void DetachHostFilters()
    {
        StartupPolicy? sampled;
        lock (_lifetime)
        {
            sampled = _disposed == 0 && _disposingHost && !_hostDetached ? _startupPolicy : null;
        }
        var decisions = sampled is not null && _startupTeardownPolicy is { } teardown ? ReadDecisions(teardown) : null;
        lock (_lifetime)
        {
            _hostDetached = true;
            if (_disposed != 0 || _startupPolicy is not { } policy) { return; }
            if (!ReferenceEquals(sampled, policy)) { decisions = null; }
            var saved = new bool[policy.Decisions.Length];
            for (var i = 0; i < saved.Length; i++)
            {
                var recorded = policy.Decisions[i];
                saved[i] = decisions?[i] is { } decision && recorded.Revision <= decision.Revision
                    ? decision.Enabled : recorded.Enabled;
            }
            Filter frozen = (_, _, level) => (uint)level < saved.Length && saved[(int)level];
            _filters.Update(MapPredicates(policy.Options, rule => ReferenceEquals(rule, policy.Rule) ? frozen : Deny));
            _startupPolicy = null;
        }
    }

    private PredicateDecision?[] ReadDecisions(Func<LogLevel, bool?> decide)
    {
        var decisions = new PredicateDecision?[(int)LogLevel.None];
        for (var level = LogLevel.Trace; level < LogLevel.None; level++)
        {
            long revision;
            lock (_lifetime) { revision = _decisionRevision; }
            try
            {
                if (decide(level) is { } enabled)
                {
                    decisions[(int)level] = new PredicateDecision(enabled, revision);
                }
            }
            catch (Exception) { /* Keep the last recorded decision if a dependency is unavailable. */ }
        }
        return decisions;
    }

    private readonly record struct PredicateDecision(bool Enabled, long Revision);
    private sealed record StartupPolicy(LoggerFilterOptions Options, LoggerFilterRule Rule, PredicateDecision[] Decisions);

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

    internal NLogLoggerProvider CreateHostProvider(HostProviderPolicy policy) => new HostNLogProvider(ProviderOptions(), _factory, policy);

    private NLogLoggerProvider CreateProvider() => CreateProvider(_factory);

    private static NLogLoggerProvider CreateProvider(LogFactory factory) => new(ProviderOptions(), factory);

    [ProviderAlias(nameof(HostNLogProvider))]
    internal sealed class HostNLogProvider(NLogProviderOptions options, LogFactory factory, HostProviderPolicy policy)
        : NLogLoggerProvider(options, factory), ILoggerProvider
    {
        ILogger ILoggerProvider.CreateLogger(string categoryName) => new ScopedLogger(base.CreateLogger(categoryName), policy, categoryName);

        private sealed class ScopedLogger(ILogger logger, HostProviderPolicy policy, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
                policy.GetNLogLogger(category)?.BeginScope(state);
            public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => logger.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private static NLogProviderOptions ProviderOptions() => new()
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
    };

    private string OutputDirectory(ClcLoggingOptions options) =>
        options.File.Subdirectory is { } name ? Path.Combine(_logsDirectory, name) : _logsDirectory;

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
        FileTarget? file = null;
        FileRetention? retention = null;
        if (!bootstrap && options.File.Enabled)
        {
            retention = new FileRetention(_logsDirectory, DirectoryPath);
            file = new FileTarget(retention)
            {
                Name = "file",
                FileName = ConventionalFileName(),
                Layout = layout,
                Encoding = new System.Text.UTF8Encoding(false),
                MaxArchiveDays = options.File.RetentionDays,
                ArchiveOldFileOnStartup = false,
                DeleteOldFileOnStartup = false,
                ReplaceFileContentsOnEachWrite = false,
                AutoFlush = true,
                CreateDirs = true,
                KeepFileOpen = true,
                OpenFileCacheSize = 1
            };
            configuration.AddTarget(file);
            var writer = new FileWriterGate(retention) { WrappedTarget = file };
            var fallback = new FallbackGroupTarget("file-with-stderr-fallback") { ReturnToFirstOnSuccess = true };
            fallback.Targets.Add(writer);
            fallback.Targets.Add(stderr);
            target = fallback;
        }
        configuration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        if (!bootstrap) { options.ConfigureNLog?.Invoke(configuration); }
        if (file is not null)
        {
            file.FileName = retention!.GuardFileName(file.FileName);
            foreach (var rule in configuration.LoggingRules)
            {
                for (var i = 0; i < rule.Targets.Count; i++)
                {
                    if (ReferenceEquals(rule.Targets[i], file)) { rule.Targets[i] = target; }
                }
            }
        }
        return configuration;
    }

    private Layout ConventionalFileName()
    {
        return new CompoundLayout
        {
            Layouts = { Layout.FromLiteral(DirectoryPath + Path.DirectorySeparatorChar), new SimpleLayout("${shortdate}.log") }
        };
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            _filters.Update(new LoggerFilterOptions { MinLevel = LogLevel.None });
            _startupPolicy = null;
        }
        try { _factory.Flush(_flushTimeout); }
        finally
        {
            _startup.Dispose();
            _factory.Dispose();
        }
    }

}
