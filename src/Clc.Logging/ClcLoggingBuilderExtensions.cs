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
            var original = services.ToHashSet();
            try
            {
                AddMissingBinding(builder);
                services.Configure<LoggerFilterOptions>(options.ApplyOverrides);
                services.PostConfigure<LoggerFilterOptions>(ClcLoggingOptions.ApplyDefaults);
                var setups = Instances<IConfigureOptions<LoggerFilterOptions>>(services);
                if (owned)
                {
                    // Validate provider-specific levels through the native binder before Build().
                    var validation = new LoggerFilterOptions();
                    foreach (var setup in setups.Where(s => s.GetType().Assembly == typeof(ILoggerProviderConfigurationFactory).Assembly))
                    {
                        setup.Configure(validation);
                    }
                    services.AddSingleton(_ => logging.ActivateOwned(targets, options.FlushTimeout));
                }

                ClcLogging Instance(IServiceProvider sp) => owned ? sp.GetRequiredService<ClcLogging>() : logging;
                services.AddSingleton<ILoggerProvider>(sp => Instance(sp).CreateProvider());
                // The standard LoggerFactory requests these options even after ClearProviders().
                services.AddSingleton(sp => new HostFilters(Instance(sp), sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>()));
                services.AddOptions<LoggerFactoryOptions>().Configure<HostFilters>((_, filters) => filters.Attach());
                if (!owned)
                {
                    // Apply the already available native configuration and AddFilter registrations.
                    // DI-created options steps and later registrations join the policy at Build().
                    var filters = new OptionsFactory<LoggerFilterOptions>(
                        setups,
                        Instances<IPostConfigureOptions<LoggerFilterOptions>>(services)).Create(Options.DefaultName);
                    logging.ActivateCaller(targets, options.FlushTimeout, filters);
                }
            }
            catch
            {
                foreach (var added in services.Where(service => !original.Contains(service)).ToArray())
                {
                    services.Remove(added);
                }
                throw;
            }
        });
        return builder;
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

    private static IEnumerable<T> Instances<T>(IServiceCollection services) =>
        services.Where(d => !d.IsKeyedService && d.ServiceType == typeof(T)).Select(d => d.ImplementationInstance).OfType<T>();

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
                ReferenceEquals(bound.GetReloadToken(), section.GetReloadToken()))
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

    private sealed class HostFilters(ClcLogging logging, IOptionsMonitor<LoggerFilterOptions> monitor)
        : IDisposable
    {
        private readonly object _sync = new();
        private IDisposable? _subscription;
        private bool _disposed;

        public void Attach()
        {
            lock (_sync)
            {
                _subscription ??= monitor.OnChange((_, name) =>
                {
                    if (name == Options.DefaultName) { Refresh(); }
                });
                Refresh();
            }
        }

        private void Refresh()
        {
            lock (_sync)
            {
                if (!_disposed) { logging.UpdateFilters(monitor.CurrentValue); }
            }
        }

        public void Dispose()
        {
            lock (_sync) { _disposed = true; }
            _subscription?.Dispose();
        }
    }
}
