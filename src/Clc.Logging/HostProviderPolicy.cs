using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using NLog;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Clc.Logging;

// Policy selectors have no application providers. Their results do not depend on the host factory's refresh lock.
internal sealed class HostProviderPolicy
{
    private static readonly string NLogProviderName = typeof(ClcLogging.HostNLogProvider).FullName!;
    private const string NLogProviderAlias = nameof(ClcLogging.HostNLogProvider);
    private readonly LocalFilterOptions _nlogOptions = new();
    private LogFactory? _sink;
    private LoggerFactory? _nlogSelector;
    private RetainedPolicy? _retainedPolicy;
    private IReadOnlyDictionary<string, string?> _providerAliases = new Dictionary<string, string?>();

    public void SetProviders(IEnumerable<ILoggerProvider> providers)
    {
        _providerAliases = providers.Select(provider => provider.GetType()).Distinct()
            .GroupBy(type => type.FullName!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().GetCustomAttribute<ProviderAliasAttribute>()?.Alias,
                StringComparer.Ordinal);
    }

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

        var host = new LoggerFilterOptions { MinLevel = policy.MinLevel, CaptureScopes = policy.CaptureScopes };
        // A first general rule covers the minimum when no application rule matches.
        host.Rules.Add(GuardRule(policy, new LoggerFilterRule(null, null, policy.MinLevel, null)));
        foreach (var rule in policy.Rules)
        {
            if (rule.ProviderName != NLogProviderName && rule.ProviderName != NLogProviderAlias)
            {
                host.Rules.Add(GuardRule(policy, rule));
            }
        }
        host.Rules.Add(new LoggerFilterRule(NLogProviderName, null, LogLevel.Trace,
            (_, category, level) => GetNLogLogger(category)?.IsEnabled(level) == true));
        Volatile.Write(ref _retainedPolicy, new RetainedPolicy(policy));
        return host;
    }

    // Keep native thresholds and scope selection for retained providers. If a cached rule is
    // stale, check the current rule before letting it admit an event.
    private LoggerFilterRule GuardRule(LoggerFilterOptions policy, LoggerFilterRule rule) =>
        new(rule.ProviderName, rule.CategoryName, rule.LogLevel, (provider, category, level) =>
        {
            var current = Volatile.Read(ref _retainedPolicy);
            if (current is null) { return false; }
            if (ReferenceEquals(current.Options, policy)) { return rule.Filter?.Invoke(provider, category, level) ?? true; }
            return provider is not null && category is not null && _providerAliases.TryGetValue(provider, out var alias) &&
                current.IsEnabled(provider, alias, category, level);
        });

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
        var selector = Interlocked.Exchange(ref _nlogSelector, null);
        try { selector?.Dispose(); }
        finally { Interlocked.Exchange(ref _sink, null)?.Dispose(); }
    }

    private sealed class RetainedPolicy(LoggerFilterOptions options)
    {
        private static readonly string ProbeName = typeof(FilterProbe).FullName!;
        private readonly ConcurrentDictionary<string, LoggerFactory> _selectors = new(StringComparer.Ordinal);
        public LoggerFilterOptions Options { get; } = options;

        public bool IsEnabled(string provider, string? alias, string category, LogLevel level) =>
            _selectors.GetOrAdd(provider, CreateSelector, alias).CreateLogger(category).IsEnabled(level);

        private LoggerFactory CreateSelector(string provider, string? alias)
        {
            var projected = new LoggerFilterOptions { MinLevel = Options.MinLevel, CaptureScopes = false };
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

    private sealed class FilterProbe : ILoggerProvider, ILogger
    {
        public static readonly FilterProbe Instance = new();
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
        public void Dispose() { }
    }
}
