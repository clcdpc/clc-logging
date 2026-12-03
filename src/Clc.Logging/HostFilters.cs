using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Clc.Logging;

// Private monitor for the native factory. The application's monitor remains the public DI service.
internal sealed class HostFilters(IOptionsMonitor<LoggerFilterOptions> application, ClcLogging logging, bool owned,
    HostProviderPolicy providersPolicy)
    : IOptionsMonitor<LoggerFilterOptions>
{
    private readonly object _sync = new();
    private readonly Queue<LoggerFilterOptions> _pending = new();
    private LoggerFilterOptions? _current;
    private Action<LoggerFilterOptions, string?>? _refreshHost;
    private IDisposable? _subscription;
    private bool _connected;
    private bool _dispatching;
    private bool _closed;

    public bool Connected => _connected;

    public ILoggerFactory CreateFactory(IServiceProvider services)
    {
        // Discover providers before any policy can be published so validation sees all of them.
        var providers = services.GetServices<ILoggerProvider>().Select(provider => PrepareProvider(provider, owned: false)).ToArray();

        // Subscribe first. A notification that arrives during CurrentValue wins over that initial read.
        _subscription = application.OnChange((policy, _) => Publish(policy));
        var initial = application.CurrentValue;
        lock (_sync)
        {
            if (_current is null) { ApplyStartupPolicy(initial); }
        }

        var options = services.GetService<IOptions<LoggerFactoryOptions>>();
        var scopes = providersPolicy.PrepareExternalScopes(options, services.GetService<IExternalScopeProvider>());
        var factory = new LoggerFactory(providers, this, options, scopes);
        try
        {
            lock (_sync)
            {
                // The native constructor subscribes before it reads CurrentValue. Delay calling its
                // listener until it finishes that read so it cannot restore an older snapshot.
                _pending.Enqueue(_current!);
                _connected = _dispatching = true;
            }
            Drain();
            return new GuardedLoggerFactory(factory, this);
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    LoggerFilterOptions IOptionsMonitor<LoggerFilterOptions>.CurrentValue
    {
        get { lock (_sync) { return _current!; } }
    }

    LoggerFilterOptions IOptionsMonitor<LoggerFilterOptions>.Get(string? name) => application.Get(name);

    IDisposable IOptionsMonitor<LoggerFilterOptions>.OnChange(Action<LoggerFilterOptions, string?> listener)
    {
        lock (_sync) { _refreshHost = listener; }
        return new FactorySubscription(this);
    }

    private void Publish(LoggerFilterOptions policy)
    {
        lock (_sync)
        {
            if (_closed) { return; }
            ApplyStartupPolicy(policy);
            if (!_connected) { return; }
            _pending.Enqueue(_current!);
            if (_dispatching) { return; }
            _dispatching = true;
        }
        Drain();
    }

    // Startup selection uses only package providers. Apply it in publication order so
    // detachment can retain the latest policy even when a host provider stalls dispatch.
    private void ApplyStartupPolicy(LoggerFilterOptions policy)
    {
        var effective = ClcLoggingOptions.EffectivePolicy(policy);
        var prepared = providersPolicy.Prepare(effective);
        logging.UpdateFilters(effective, rememberDecisions: !owned);
        _current = providersPolicy.Publish(prepared);
    }

    // A reentrant or concurrent notification queues behind the current dispatch without waiting
    // for LoggerFactory's lock, which Microsoft can hold across provider code.
    private void Drain()
    {
        Exception? failure = null;
        while (true)
        {
            LoggerFilterOptions? change;
            Action<LoggerFilterOptions, string?>? refreshHost;
            lock (_sync)
            {
                if (!_pending.TryDequeue(out change)) { _dispatching = false; break; }
                refreshHost = _refreshHost;
            }
            try
            {
                if (refreshHost is not null)
                {
                    refreshHost(change, Options.DefaultName);
                    providersPolicy.MarkApplied(change);
                }
            }
            catch (Exception error) { failure ??= error; }
        }
        if (failure is not null) { ExceptionDispatchInfo.Throw(failure); }
    }

    public void PrepareForDisposal() => logging.PrepareForHostDisposal();

    public void Detach()
    {
        try
        {
            if (!owned) { logging.DetachHostFilters(); }
        }
        finally
        {
            IDisposable? subscription;
            lock (_sync)
            {
                _closed = true;
                _pending.Clear();
                _current = null;
                _refreshHost = null;
                subscription = _subscription;
                _subscription = null;
            }
            try { subscription?.Dispose(); }
            finally { providersPolicy.Close(); }
        }
    }

    private ILoggerProvider PrepareProvider(ILoggerProvider provider, bool owned)
    {
        lock (_sync) { return providersPolicy.PrepareProvider(provider, owned); }
    }

    // Keep the native factory private so provider additions always enter through the policy.
    private sealed class GuardedLoggerFactory(LoggerFactory factory, HostFilters filters) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => factory.CreateLogger(categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            factory.AddProvider(filters.PrepareProvider(provider, owned: true));
        }

        public void Dispose() => factory.Dispose();
    }

    private sealed class FactorySubscription(HostFilters owner) : IDisposable
    {
        public void Dispose() { lock (owner._sync) { owner._refreshHost = null; } }
    }
}
