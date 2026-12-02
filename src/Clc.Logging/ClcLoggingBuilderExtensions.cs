using Clc.Configuration;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Options;

namespace Clc.Logging;

public static class ClcLoggingBuilderExtensions
{
    /// <summary>Registers host-owned logging using paths established by Clc.Configuration.</summary>
    /// <remarks>Call AddClcConfiguration or AddClcConfigurationWithBootstrap successfully first.
    /// Configuration is validated here. The host activates and owns the configured targets.</remarks>
    public static IHostApplicationBuilder AddClcLogging(this IHostApplicationBuilder builder, Action<ClcLoggingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddClcLogging(builder.GetClcApplicationPaths(), configure);
    }

    public static IHostApplicationBuilder AddClcLogging(this IHostApplicationBuilder builder, string applicationDirectoryName, Action<ClcLoggingOptions>? configure = null) =>
        AddOwned(builder, () => ClcLogging.CreateOwned(ClcApplicationPaths.Resolve(applicationDirectoryName), configure));

    public static IHostApplicationBuilder AddClcLogging(this IHostApplicationBuilder builder, ClcApplicationPaths paths, Action<ClcLoggingOptions>? configure = null) =>
        AddOwned(builder, () => ClcLogging.CreateOwned(paths, configure));

    /// <summary>Registers caller-owned logging. Dispose it after the host and any fatal-error handler.</summary>
    /// <remarks>A successful registration commits the instance to one host, even if Build subsequently fails.</remarks>
    public static IHostApplicationBuilder AddClcLogging(this IHostApplicationBuilder builder, ClcLogging logging)
        => Register(builder, logging, owned: false);

    private static IHostApplicationBuilder Register(IHostApplicationBuilder builder, ClcLogging logging, bool owned)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logging);
        EnsureAvailable(builder);
        logging.Register(builder.Configuration, (options, targets) =>
        {
            var services = builder.Services;
            var original = services.ToArray();
            try
            {
                AddMissingBinding(builder);
                var overrides = new ConfigureOptions<LoggerFilterOptions>(options.ApplyOverrides);
                services.AddSingleton<IConfigureOptions<LoggerFilterOptions>>(overrides);
                services.Insert(0, ServiceDescriptor.Singleton<IValidateOptions<LoggerFilterOptions>>(new FilterDefaults()));
                if (owned)
                {
                    // Check native bindings now, then validate the complete host policy before opening targets.
                    var validation = new LoggerFilterOptions();
                    foreach (var setup in Descriptors<IConfigureOptions<LoggerFilterOptions>>(services)
                        .Select(d => d.ImplementationInstance).OfType<IConfigureOptions<LoggerFilterOptions>>().Where(IsNativeBinding))
                    {
                        setup.Configure(validation);
                    }
                    services.AddSingleton(_ => logging);
                }

                // Supply the native logger factory with a view of the selected monitor's final policy.
                // The application's monitor, factory, cache and explicit ILoggerFactory registrations keep their lifetimes.
                foreach (var descriptor in original.Where(d => !d.IsKeyedService &&
                    d.ServiceType == typeof(ILoggerFactory) && d.ImplementationType == typeof(LoggerFactory)))
                {
                    services[services.IndexOf(descriptor)] = ServiceDescriptor.Describe(typeof(ILoggerFactory), sp =>
                    {
                        var monitor = new EffectiveFilters(sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>());
                        return ActivatorUtilities.CreateInstance<LoggerFactory>(sp, monitor);
                    }, descriptor.Lifetime);
                }
                var timeout = options.FlushTimeout;
                ClcLogging Owner(IServiceProvider sp) => owned ? sp.GetRequiredService<ClcLogging>() : logging;
                services.AddSingleton(sp => new HostFilters(Owner(sp),
                    sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(), owned).Attach());
                services.AddSingleton<HostFilterCleanup>();
                services.AddSingleton<ILoggerProvider>(sp => Owner(sp).CreateProvider());

                // Worker and Web both resolve this singleton as the last service in Build().
                var host = services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType == typeof(IHost));
                if (host?.ImplementationFactory is { } createHost)
                {
                    services[services.IndexOf(host)] = ServiceDescriptor.Describe(typeof(IHost), sp =>
                    {
                        HostFilters? filters = null;
                        try
                        {
                            filters = sp.GetRequiredService<HostFilters>();
                            if (owned)
                            {
                                // Complete native logger-factory validation before opening targets for host constructors.
                                _ = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Clc.Logging.Startup");
                                logging.ActivateOwned(targets, timeout);
                            }
                            var instance = (IHost)createHost(sp);
                            // DI disposes in reverse order. Track cleanup after IHostLifetime and before hosted services.
                            _ = sp.GetRequiredService<HostFilterCleanup>();
                            return owned ? instance : new CallerHost(instance, filters);
                        }
                        catch (Exception buildFailure)
                        {
                            try
                            {
                                try { filters?.Detach(samplePredicates: false); }
                                finally { DisposeFailedProvider(sp, owned ? logging : null); }
                            }
                            catch (Exception cleanupFailure) { throw new AggregateException(buildFailure, cleanupFailure); }
                            throw;
                        }
                    }, host.Lifetime);
                }
                else
                {
                    // Custom builders without the native host factory can attach through logging options.
                    services.AddOptions<LoggerFactoryOptions>().Configure<HostFilterCleanup>((_, _) =>
                    {
                        if (owned) { logging.ActivateOwned(targets, timeout); }
                    });
                }
                if (!owned) { logging.ActivateCaller(targets, options, RegistrationFilters(services, overrides)); }
            }
            catch
            {
                if (!services.IsReadOnly)
                {
                    services.Clear();
                    foreach (var descriptor in original) { services.Add(descriptor); }
                }
                throw;
            }
        });
        return builder;
    }

    // Build is synchronous. Let the failed root release the services it owns, including async-only providers.
    private static void DisposeFailedProvider(IServiceProvider provider, ClcLogging? owner)
    {
        try
        {
            if (provider is IAsyncDisposable asyncRoot) { asyncRoot.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            else if (provider is IDisposable root) { root.Dispose(); }
        }
        finally
        {
            // A throwing service can prevent the container from reaching the owned logger.
            owner?.Dispose();
        }
    }

    private static IHostApplicationBuilder AddOwned(IHostApplicationBuilder builder, Func<ClcLogging> create)
    {
        ArgumentNullException.ThrowIfNull(builder);
        EnsureAvailable(builder);
        var logging = create();
        try
        {
            return Register(builder, logging, owned: true);
        }
        catch
        {
            logging.Dispose();
            throw;
        }
    }

    private static void EnsureAvailable(IHostApplicationBuilder builder)
    {
        if (builder.Services.Any(service => service.ServiceType == typeof(HostFilters)))
        {
            throw new InvalidOperationException("Clc.Logging is already registered on this builder.");
        }
    }

    private static IEnumerable<ServiceDescriptor> Descriptors<T>(IServiceCollection services) =>
        services.Where(d =>
        {
            if (d.IsKeyedService) { return false; }
            if (d.ServiceType == typeof(T)) { return true; }
            if (d.ServiceType != typeof(T).GetGenericTypeDefinition() || d.ImplementationType is not { } open) { return false; }
            try { return typeof(T).IsAssignableFrom(open.MakeGenericType(typeof(T).GenericTypeArguments)); }
            catch (ArgumentException) { return false; } // Native DI skips incompatible generic constraints in enumerations.
        });

    private static bool IsNativeBinding(IConfigureOptions<LoggerFilterOptions> setup) =>
        setup.GetType().Assembly == typeof(ILoggerProviderConfigurationFactory).Assembly;

    // The first validation step runs after every post-configure (including later registrations)
    // and before application validators, without replacing the native monitor or options factory.
    private sealed class FilterDefaults : IValidateOptions<LoggerFilterOptions>
    {
        public ValidateOptionsResult Validate(string? name, LoggerFilterOptions filters)
        {
            if (name != Options.DefaultName) { return ValidateOptionsResult.Skip; }
            ClcLoggingOptions.ApplyDefaults(filters);
            return ValidateOptionsResult.Success;
        }
    }

    private static LoggerFilterOptions RegistrationFilters(IServiceCollection services, IConfigureOptions<LoggerFilterOptions> overrides)
    {
        var available = new List<IConfigureOptions<LoggerFilterOptions>>();
        var complete = true;
        foreach (var descriptor in Descriptors<IConfigureOptions<LoggerFilterOptions>>(services))
        {
            if (descriptor.ImplementationInstance is not IConfigureOptions<LoggerFilterOptions> setup) { complete = false; }
            else if (complete || IsNativeBinding(setup) || ReferenceEquals(setup, overrides)) { available.Add(setup); }
        }
        // Once a DI step is missing, later application callbacks require the host pipeline.
        var post = complete ? Descriptors<IPostConfigureOptions<LoggerFilterOptions>>(services)
            .TakeWhile(d => d.ImplementationInstance is IPostConfigureOptions<LoggerFilterOptions>)
            .Select(d => (IPostConfigureOptions<LoggerFilterOptions>)d.ImplementationInstance!) : [];
        var filters = new OptionsFactory<LoggerFilterOptions>(available, post).Create(Options.DefaultName);
        ClcLoggingOptions.ApplyDefaults(filters);
        return filters;
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Microsoft.Extensions.Logging.Configuration.LoggingConfiguration", "Microsoft.Extensions.Logging.Configuration")]
    private static void AddMissingBinding(IHostApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection("Logging");
        foreach (var descriptor in builder.Services)
        {
            // .NET 10 exposes no public query for AddConfiguration(section). Its section
            // marker has a public Configuration getter. A path alone cannot identify a root.
            var type = descriptor.ServiceType;
            if (!descriptor.IsKeyedService && type.Assembly == typeof(ILoggerProviderConfigurationFactory).Assembly &&
                type.FullName == "Microsoft.Extensions.Logging.Configuration.LoggingConfiguration" &&
                descriptor.ImplementationInstance is { } marker &&
                type.GetProperty("Configuration")?.GetValue(marker) is IConfigurationSection bound &&
                string.Equals(bound.Path, section.Path, StringComparison.OrdinalIgnoreCase) &&
                SharesReloadToken(bound, section))
            {
                return;
            }
        }

        var services = builder.Services;
        var start = services.Count;
        builder.Logging.AddConfiguration(section);
        // Supply the same baseline a standard host adds before application filters.
        var binding = services.Skip(start).Single(d => d.ServiceType == typeof(IConfigureOptions<LoggerFilterOptions>));
        services.Remove(binding);
        services.Insert(0, binding);
    }

    private static bool SharesReloadToken(IConfigurationSection bound, IConfigurationSection section)
    {
        var before = section.GetReloadToken();
        while (true)
        {
            if (ReferenceEquals(before, bound.GetReloadToken())) { return true; }
            // A stable host token brackets the read from the existing binding.
            var after = section.GetReloadToken();
            if (ReferenceEquals(before, after)) { return false; }
            // Custom sections can return fresh, unsignaled wrapper tokens on every read.
            if (section.GetType() != typeof(ConfigurationSection) && !before.HasChanged) { return false; }
            before = after;
        }
    }

    private sealed class EffectiveFilters(IOptionsMonitor<LoggerFilterOptions> application) : IOptionsMonitor<LoggerFilterOptions>
    {
        public LoggerFilterOptions CurrentValue => ClcLoggingOptions.EffectivePolicy(application.CurrentValue);
        public LoggerFilterOptions Get(string? name) => ForName(application.Get(name), name);
        public IDisposable? OnChange(Action<LoggerFilterOptions, string?> listener) =>
            application.OnChange((policy, name) => listener(ForName(policy, name), name));

        private static LoggerFilterOptions ForName(LoggerFilterOptions policy, string? name) =>
            string.IsNullOrEmpty(name) ? ClcLoggingOptions.EffectivePolicy(policy) : policy;
    }

    // Keep caller-owned filters independent of the host even if container disposal aborts.
    private sealed class CallerHost(IHost inner, HostFilters filters) : IHost, IAsyncDisposable
    {
        private int _disposed;
        public IServiceProvider Services => inner.Services;
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            try
            {
                filters.PrepareForDisposal();
                inner.Dispose();
            }
            finally { filters.Detach(samplePredicates: false); }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            try
            {
                filters.PrepareForDisposal();
                if (inner is IAsyncDisposable asyncHost) { await asyncHost.DisposeAsync().ConfigureAwait(false); }
                else { inner.Dispose(); }
            }
            finally { filters.Detach(samplePredicates: false); }
        }
    }

    private sealed class HostFilterCleanup(HostFilters filters) : IDisposable
    {
        public void Dispose() => filters.OnContainerDisposing();
    }

    private sealed class HostFilters(ClcLogging logging, IOptionsMonitor<LoggerFilterOptions> monitor, bool owned)
    {
        private readonly object _sync = new();
        private IDisposable? _subscription;
        private bool _disposed;

        public HostFilters Attach()
        {
            try
            {
                _subscription = monitor.OnChange((_, name) =>
                {
                    if (name == Options.DefaultName) { Refresh(); }
                });
                Refresh();
                return this;
            }
            catch
            {
                Detach(samplePredicates: false);
                throw;
            }
        }

        private void Refresh()
        {
            lock (_sync)
            {
                if (!_disposed) { logging.UpdateFilters(ClcLoggingOptions.EffectivePolicy(monitor.CurrentValue), rememberDecisions: !owned); }
            }
        }

        // Prepare the fallback while the root can resolve lazy dependencies.
        public void PrepareForDisposal()
        {
            lock (_sync)
            {
                if (!_disposed) { logging.PrepareForHostDisposal(); }
            }
        }

        public void OnContainerDisposing()
        {
            // The outer host freezes explicit policy after all disposers, including IHostLifetime.
            if (!logging.DefersFilterHandoff) { Detach(samplePredicates: true); }
        }

        public void Detach(bool samplePredicates)
        {
            lock (_sync)
            {
                if (_disposed) { return; }
                _disposed = true;
                if (!owned) { logging.DetachHostFilters(samplePredicates); }
            }
            _subscription?.Dispose();
        }
    }
}
