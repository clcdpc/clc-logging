using System.Collections.Concurrent;
using System.Reflection;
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
    private readonly ConcurrentDictionary<string, ProviderIdentity> _providerAliases = new(StringComparer.Ordinal);
    private bool _usesExternalScopes;

    public ILoggerProvider PrepareProvider(ILoggerProvider provider, bool owned)
    {
        if (provider is ClcLogging.HostNLogProvider) { return provider; }

        var type = provider.GetType();
        var name = type.FullName!;
        var alias = type.GetCustomAttribute<ProviderAliasAttribute>()?.Alias;
        var identity = new ProviderIdentity(alias);
        _providerAliases.AddOrUpdate(name, identity, (_, previous) =>
            previous.Alias == alias ? previous : previous with { Ambiguous = true });

        if (provider is ISupportExternalScope external)
        {
            Volatile.Write(ref _usesExternalScopes, true);
            return new ScopedExternalProvider(this, provider, name, alias, owned, external);
        }
        return new ScopedRetainedProvider(this, provider, name, alias, owned);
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

    public LoggerFilterOptions Update(LoggerFilterOptions policy)
    {
        _nlogOptions.Update(policy);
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

        // Dispatch scopes to the adapters even when the previous snapshot had capture disabled.
        var host = new LoggerFilterOptions { MinLevel = policy.MinLevel, CaptureScopes = true };
        // A first general rule covers the minimum when no application rule matches.
        host.Rules.Add(GuardRule(policy, new LoggerFilterRule(null, null, policy.MinLevel, null)));
        foreach (var rule in policy.Rules)
        {
            if (rule.ProviderName != NLogProviderName && rule.ProviderName != NLogProviderAlias &&
                rule.ProviderName != ScopedProviderName && rule.ProviderName != ExternalProviderName &&
                rule.ProviderName != ScopedProviderAlias)
            {
                host.Rules.Add(GuardRule(policy, rule));
            }
        }
        host.Rules.Add(new LoggerFilterRule(NLogProviderName, null, LogLevel.Trace,
            (_, category, level) => GetNLogLogger(category)?.IsEnabled(level) == true));
        host.Rules.Add(new LoggerFilterRule(ScopedProviderAlias, null, LogLevel.Trace, null));
        Volatile.Write(ref _retainedPolicy, new RetainedPolicy(policy, host));
        return host;
    }

    // A raw provider may have bypassed the AddProvider adapter through the concrete base class.
    // A cached rule for it is usable only when the native factory has already selected the current rule.
    private LoggerFilterRule GuardRule(LoggerFilterOptions policy, LoggerFilterRule rule) =>
        new(rule.ProviderName, rule.CategoryName, rule.LogLevel, (provider, category, level) =>
        {
            var current = Volatile.Read(ref _retainedPolicy);
            return current is not null && ReferenceEquals(current.Options, policy) &&
                (rule.Filter?.Invoke(provider, category, level) ?? true);
        });

    private ILogger? GetRetainedLogger(string provider, string? alias, string category)
    {
        var current = Volatile.Read(ref _retainedPolicy);
        if (current is null || (_providerAliases.TryGetValue(provider, out var identity) && identity.Ambiguous &&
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

    private readonly record struct ProviderIdentity(string? Alias, bool Ambiguous = false);

    [ProviderAlias(ScopedProviderAlias)]
    private sealed class ScopedExternalProvider(HostProviderPolicy policy, ILoggerProvider provider, string name,
        string? alias, bool owned, ISupportExternalScope external)
        : ScopedRetainedProvider(policy, provider, name, alias, owned), ISupportExternalScope
    {
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => external.SetScopeProvider(scopeProvider);
    }

    [ProviderAlias(ScopedProviderAlias)]
    private class ScopedRetainedProvider(HostProviderPolicy policy, ILoggerProvider provider,
        string name, string? alias, bool owned) : ILoggerProvider
    {

        public ILogger CreateLogger(string category)
        {
            var logger = provider.CreateLogger(category);
            if (ReferenceEquals(logger, NullLogger.Instance)) { return logger; }

            // Validate native rule selection when the host creates the logger.
            Volatile.Read(ref policy._retainedPolicy)?.GetLogger(name, alias, category);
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

    private sealed class RetainedPolicy(LoggerFilterOptions options, LoggerFilterOptions hostOptions)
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
        public void ForEachScope<TState>(Action<object?, TState> callback, TState state) => scopes.ForEachScope(callback, state);

        public IDisposable Push(object? state) =>
            Volatile.Read(ref policy._usesExternalScopes) && Volatile.Read(ref policy._retainedPolicy)?.Options.CaptureScopes == true
                ? scopes.Push(state) : FilterProbe.Instance;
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
