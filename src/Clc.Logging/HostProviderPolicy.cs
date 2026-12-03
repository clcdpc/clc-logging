using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using NullLogger = Microsoft.Extensions.Logging.Abstractions.NullLogger;

namespace Clc.Logging;

// Policy selectors have no application providers. Their results do not depend on the host factory's refresh lock.
internal sealed class HostProviderPolicy
{
    private static readonly string NLogProviderName = typeof(ClcLogging.HostNLogProvider).FullName!;
    private const string NLogProviderAlias = nameof(ClcLogging.HostNLogProvider);
    private const string ScopedProviderAlias = nameof(ScopedRetainedProvider);
    private static readonly string ScopedProviderName = typeof(ScopedRetainedProvider).FullName!;
    private static readonly string ExternalProviderName = typeof(ScopedExternalProvider).FullName!;
    private readonly LocalFilterOptions _nlogOptions = new();
    private LogFactory? _sink;
    private LoggerFactory? _nlogSelector;
    private RetainedPolicy? _retainedPolicy;
    private LoggerFilterOptions? _appliedHostOptions;
    private readonly ConcurrentDictionary<string, ImmutableHashSet<string?>> _providerAliases = new(StringComparer.Ordinal);
    private bool _usesExternalScopes;

    public ILoggerProvider PrepareProvider(ILoggerProvider provider, bool owned)
    {
        if (provider is ClcLogging.HostNLogProvider) { return provider; }

        var type = provider.GetType();
        var name = type.FullName!;
        var alias = GetProviderAlias(type);
        // Validate the active policy before the native factory takes ownership of a new provider.
        Volatile.Read(ref _retainedPolicy)?.GetLogger(name, alias, ClcLogging.StartupCategory);
        _providerAliases.AddOrUpdate(name, ImmutableHashSet.Create<string?>(alias), (_, aliases) => aliases.Add(alias));

        if (provider is ISupportExternalScope external)
        {
            Volatile.Write(ref _usesExternalScopes, true);
            return new ScopedExternalProvider(this, provider, name, alias, owned, external);
        }
        return new ScopedRetainedProvider(this, provider, name, alias, owned);
    }

    private static string? GetProviderAlias(Type providerType)
    {
        // Match Microsoft's metadata lookup without calling application attribute constructors.
        var metadata = providerType.CustomAttributes.FirstOrDefault(attribute =>
            attribute.AttributeType.FullName == typeof(ProviderAliasAttribute).FullName &&
            attribute.ConstructorArguments.Count > 0);
        var alias = metadata?.ConstructorArguments[0].Value?.ToString();
        return string.IsNullOrEmpty(alias) ? null : alias;
    }

    public IExternalScopeProvider PrepareExternalScopes(IOptions<LoggerFactoryOptions>? options, IExternalScopeProvider? scopes)
    {
        if (scopes is not null)
        {
            Volatile.Write(ref _usesExternalScopes, true);
        }
        else
        {
            // Ask the native factory for its default so ActivityTrackingOptions still apply,
            // including when the first external-scope provider is added after Build.
            var probe = new ExternalScopeProbe();
            using var factory = new LoggerFactory([probe], new LocalFilterOptions(), options);
            scopes = probe.Scopes!;
        }
        return new GuardedExternalScopes(this, scopes);
    }

    public void MarkApplied(LoggerFilterOptions hostOptions) => Volatile.Write(ref _appliedHostOptions, hostOptions);

    public RetainedPolicy Prepare(LoggerFilterOptions policy)
    {
        // Dispatch scopes to the adapters even when the previous snapshot had capture disabled.
        var host = new LoggerFilterOptions { MinLevel = policy.MinLevel, CaptureScopes = true };
        foreach (var rule in policy.Rules)
        {
            if (rule.ProviderName != NLogProviderName && rule.ProviderName != NLogProviderAlias &&
                rule.ProviderName != ScopedProviderName && rule.ProviderName != ExternalProviderName &&
                rule.ProviderName != ScopedProviderAlias)
            {
                host.Rules.Add(rule);
            }
        }
        host.Rules.Add(new LoggerFilterRule(NLogProviderName, null, LogLevel.Trace,
            (_, category, level) => GetNLogLogger(category)?.IsEnabled(level) == true));
        host.Rules.Add(new LoggerFilterRule(ScopedProviderAlias, null, LogLevel.Trace, null));
        // Creating a native probe logger checks wildcard syntax for the provider without running predicates.
        var prepared = new RetainedPolicy(policy, host);
        _ = prepared.GetLogger(typeof(NLogLoggerProvider).FullName!, "NLog", ClcLogging.StartupCategory);
        foreach (var (provider, aliases) in _providerAliases)
        {
            foreach (var alias in aliases)
            {
                _ = prepared.GetLogger(provider, alias, ClcLogging.StartupCategory);
            }
        }
        return prepared;
    }

    public LoggerFilterOptions Publish(RetainedPolicy prepared)
    {
        _nlogOptions.Update(prepared.Options);
        if (_nlogSelector is null)
        {
            _sink = new LogFactory { AutoShutdown = false };
            var configuration = new LoggingConfiguration(_sink);
            configuration.AddRuleForAllLevels(new NullTarget());
            _sink.Configuration = configuration;
            var selector = new LoggerFactory([], _nlogOptions);
            selector.AddProvider(new NLogLoggerProvider(new NLogProviderOptions { IncludeScopes = true }, _sink));
            Volatile.Write(ref _nlogSelector, selector);
        }

        Volatile.Write(ref _retainedPolicy, prepared);
        return prepared.HostOptions;
    }

    private ILogger? GetRetainedLogger(string provider, string? alias, string category)
    {
        var current = Volatile.Read(ref _retainedPolicy);
        if (current is null || (_providerAliases.TryGetValue(provider, out var aliases) && aliases.Count > 1 &&
            !ReferenceEquals(current.HostOptions, Volatile.Read(ref _appliedHostOptions)))) { return null; }
        return current.GetLogger(provider, alias, category);
    }

    public ILogger? GetNLogLogger(string? category)
    {
        var selector = Volatile.Read(ref _nlogSelector);
        if (selector is null || category is null) { return null; }
        try { return selector.CreateLogger(category); }
        catch (ObjectDisposedException) when (Volatile.Read(ref _nlogSelector) is null) { return null; }
    }

    public void Close()
    {
        Volatile.Write(ref _retainedPolicy, null);
        Volatile.Write(ref _appliedHostOptions, null);
        var selector = Interlocked.Exchange(ref _nlogSelector, null);
        try { selector?.Dispose(); }
        finally { Interlocked.Exchange(ref _sink, null)?.Dispose(); }
    }

    [ProviderAlias(ScopedProviderAlias)]
    private sealed class ScopedExternalProvider(HostProviderPolicy policy, ILoggerProvider provider, string name,
        string? alias, bool owned, ISupportExternalScope external)
        : ScopedRetainedProvider(policy, provider, name, alias, owned), ISupportExternalScope
    {
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
            external.SetScopeProvider(scopeProvider is GuardedExternalScopes guarded ? guarded.Inner : scopeProvider);
    }

    [ProviderAlias(ScopedProviderAlias)]
    private class ScopedRetainedProvider(HostProviderPolicy policy, ILoggerProvider provider,
        string name, string? alias, bool owned) : ILoggerProvider
    {

        public ILogger CreateLogger(string category)
        {
            var logger = provider.CreateLogger(category);
            if (ReferenceEquals(logger, NullLogger.Instance)) { return logger; }

            return new ScopedRetainedLogger(this, category, logger);
        }

        public void Dispose()
        {
            if (owned) { provider.Dispose(); }
        }

        private sealed class ScopedRetainedLogger(ScopedRetainedProvider owner, string category, ILogger logger) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                using var eligible = owner.CurrentLogger(category)?.BeginScope(state);
                return ReferenceEquals(eligible, FilterProbe.Instance) ? logger.BeginScope(state) : null;
            }

            public bool IsEnabled(LogLevel level) =>
                owner.CurrentLogger(category)?.IsEnabled(level) == true && logger.IsEnabled(level);

            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (owner.CurrentLogger(category)?.IsEnabled(level) == true)
                {
                    logger.Log(level, eventId, state, exception, formatter);
                }
            }
        }

        private ILogger? CurrentLogger(string category) => policy.GetRetainedLogger(name, alias, category);
    }

    internal sealed class RetainedPolicy(LoggerFilterOptions options, LoggerFilterOptions hostOptions)
    {
        private static readonly string ProbeName = typeof(FilterProbe).FullName!;
        private readonly ConcurrentDictionary<(string Name, string? Alias), LoggerFactory> _selectors = new();
        public LoggerFilterOptions Options { get; } = options;
        public LoggerFilterOptions HostOptions { get; } = hostOptions;

        public ILogger GetLogger(string provider, string? alias, string category) =>
            _selectors.GetOrAdd((provider, alias), CreateSelector).CreateLogger(category);

        private LoggerFactory CreateSelector((string Name, string? Alias) identity)
        {
            var (provider, alias) = identity;
            var projected = new LoggerFilterOptions { MinLevel = Options.MinLevel, CaptureScopes = Options.CaptureScopes };
            foreach (var rule in Options.Rules)
            {
                if (rule.ProviderName is null || rule.ProviderName == provider || rule.ProviderName == alias)
                {
                    var predicate = rule.Filter;
                    projected.Rules.Add(new LoggerFilterRule(rule.ProviderName is null ? null : ProbeName,
                        rule.CategoryName, rule.LogLevel,
                        predicate is null ? null : (_, category, level) => predicate(provider, category, level)));
                }
            }
            // The probe holds no resources and uses a static options snapshot.
            return new LoggerFactory([FilterProbe.Instance], projected);
        }
    }

    private sealed class ExternalScopeProbe : ILoggerProvider, ISupportExternalScope
    {
        public IExternalScopeProvider? Scopes { get; private set; }
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => Scopes = scopeProvider;
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;
        public void Dispose() { }
    }

    private sealed class GuardedExternalScopes(HostProviderPolicy policy, IExternalScopeProvider scopes) : IExternalScopeProvider
    {
        public IExternalScopeProvider Inner { get; } = scopes;

        public void ForEachScope<TState>(Action<object?, TState> callback, TState state) => Inner.ForEachScope(callback, state);

        public IDisposable Push(object? state) =>
            Volatile.Read(ref policy._usesExternalScopes) && Volatile.Read(ref policy._retainedPolicy)?.Options.CaptureScopes == true
                ? Inner.Push(state) : FilterProbe.Instance;
    }

    private sealed class FilterProbe : ILoggerProvider, ILogger
    {
        public static readonly FilterProbe Instance = new();
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => this;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
        public void Dispose() { }
    }
}
