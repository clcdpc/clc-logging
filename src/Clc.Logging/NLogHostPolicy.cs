using Microsoft.Extensions.Logging;
using NLog;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Clc.Logging;

// The host factory can hold its refresh lock while a retained provider creates a logger.
// Keep admission to package NLog output on a native selector with no application providers.
internal sealed class NLogHostPolicy : IDisposable
{
    private static readonly string ProviderName = typeof(ClcLogging.HostNLogProvider).FullName!;
    private const string ProviderAlias = nameof(ClcLogging.HostNLogProvider);
    private readonly LogFactory _sink = new() { AutoShutdown = false };
    private readonly LocalFilterOptions _options = new();
    private readonly LoggerFilterRule _hostRule;
    private LoggerFactory? _selector;

    public NLogHostPolicy()
    {
        var configuration = new LoggingConfiguration(_sink);
        configuration.AddRuleForAllLevels(new NullTarget());
        _sink.Configuration = configuration;
        _selector = new LoggerFactory([], _options);
        _selector.AddProvider(new NLogLoggerProvider(new NLogProviderOptions(), _sink));
        _hostRule = new LoggerFilterRule(ProviderName, null, LogLevel.Trace, IsEnabled);
    }

    public LoggerFilterOptions Update(LoggerFilterOptions policy)
    {
        _options.Update(policy);
        var host = new LoggerFilterOptions { MinLevel = policy.MinLevel, CaptureScopes = policy.CaptureScopes };
        foreach (var rule in policy.Rules)
        {
            if (rule.ProviderName != ProviderName && rule.ProviderName != ProviderAlias) { host.Rules.Add(rule); }
        }
        host.Rules.Add(_hostRule);
        return host;
    }

    private bool IsEnabled(string? provider, string? category, LogLevel level)
    {
        var selector = Volatile.Read(ref _selector);
        if (selector is null || category is null) { return false; }
        Microsoft.Extensions.Logging.ILogger logger;
        try { logger = selector.CreateLogger(category); }
        catch (ObjectDisposedException) when (Volatile.Read(ref _selector) is null) { return false; }
        return logger.IsEnabled(level);
    }

    public void Dispose()
    {
        var selector = Interlocked.Exchange(ref _selector, null);
        if (selector is null) { return; }
        try { selector.Dispose(); }
        finally { _sink.Dispose(); }
    }
}
