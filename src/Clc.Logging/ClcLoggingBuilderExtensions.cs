using Clc.Configuration;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Options;

namespace Clc.Logging;

public static class ClcLoggingBuilderExtensions
{
    private static readonly IPostConfigureOptions<LoggerFilterOptions> Defaults =
        new PostConfigureOptions<LoggerFilterOptions>(Options.DefaultName, ClcLoggingOptions.ApplyDefaults);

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
                var overrides = new ConfigureOptions<LoggerFilterOptions>(options.ApplyOverrides);
                services.AddSingleton<IConfigureOptions<LoggerFilterOptions>>(overrides);
                services.AddSingleton(Defaults);
                services.TryAddTransient<IOptionsFactory<LoggerFilterOptions>>(sp => FilterFactory(
                    sp.GetServices<IConfigureOptions<LoggerFilterOptions>>(),
                    sp.GetServices<IPostConfigureOptions<LoggerFilterOptions>>(),
                    sp.GetServices<IValidateOptions<LoggerFilterOptions>>()));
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

                var timeout = options.FlushTimeout;
                services.AddSingleton(sp =>
                {
                    // Track the owner first so filter options can depend on ClcLogging itself.
                    var instance = owned ? sp.GetRequiredService<ClcLogging>() : logging;
                    var monitor = sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>();
                    // Resolve filter dependencies before DI tracks HostFilters, so they outlive its shutdown snapshot.
                    _ = monitor.CurrentValue;
                    if (owned) { instance.ActivateOwned(targets, timeout); }
                    return new HostFilters(instance, monitor, owned);
                });
                services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<HostFilters>().Logging.CreateProvider());
                // The standard LoggerFactory requests these options even after ClearProviders().
                services.AddOptions<LoggerFactoryOptions>().Configure<HostFilters>((_, filters) => filters.Attach());
                if (!owned)
                {
                    logging.ActivateCaller(targets, options.FlushTimeout, RegistrationFilters(services, overrides));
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

    private static IEnumerable<ServiceDescriptor> Descriptors<T>(IServiceCollection services) =>
        services.Where(d => !d.IsKeyedService && (d.ServiceType == typeof(T) || d.ServiceType == typeof(T).GetGenericTypeDefinition()));

    private static bool IsNativeBinding(IConfigureOptions<LoggerFilterOptions> setup) =>
        setup.GetType().Assembly == typeof(ILoggerProviderConfigurationFactory).Assembly;

    private static OptionsFactory<LoggerFilterOptions> FilterFactory(
        IEnumerable<IConfigureOptions<LoggerFilterOptions>> setups,
        IEnumerable<IPostConfigureOptions<LoggerFilterOptions>> post,
        IEnumerable<IValidateOptions<LoggerFilterOptions>> validations) =>
        // Run after all application post-configuration, including steps registered later, and before validation.
        new(setups, post.Where(step => !ReferenceEquals(step, Defaults)).Append(Defaults), validations);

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
        return FilterFactory(available, post, []).Create(Options.DefaultName);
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

    private sealed class HostFilters(ClcLogging logging, IOptionsMonitor<LoggerFilterOptions> monitor, bool owned)
        : IDisposable
    {
        private readonly object _sync = new();
        private IDisposable? _subscription;
        private bool _disposed;

        public ClcLogging Logging { get; } = logging;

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
                if (!_disposed) { Logging.UpdateFilters(monitor.CurrentValue); }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) { return; }
                _disposed = true;
                if (!owned) { Logging.DetachHostFilters(); }
            }
            _subscription?.Dispose();
        }
    }
}
