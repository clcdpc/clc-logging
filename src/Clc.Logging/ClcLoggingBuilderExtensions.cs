using Clc.Configuration;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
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
                    services.AddSingleton(logging);
                }

                services.AddSingleton<HostProviderPolicy>();
                services.AddSingleton(sp => new HostFilters(sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                    logging, owned, sp.GetRequiredService<HostProviderPolicy>()));
                services.AddSingleton<ILoggerProvider>(sp => logging.CreateHostProvider(sp.GetRequiredService<HostProviderPolicy>()));
                var host = LastRegistration<IHost>(services);
                if (host?.ImplementationFactory is not { } createHost || host.Lifetime != ServiceLifetime.Singleton)
                {
                    throw new NotSupportedException("Clc.Logging requires a standard Worker or Web host registration.");
                }

                var timeout = options.FlushTimeout;
                var ownedLogging = owned ? logging : null;
                var boundary = ServiceDescriptor.Singleton<IHost>(sp =>
                {
                    HostFilters? filters = null;
                    try
                    {
                        filters = sp.GetRequiredService<HostFilters>();
                        var factory = sp.GetRequiredService<ILoggerFactory>();
                        if (!filters.Connected)
                        {
                            throw new NotSupportedException("Clc.Logging requires the Microsoft LoggerFactory registered as a singleton implementation type on a standard Worker or Web builder.");
                        }
                        if (owned)
                        {
                            // Validate native selection for retained providers before activating the owned targets.
                            _ = factory.CreateLogger("Clc.Logging.Startup");
                            logging.ActivateOwned(targets, timeout);
                        }
                        return new LoggingHost((IHost)createHost(sp), filters, ownedLogging);
                    }
                    catch (Exception buildFailure)
                    {
                        var failures = new List<Exception> { buildFailure };
                        TryCleanup(() => filters?.Detach(), failures);
                        TryCleanup(() => DisposeFailedProvider(sp), failures);
                        TryCleanup(() => ownedLogging?.Dispose(), failures);
                        if (failures.Count > 1) { throw new AggregateException(failures); }
                        throw;
                    }
                });
                services[services.IndexOf(host)] = boundary;
                if (!owned) { logging.ActivateCaller(targets, options, RegistrationFilters(services, overrides)); }
                HostingBuild.Configure(builder, finalServices => ConnectFactory(finalServices, boundary));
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
    private static void DisposeFailedProvider(IServiceProvider provider)
    {
        if (provider is IAsyncDisposable asyncRoot) { asyncRoot.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        else if (provider is IDisposable root) { root.Dispose(); }
    }

    private static ServiceDescriptor? LastRegistration<T>(IServiceCollection services) =>
        services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType == typeof(T));

    private static void ConnectFactory(IServiceCollection services, ServiceDescriptor boundary)
    {
        if (LastRegistration<IHost>(services) != boundary)
        {
            throw new NotSupportedException("Clc.Logging requires a standard Worker or Web host registration.");
        }
        var factory = LastRegistration<ILoggerFactory>(services);
        if (factory?.ImplementationType != typeof(LoggerFactory) || factory.Lifetime != ServiceLifetime.Singleton)
        {
            throw new NotSupportedException("Clc.Logging requires the Microsoft LoggerFactory registered as a singleton implementation type.");
        }
        var stockFactories = services.Select((descriptor, index) => (Descriptor: descriptor, Index: index))
            .Where(entry => !entry.Descriptor.IsKeyedService && entry.Descriptor.ServiceType == typeof(ILoggerFactory) &&
                entry.Descriptor.ImplementationType == typeof(LoggerFactory)).ToArray();
        if (stockFactories.Any(entry => entry.Descriptor.Lifetime != ServiceLifetime.Singleton))
        {
            throw new NotSupportedException("Clc.Logging requires singleton registrations for Microsoft's LoggerFactory.");
        }

        // Keep one registration so enumeration cannot resolve an unadapted stock factory.
        services[stockFactories[^1].Index] = ServiceDescriptor.Singleton<ILoggerFactory>(sp =>
            sp.GetRequiredService<HostFilters>().CreateFactory(sp));
        for (var i = stockFactories.Length - 2; i >= 0; i--)
        {
            services.RemoveAt(stockFactories[i].Index);
        }
    }

    private static void TryCleanup(Action cleanup, List<Exception> failures)
    {
        try { cleanup(); }
        catch (Exception failure) { failures.Add(failure); }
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

    // Both Worker and Web delegate to this IHost. The container can reenter it while disposing the root.
    private sealed class LoggingHost(IHost inner, HostFilters filters, ClcLogging? ownedLogging) : IHost, IAsyncDisposable
    {
        private int _disposed;
        public IServiceProvider Services => inner.Services;
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

        public void Dispose() => DisposeHostAsync(async: false).AsTask().GetAwaiter().GetResult();

        public ValueTask DisposeAsync() => DisposeHostAsync(async: true);

        private async ValueTask DisposeHostAsync(bool async)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            var failures = new List<Exception>();
            try
            {
                if (ownedLogging is null) { filters.PrepareForDisposal(); }
                if (async && inner is IAsyncDisposable asyncHost) { await asyncHost.DisposeAsync().ConfigureAwait(false); }
                else { inner.Dispose(); }
            }
            catch (Exception failure) { failures.Add(failure); }
            finally
            {
                TryCleanup(filters.Detach, failures);
                TryCleanup(() => ownedLogging?.Dispose(), failures);
            }
            if (failures.Count > 1) { throw new AggregateException(failures); }
            if (failures.Count == 1) { ExceptionDispatchInfo.Throw(failures[0]); }
        }
    }
}
