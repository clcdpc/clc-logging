using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class HostConstructionTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ApplicationMonitorSuppressesCriticalEvents(bool registerAfterLogging)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        void RegisterMonitor() => builder.Services.AddSingleton(typeof(IOptionsMonitor<>), typeof(ApplicationMonitor<>));
        if (!registerAfterLogging) { RegisterMonitor(); }
        builder.AddClcLogging(fixture.Logging);
        if (registerAfterLogging) { RegisterMonitor(); }

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Sensitive");
        logger.LogCritical("disabled by application monitor");
        Assert.IsFalse(logger.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    private sealed class ApplicationMonitor<T>(IOptionsFactory<T> factory) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue => Get(Options.DefaultName);
        public T Get(string? name)
        {
            var options = factory.Create(name ?? Options.DefaultName);
            if (options is LoggerFilterOptions filters)
            {
                filters.Rules.Add(new LoggerFilterRule(null, "Sensitive", LogLevel.None, null));
            }
            return options;
        }
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [TestMethod]
    public void ExplicitStockMonitorKeepsHttpWarningDefault()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>, OptionsMonitor<LoggerFilterOptions>>();
        builder.AddClcLogging(fixture.Logging);

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("System.Net.Http.HttpClient");
        logger.LogInformation("below the conventional threshold");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
        Assert.IsTrue(logger.IsEnabled(LogLevel.Warning));
    }

    [TestMethod]
    public void ApplicationValidatorSeesConventionalRules()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Services.AddOptions<LoggerFilterOptions>().Validate(options =>
            options.Rules.Any(rule => rule.CategoryName == "System.Net.Http" && rule.LogLevel == LogLevel.Warning),
            "Missing HTTP warning threshold.");
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
    }

    [TestMethod]
    public void OwnedLoggerWritesHostLifetimeConstructionEvent()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!));
        builder.Services.AddSingleton<IHostLifetime>(services =>
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Application").LogCritical("lifetime constructed");
            return new Lifetime();
        });

        using var host = builder.Build();
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Application").LogCritical("after build");
        CollectionAssert.AreEqual(new[] { "lifetime constructed", "after build" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CallerFiltersApplyDuringHostConstructionAndAfterFailure(bool failBuild)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("Clc.Logging.Startup", LogLevel.None);
        builder.Services.AddSingleton<IHostLifetime>(services =>
        {
            _ = services.GetRequiredService<ILoggerFactory>();
            if (failBuild) { throw new InvalidOperationException("failed host lifetime"); }
            startup.LogCritical("disabled during construction");
            return new Lifetime();
        });

        if (failBuild)
        {
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
            Assert.AreEqual("failed host lifetime", error.Message);
            startup.LogCritical("disabled after failed build");
        }
        else
        {
            using var host = builder.Build();
        }
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void FailedBuildFreezesObservedDecisionsWithoutCallingThePredicateAgain()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        var calls = 0;
        builder.Logging.AddFilter((_, category, _) =>
        {
            if (category == "Clc.Logging.Startup") { calls++; }
            return true;
        });
        builder.Services.AddSingleton<IHostLifetime>(_ =>
        {
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
            throw new InvalidOperationException("failed host lifetime");
        });

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        Assert.AreEqual("failed host lifetime", error.Message);
        startup.LogCritical("observed level");
        startup.LogWarning("unobserved level");
        CollectionAssert.AreEqual(new[] { "observed level" }, fixture.Messages());
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow(true, "default")]
    [DataRow(false, "default")]
    [DataRow(true, "before")]
    [DataRow(true, "after")]
    [DataRow(true, "container")]
    [DataRow(true, "multiple")]
    public void ApplicationFactoryControlsFinalHttpPolicy(bool addWildcard, string factoryRegistration)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Logging.AddConsole();
        var registration = ServiceDescriptor.Singleton<ILoggerFactory, LoggerFactory>();
        if (factoryRegistration is "before" or "multiple") { builder.Services.Add(registration); }
        builder.AddClcLogging(fixture.Logging);
        if (factoryRegistration is "after" or "multiple") { builder.Services.Add(registration); }
        if (factoryRegistration == "container")
        {
            builder.ConfigureContainer(new DefaultServiceProviderFactory(),
                services => services.AddSingleton<ILoggerFactory, LoggerFactory>());
        }
        if (addWildcard)
        {
            builder.Services.AddTransient<IOptionsFactory<LoggerFilterOptions>, WildcardFactory>();
        }
        else
        {
            builder.Services.AddSingleton<IOptionsFactory<LoggerFilterOptions>, FixedFactory>();
        }

        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        Assert.IsInstanceOfType<LoggerFactory>(factory);
        // AddLogging supplies its own stock registration before the application's explicit one.
        // Enumerating the service must use the same effective policy and output as normal resolution.
        var enumerated = host.Services.GetServices<ILoggerFactory>().Single();
        Assert.AreSame(factory, enumerated);
        if (addWildcard)
        {
            var enumeratedClient = enumerated.CreateLogger("System.Net.Http.HttpClient");
            Assert.IsFalse(enumeratedClient.IsEnabled(LogLevel.Critical));
            enumeratedClient.LogCritical("disabled through enumerated factory");
        }
        var client = factory.CreateLogger("System.Net.Http.HttpClient");
        client.LogInformation("below the conventional threshold");
        if (addWildcard) { client.LogCritical("disabled by factory wildcard"); }
        Assert.IsFalse(File.Exists(fixture.TodayFile));
        Assert.AreEqual(!addWildcard, client.IsEnabled(LogLevel.Warning));
        if (addWildcard)
        {
            // This application rule looks identical to the package convention and outranks the wildcard.
            builder.Configuration["Logging:LogLevel:System.Net.Http"] = "Warning";
            ((IConfigurationRoot)builder.Configuration).Reload();
            client.LogWarning("explicit HTTP rule");
            CollectionAssert.AreEqual(new[] { "explicit HTTP rule" }, fixture.Messages());
        }
    }

    private sealed class WildcardFactory(IEnumerable<IConfigureOptions<LoggerFilterOptions>> setups,
        IEnumerable<IPostConfigureOptions<LoggerFilterOptions>> post, IEnumerable<IValidateOptions<LoggerFilterOptions>> checks)
        : OptionsFactory<LoggerFilterOptions>(setups, post, checks), IOptionsFactory<LoggerFilterOptions>
    {
        LoggerFilterOptions IOptionsFactory<LoggerFilterOptions>.Create(string name)
        {
            var options = Create(name);
            options.Rules.Add(new LoggerFilterRule(null, "*Client", LogLevel.None, null));
            return options;
        }
    }

    private sealed class FixedFactory : IOptionsFactory<LoggerFilterOptions>
    {
        public LoggerFilterOptions Create(string name) => new() { MinLevel = LogLevel.Information };
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartupPolicyFreezesBeforeHostLifetimeClearsItsRules(bool disposeAsync)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        var lifetime = new DisposablePolicy();
        builder.Services.AddSingleton<IHostLifetime>(_ => lifetime);
        builder.Logging.AddFilter((_, category, _) => lifetime.Allows(category));

        var host = builder.Build();
        try
        {
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
            startup.LogCritical("blocked while live");
        }
        finally
        {
            if (disposeAsync) { await ((IAsyncDisposable)host).DisposeAsync(); }
            else { host.Dispose(); }
        }
        Assert.IsTrue(lifetime.Disposed);
        startup.LogCritical("blocked after disposal");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
        Assert.AreEqual(0, lifetime.ReadsAfterDisposal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StartupHonorsRestrictionsAppliedDuringServiceDisposal(bool reload)
    {
        const string category = "Clc.Logging.Startup";
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        var allow = true;
        builder.AddClcLogging(fixture.Logging);
        if (!reload) { builder.Logging.AddFilter(category, _ => allow); }
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
        {
            if (reload)
            {
                builder.Configuration["Logging:LogLevel:" + category] = "None";
                ((IConfigurationRoot)builder.Configuration).Reload();
            }
            else { allow = false; }
            startup.LogCritical("disabled during service disposal");
        }));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        }
        startup.LogCritical("disabled after host disposal");
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartupLoggingSurvivesLazyFilterDependencyDuringDisposal(bool web)
    {
        using var fixture = new LoggingFixture();
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : fixture.Builder();
        builder.Logging.ClearProviders();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        AddLazyStartupFilter(builder.Services);
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
            startup.LogCritical("during service disposal")));

        var host = BuildHost(builder);
        try
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        }
        finally
        {
            if (web) { await ((IAsyncDisposable)host).DisposeAsync(); }
            else { host.Dispose(); }
        }

        startup.LogCritical("after host disposal");
        CollectionAssert.AreEqual(new[] { "during service disposal", "after host disposal" }, fixture.Messages());
    }

    [TestMethod]
    public void StartupKeepsUnobservedSeverityWhenLazyFilterDependencyBecomesUnavailable()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        AddLazyStartupFilter(builder.Services);

        using (var host = builder.Build())
        {
            Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
        }

        Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        startup.LogCritical("allowed by the last live policy");
        CollectionAssert.AreEqual(new[] { "allowed by the last live policy" }, fixture.Messages());
    }

    [TestMethod]
    public void DisposedFilterDependencyCannotClearAnObservedRestriction()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddSingleton<DisposablePolicy>();
        DisposablePolicy? policy = null;
        builder.Logging.AddFilter((_, category, _) => policy?.Allows(category) ?? false);

        using (var host = builder.Build())
        {
            policy = host.Services.GetRequiredService<DisposablePolicy>();
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        }

        Assert.IsTrue(policy.Disposed);
        startup.LogCritical("blocked after disposal");
        Assert.AreEqual(0, policy.ReadsAfterDisposal);
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ExplicitTeardownPolicyCapturesChangesWithoutALogCall(bool originallyAllowed)
    {
        var allowed = originallyAllowed;
        using var fixture = new LoggingFixture(options => options.StartupTeardownPolicy = _ => allowed);
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("Clc.Logging.Startup", _ => allowed);
        builder.Services.AddSingleton(_ => new DisposalAction(() => allowed = !originallyAllowed));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.AreEqual(originallyAllowed, startup.IsEnabled(LogLevel.Critical));
        }

        allowed = originallyAllowed; // Further changes must not reach the detached logger.
        Assert.AreEqual(!originallyAllowed, startup.IsEnabled(LogLevel.Critical));
        startup.LogCritical("after disposal");
        Assert.AreEqual(!originallyAllowed, File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void ExplicitTeardownPolicyDoesNotConsumeAOneTimeLogAllowance()
    {
        var remaining = 1;
        using var fixture = new LoggingFixture(options =>
            options.StartupTeardownPolicy = level => level == LogLevel.Critical && Volatile.Read(ref remaining) > 0 ? null : false);
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("Clc.Logging.Startup", level =>
            level == LogLevel.Critical && Interlocked.Exchange(ref remaining, 0) == 1);
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
        {
            startup.LogCritical("first cleanup event");
            startup.LogCritical("allowance spent");
        }));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
        }

        startup.LogCritical("still spent after disposal");
        Assert.IsTrue(File.Exists(fixture.TodayFile));
        CollectionAssert.AreEqual(new[] { "first cleanup event" }, fixture.Messages());
    }

    [TestMethod]
    public void ExplicitTeardownPolicyDeniesAfterDependencyClearsItsState()
    {
        DisposablePolicy? policy = null;
        using var fixture = new LoggingFixture(options =>
            options.StartupTeardownPolicy = _ => policy?.Disposed == true ? false : null);
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddSingleton<DisposablePolicy>();
        builder.Logging.AddFilter((_, category, _) => policy?.Allows(category) ?? false);
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
            startup.LogCritical("blocked while disposing")));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            policy = host.Services.GetRequiredService<DisposablePolicy>();
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        }

        Assert.IsTrue(policy.Disposed);
        startup.LogCritical("blocked after disposal");
        Assert.AreEqual(0, policy.ReadsAfterDisposal);
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void ExplicitTeardownPolicyStillHonorsTheSelectedNativeThreshold()
    {
        using var fixture = new LoggingFixture(options => options.StartupTeardownPolicy = _ => true);
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Services.Configure<LoggerFilterOptions>(options =>
            options.Rules.Add(new LoggerFilterRule(null, "Clc.Logging.Startup", LogLevel.Warning, (_, _, _) => false)));
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
        {
            startup.LogInformation("below threshold");
            startup.LogWarning("allowed during disposal");
        }));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
        }

        startup.LogInformation("still below threshold");
        startup.LogWarning("allowed after disposal");
        CollectionAssert.AreEqual(new[] { "allowed during disposal", "allowed after disposal" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnrelatedReloadDuringDisposalRetainsDecisionsForUnchangedRule(bool explicitPolicy)
    {
        using var fixture = new LoggingFixture(options =>
        {
            if (explicitPolicy) { options.StartupTeardownPolicy = _ => null; }
        });
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddSingleton<CriticalOnlyPolicy>();
        LoggerFilterRule? rule = null;
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, provider) =>
        {
            rule ??= new LoggerFilterRule(null, "Clc.Logging.Startup", null,
                (_, _, level) => provider.GetRequiredService<CriticalOnlyPolicy>().Allows(level));
            options.Rules.Add(rule);
        });
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
        {
            builder.Configuration["Unrelated:Enabled"] = "true";
            ((IConfigurationRoot)builder.Configuration).Reload();
            startup.LogCritical("allowed after unrelated reload");
        }));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        }

        startup.LogCritical("allowed after disposal");
        Assert.IsTrue(File.Exists(fixture.TodayFile));
        CollectionAssert.AreEqual(new[] { "allowed after unrelated reload", "allowed after disposal" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitTeardownPolicyFollowsHostLifetimeDisposal(bool web)
    {
        var allowed = true;
        using var fixture = new LoggingFixture(options => options.StartupTeardownPolicy = _ => allowed);
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : fixture.Builder();
        builder.Logging.ClearProviders();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("Clc.Logging.Startup", _ => false);
        builder.Services.AddSingleton<IHostLifetime>(_ => new ShutdownLifetime(() =>
        {
            allowed = false;
            startup.LogCritical("blocked during host lifetime disposal");
        }));

        var host = BuildHost(builder);
        try
        {
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        }
        finally
        {
            if (web) { await ((IAsyncDisposable)host).DisposeAsync(); }
            else { host.Dispose(); }
        }

        Assert.IsFalse(allowed);
        // The caller's state can change again after the policy is frozen.
        allowed = true;
        startup.LogCritical("blocked after host lifetime disposal");
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void ReselectedPredicateDoesNotReviveAnAllowanceFromAnOlderPolicy()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        var includeGuard = false;
        builder.Services.AddSingleton<StartupGate>();
        builder.AddClcLogging(fixture.Logging);
        LoggerFilterRule? broadRule = null;
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, provider) =>
        {
            broadRule ??= new LoggerFilterRule(null, "Clc.Logging", null,
                (_, _, _) => provider.GetRequiredService<StartupGate>().Allow);
            options.Rules.Add(broadRule);
            if (includeGuard)
            {
                options.Rules.Add(new LoggerFilterRule(null, "Clc.Logging.Startup", null, (_, _, _) => false));
            }
        });
        void Reload() => ((IConfigurationRoot)builder.Configuration).Reload();
        builder.Services.AddSingleton(_ => new DisposalAction(() =>
        {
            includeGuard = false;
            Reload();
            startup.LogCritical("blocked during disposal");
        }));

        using (var host = builder.Build())
        {
            _ = host.Services.GetRequiredService<DisposalAction>();
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
            includeGuard = true;
            Reload();
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
            host.Services.GetRequiredService<StartupGate>().Allow = false;
        }

        startup.LogCritical("blocked after disposal");
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    private static IHost BuildHost(IHostApplicationBuilder builder) =>
        builder is WebApplicationBuilder web ? web.Build() : ((HostApplicationBuilder)builder).Build();

    private sealed class StartupGate
    {
        public bool Allow { get; set; } = true;
    }

    private sealed class ShutdownLifetime(Action action) : IHostLifetime, IDisposable
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() => action();
    }

    private static void AddLazyStartupFilter(IServiceCollection services)
    {
        services.AddSingleton<CriticalOnlyPolicy>();
        services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, provider) =>
            options.Rules.Add(new LoggerFilterRule(null, "Clc.Logging.Startup", null,
                (_, _, level) => provider.GetRequiredService<CriticalOnlyPolicy>().Allows(level))));
    }

    private sealed class CriticalOnlyPolicy
    {
        public bool Allows(LogLevel level) => level == LogLevel.Critical;
    }

    private sealed class DisposalAction(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class DisposablePolicy : IHostLifetime, IDisposable
    {
        private readonly HashSet<string> _blocked = ["Clc.Logging.Startup"];
        public bool Disposed { get; private set; }
        public int ReadsAfterDisposal { get; private set; }
        public bool Allows(string? category)
        {
            if (Disposed) { ReadsAfterDisposal++; }
            return category is null || !_blocked.Contains(category);
        }
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose()
        {
            Disposed = true;
            _blocked.Clear();
        }
    }

    private sealed class Lifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [TestMethod]
    public void BuildAndReloadPreserveFirstCriticalAllowance()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        var remaining = 1;
        builder.Logging.AddFilter((_, category, level) => category == "Clc.Logging.Startup"
            && level == LogLevel.Critical && Interlocked.Exchange(ref remaining, 0) == 1);

        using var host = builder.Build();
        ((IConfigurationRoot)builder.Configuration).Reload();
        fixture.Logging.Logger.LogCritical("first real event");
        fixture.Logging.Logger.LogCritical("allowance spent");
        Assert.IsTrue(File.Exists(fixture.TodayFile));
        CollectionAssert.AreEqual(new[] { "first real event" }, fixture.Messages());
    }

    [TestMethod]
    public void StartupPredicateCanResolveTheCompletedHost()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        IHost? observed = null;
        var evaluating = false;
        var reentered = false;
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, services) =>
            options.Rules.Add(new LoggerFilterRule(null, "Clc.Logging.Startup", null, (_, _, level) =>
            {
                if (level != LogLevel.Critical) { return false; }
                if (evaluating) { reentered = true; return false; } // Bound recursion if Build invokes the predicate.
                evaluating = true;
                try { observed = services.GetRequiredService<IHost>(); }
                finally { evaluating = false; }
                return true;
            })));

        using var host = builder.Build();
        Assert.IsNull(observed);
        Assert.IsTrue(fixture.Logging.Logger.IsEnabled(LogLevel.Critical));
        Assert.AreSame(host, observed);
        Assert.IsFalse(reentered);
    }
}
