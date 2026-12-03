using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NLog.Extensions.Logging;
using NLog.Layouts;
using NLog.Targets;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class HostPolicyAndOwnershipTests
{
    private const string Category = "Clc.Logging.Startup";

    [TestMethod]
    [DataRow("")]
    [DataRow("named")]
    public void StockMonitorNotificationsDriveBothLoggers(string name)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var source = new FilterChanges(name);
        var threshold = LogLevel.Information;
        builder.Services.AddSingleton<IOptionsChangeTokenSource<LoggerFilterOptions>>(source);
        builder.Services.Configure<LoggerFilterOptions>(name, options =>
            options.Rules.Add(new LoggerFilterRule(typeof(NLogLoggerProvider).FullName, Category, threshold, null)));
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        foreach (var enabled in new[] { false, true, false })
        {
            threshold = enabled ? LogLevel.Information : LogLevel.None;
            source.Reload();
            AssertAgreement(fixture.Logging, startup, logger, enabled);
        }

        var monitor = host.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>();
        Assert.AreEqual(LogLevel.None, monitor.Get(name).Rules.Single(r => r.ProviderName == typeof(NLogLoggerProvider).FullName).LogLevel);
        if (name.Length > 0) { Assert.IsFalse(monitor.CurrentValue.Rules.Any(r => r.ProviderName == typeof(NLogLoggerProvider).FullName)); }
        CollectionAssert.AreEqual(new[] { "enabled startup", "enabled host" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("named")]
    public void CustomMonitorNotificationPolicyWinsOverCurrentValue(string? name)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var monitor = new FilterMonitor();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        Assert.AreSame(monitor, host.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>());
        foreach (var enabled in new[] { false, true, false })
        {
            var options = Policy(enabled ? LogLevel.Information : LogLevel.None);
            monitor.Notify(options, name);
            AssertAgreement(fixture.Logging, startup, logger, enabled);
            Assert.HasCount(1, options.Rules);
        }
        CollectionAssert.AreEqual(new[] { "enabled startup", "enabled host" }, fixture.Messages());
    }

    [TestMethod]
    public async Task NotificationDuringInitialReadWinsOverTheOlderSnapshot()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new FilterMonitor
        {
            Read = () =>
            {
                reading.TrySetResult();
                resume.Task.GetAwaiter().GetResult();
                return new LoggerFilterOptions();
            }
        };
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        builder.AddClcLogging(fixture.Logging);
        var building = Task.Run(builder.Build);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            monitor.Notify(Policy(LogLevel.None), null);
        }
        finally { resume.SetResult(); }
        using var host = await building.WaitAsync(TimeSpan.FromSeconds(10));
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        AssertAgreement(fixture.Logging, fixture.Logging.Logger, logger, enabled: false);
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShutdownSamplingAllowsReloadUnderTheApplicationLock(bool explicitPolicy)
    {
        var policyLock = new object();
        var sampling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Sample()
        {
            sampling.TrySetResult();
            lock (policyLock) { return true; }
        }

        var fixture = new LoggingFixture(options =>
        {
            if (explicitPolicy) { options.StartupTeardownPolicy = _ => Sample(); }
        });
        var monitor = new FilterMonitor { Read = () => Policy(LogLevel.Information, (_, _, _) => explicitPolicy || Sample()) };
        var builder = fixture.Builder();
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        builder.AddClcLogging(fixture.Logging);
        var host = builder.Build();
        var reload = Task.Run(() =>
        {
            lock (policyLock)
            {
                lockHeld.SetResult();
                sampling.Task.GetAwaiter().GetResult();
                var replacement = Policy(LogLevel.None);
                monitor.Read = () => replacement;
                monitor.Notify(replacement, Options.DefaultName);
            }
        });
        await lockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var dispose = Task.Run(host.Dispose);
        await Task.WhenAll(reload, dispose).WaitAsync(TimeSpan.FromSeconds(10));

        using var completedFixture = fixture;
        var startup = fixture.Logging.Logger;
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        startup.LogCritical("superseded policy must stay disabled");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BothLoggersHonorAPolicyPublishedWhileTheNativeFactoryIsBlocked(bool initiallyEnabled)
    {
        using var fixture = new LoggingFixture();
        using var provider = new BlockingProvider();
        var builder = fixture.Builder();
        var monitor = new FilterMonitor { Read = () => Policy(initiallyEnabled ? LogLevel.Information : LogLevel.None) };
        builder.Logging.AddProvider(provider);
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var native = factory.CreateLogger(Category);
        Assert.AreEqual(initiallyEnabled, native.IsEnabled(LogLevel.Information));
        var creating = Task.Run(() => factory.CreateLogger(BlockingProvider.Category));
        Task? dispatching = null;
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            dispatching = Task.Run(() => monitor.Notify(Policy(LogLevel.Trace), Options.DefaultName));
            Assert.IsTrue(SpinWait.SpinUntil(() => startup.IsEnabled(LogLevel.Trace), TimeSpan.FromSeconds(10)));
            Assert.IsFalse(dispatching.IsCompleted);
            Assert.IsTrue(native.IsEnabled(LogLevel.Trace));

            // The stock factory is still blocked, including when the restrictive notification returns.
            monitor.Notify(Policy(LogLevel.None), Options.DefaultName);
            Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
            Assert.IsFalse(native.IsEnabled(LogLevel.Information));
            startup.LogInformation("disabled startup after the notification");
            native.LogInformation("disabled host after the notification");
            Assert.IsFalse(File.Exists(fixture.TodayFile));

            await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
            startup.LogInformation("disabled after the queued restriction");
            Assert.IsFalse(File.Exists(fixture.TodayFile));
        }
        finally
        {
            provider.Release.SetResult();
            await creating.WaitAsync(TimeSpan.FromSeconds(10));
            if (dispatching is not null) { await dispatching.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetainedProviderHonorsARestrictionWhileNativeRefreshIsBlocked(bool reloadFromProvider)
    {
        using var fixture = new LoggingFixture();
        using var provider = new BlockingProvider(record: true);
        var builder = fixture.Builder();
        var monitor = new FilterMonitor { Read = () => new LoggerFilterOptions { MinLevel = LogLevel.Information } };
        builder.Logging.AddProvider(provider);
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var restricted = factory.CreateLogger(Category);
        var permitted = factory.CreateLogger("Permitted");
        var startup = fixture.Logging.Logger;
        Assert.IsTrue(restricted.IsEnabled(LogLevel.Information));

        var creating = Task.Run(() => factory.CreateLogger(BlockingProvider.Category));
        Task? dispatching = null;
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            dispatching = Task.Run(() => monitor.Notify(new LoggerFilterOptions { MinLevel = LogLevel.Trace }, Options.DefaultName));
            Assert.IsTrue(SpinWait.SpinUntil(() => startup.IsEnabled(LogLevel.Trace), TimeSpan.FromSeconds(10)));
            Assert.IsFalse(dispatching.IsCompleted);

            void PublishRestriction()
            {
                var policy = new LoggerFilterOptions { MinLevel = LogLevel.None };
                policy.Rules.Add(new LoggerFilterRule(BlockingProvider.Alias, "Permitted", LogLevel.Information,
                    (name, _, _) => name == typeof(BlockingProvider).FullName));
                monitor.Notify(policy, Options.DefaultName);
                Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
                Assert.IsFalse(restricted.IsEnabled(LogLevel.Information));
                restricted.LogInformation("disabled retained event");
                Assert.AreEqual(0, provider.Events);
                Assert.IsFalse(File.Exists(fixture.TodayFile));
                Assert.IsTrue(permitted.IsEnabled(LogLevel.Information));
                permitted.LogInformation("permitted retained event");
                Assert.AreEqual(1, provider.Events);
            }

            if (reloadFromProvider)
            {
                provider.BeforeReturn = PublishRestriction;
                provider.Release.SetResult();
                await creating.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else { PublishRestriction(); }
        }
        finally
        {
            provider.Release.TrySetResult();
            await creating.WaitAsync(TimeSpan.FromSeconds(10));
            if (dispatching is not null) { await dispatching.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }

    [TestMethod]
    public async Task RetainedNLogScopeObeysARestrictionBeforeNativeRefresh()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new SimpleLayout("${message}|${scopeproperty:Context}"));
        using var sink = new NLog.LogFactory { AutoShutdown = false };
        sink.Configuration = new NLog.Config.LoggingConfiguration(sink);
        using var retained = new NLogLoggerProvider(new NLogProviderOptions { IncludeScopes = true }, sink);
        using var blocking = new BlockingProvider();
        var (builder, monitor) = PrepareBlockedScopeTest(fixture, blocking);
        builder.Logging.AddProvider(retained);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var restricted = factory.CreateLogger("NoScope");
        var allowed = factory.CreateLogger("OtherCategory");
        Assert.IsTrue(restricted.IsEnabled(LogLevel.Information));

        await WithBlockedNativeRefresh(blocking, factory, fixture.Logging.Logger, monitor, () =>
        {
            var policy = new LoggerFilterOptions { MinLevel = LogLevel.Information };
            policy.Rules.Add(new LoggerFilterRule(null, "NoScope", LogLevel.None, null));
            monitor.Notify(policy, Options.DefaultName);
            Assert.IsFalse(restricted.IsEnabled(LogLevel.Information));
            using var scope = restricted.BeginScope(new Dictionary<string, object?> { ["Context"] = "denied scope" });
            allowed.LogInformation("during refresh");
        });

        Assert.AreEqual("during refresh|", fixture.Lines().Single());
    }

    [TestMethod]
    public async Task ExternalScopeCaptureCanBeDisabledBeforeNativeRefresh()
    {
        using var fixture = new LoggingFixture();
        using var retained = new ExternalScopeRecorder();
        using var blocking = new BlockingProvider();
        var (builder, monitor) = PrepareBlockedScopeTest(fixture, blocking);
        builder.Logging.AddProvider(retained);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var logger = factory.CreateLogger("ExternalScopes");
        using (logger.BeginScope("captured"))
        {
            logger.LogInformation("before");
            Assert.AreEqual("captured", retained.RecordedScope);
        }

        await WithBlockedNativeRefresh(blocking, factory, fixture.Logging.Logger, monitor, () =>
        {
            monitor.Notify(new LoggerFilterOptions { MinLevel = LogLevel.Information, CaptureScopes = false }, Options.DefaultName);
            using var scope = logger.BeginScope("disabled");
            logger.LogInformation("during refresh");
            Assert.IsNull(retained.RecordedScope);
            using (retained.Push("provider context"))
            {
                logger.LogInformation("with a provider scope during refresh");
                Assert.AreEqual("provider context", retained.RecordedScope);
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ProviderCreatedScopesRemainAvailableWithCallerCaptureDisabled(bool addAfterBuild)
    {
        using var fixture = new LoggingFixture();
        using var retained = new ExternalScopeRecorder();
        var builder = fixture.Builder();
        builder.Services.Configure<LoggerFilterOptions>(options => options.CaptureScopes = false);
        if (!addAfterBuild) { builder.Logging.AddProvider(retained); }
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        if (addAfterBuild) { factory.AddProvider(retained); }

        var logger = factory.CreateLogger("ProviderScopes");
        using var callerScope = logger.BeginScope("caller context");
        logger.LogInformation("without a provider scope");
        Assert.IsNull(retained.RecordedScope);
        using (retained.Push("provider context"))
        {
            logger.LogInformation("with a provider scope");
            Assert.AreEqual("provider context", retained.RecordedScope);
        }
        logger.LogInformation("after the provider scope");
        Assert.IsNull(retained.RecordedScope);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GuardedFactoryAppliesScopeCaptureToProvidersAddedAfterBuild(bool captureScopes)
    {
        using var fixture = new LoggingFixture(options => options.Layout = new SimpleLayout("${message}|${scopeproperty:Context}"));
        using var sink = new NLog.LogFactory { AutoShutdown = false };
        sink.Configuration = new NLog.Config.LoggingConfiguration(sink);
        var builder = fixture.Builder();
        builder.Services.Configure<LoggerFilterOptions>(options => options.CaptureScopes = captureScopes);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        Assert.IsFalse(factory is LoggerFactory);
        Assert.AreSame(factory, host.Services.GetServices<ILoggerFactory>().Single());

        var external = new ExternalScopeRecorder();
        factory.AddProvider(new NLogLoggerProvider(new NLogProviderOptions { IncludeScopes = true }, sink));
        factory.AddProvider(external);

        var logger = factory.CreateLogger("LateScopes");
        using (logger.BeginScope(new Dictionary<string, object?> { ["Context"] = "property" }))
        using (logger.BeginScope("external scope"))
        {
            logger.LogInformation("event");
        }

        Assert.AreEqual(captureScopes ? "event|property" : "event|", fixture.Lines().Single());
        Assert.AreEqual(captureScopes ? "external scope" : null, external.RecordedScope);
        host.Dispose();
        Assert.IsTrue(external.Disposed);
    }

    [TestMethod]
    public async Task ScopeReenablementTakesEffectBeforeNativeRefresh()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new SimpleLayout("${message}|${scopeproperty:Context}"));
        var retained = new ExternalScopeRecorder();
        using var blocking = new BlockingProvider();
        var (builder, monitor) = PrepareBlockedScopeTest(fixture, blocking);
        monitor.Read = () => new LoggerFilterOptions { MinLevel = LogLevel.Information, CaptureScopes = false };
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.AddProvider(retained);
        var logger = factory.CreateLogger("ReenabledScopes");
        using (logger.BeginScope("disabled"))
        {
            logger.LogInformation("before");
            Assert.IsNull(retained.RecordedScope);
        }

        await WithBlockedNativeRefresh(blocking, factory, fixture.Logging.Logger, monitor, () =>
        {
            monitor.Notify(new LoggerFilterOptions { MinLevel = LogLevel.Information, CaptureScopes = true }, Options.DefaultName);
            using var property = logger.BeginScope(new Dictionary<string, object?> { ["Context"] = "enabled property" });
            using var scope = logger.BeginScope("enabled scope");
            logger.LogInformation("during refresh");
            Assert.AreEqual("enabled scope", retained.RecordedScope);
        });

        CollectionAssert.AreEqual(new[] { "before|", "during refresh|enabled property" }, fixture.Lines());
        host.Dispose();
        Assert.IsTrue(retained.Disposed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AmbiguousProviderAliasesFailClosedUntilTheNativeRefresh(bool addAfterBuild)
    {
        using var fixture = new LoggingFixture();
        using var allowed = CreateAliasedProvider("AllowedProbe");
        using var denied = CreateAliasedProvider("DeniedProbe");
        using var blocking = new BlockingProvider();
        var (builder, monitor) = PrepareBlockedScopeTest(fixture, blocking);
        builder.Logging.AddProvider(allowed);
        if (!addAfterBuild) { builder.Logging.AddProvider(denied); }
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        if (addAfterBuild) { factory.AddProvider(denied); }
        var logger = factory.CreateLogger("AliasSelection");

        await WithBlockedNativeRefresh(blocking, factory, fixture.Logging.Logger, monitor, () =>
        {
            var policy = new LoggerFilterOptions { MinLevel = LogLevel.Information };
            policy.Rules.Add(new LoggerFilterRule("DeniedProbe", "AliasSelection", LogLevel.None, null));
            monitor.Notify(policy, Options.DefaultName);
            logger.LogInformation("during refresh");
            Assert.AreEqual(0, allowed.Events);
            Assert.AreEqual(0, denied.Events);
        });

        logger.LogInformation("after refresh");
        Assert.AreEqual(1, allowed.Events);
        Assert.AreEqual(0, denied.Events);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MalformedRetainedProviderReloadKeepsPreviousPolicy(bool addAfterBuild)
    {
        const string alias = "RetainedReloadProbe";
        const string malformedRule = "Logging:" + alias + ":LogLevel:*broken*";
        const string defaultRule = "Logging:LogLevel:Default";
        using var fixture = new LoggingFixture();
        using var first = CreateAliasedProvider("OtherReloadProbe");
        using var retained = CreateAliasedProvider(alias);
        var builder = fixture.Builder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [defaultRule] = "Information" });
        builder.Logging.AddProvider(first);
        if (!addAfterBuild) { builder.Logging.AddProvider(retained); }
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        if (addAfterBuild) { factory.AddProvider(retained); }
        var logger = factory.CreateLogger(Category);
        var startup = fixture.Logging.Logger;
        logger.LogInformation("before malformed reload");

        var configuration = (IConfigurationRoot)builder.Configuration;
        configuration[defaultRule] = "None";
        configuration[malformedRule] = "None";
        var failure = Assert.ThrowsExactly<AggregateException>(configuration.Reload);
        Assert.IsTrue(failure.Flatten().InnerExceptions.Any(error =>
            error is InvalidOperationException && error.Message.Contains("wildcard", StringComparison.OrdinalIgnoreCase)));

        Assert.IsTrue(startup.IsEnabled(LogLevel.Information));
        Assert.IsTrue(logger.IsEnabled(LogLevel.Information));
        startup.LogInformation("startup retained previous policy");
        logger.LogInformation("host retained previous policy");
        Assert.AreEqual(2, first.Events);
        Assert.AreEqual(2, retained.Events);

        configuration[malformedRule] = null;
        configuration[defaultRule] = "Warning";
        configuration["Logging:" + alias + ":LogLevel:" + Category] = "None";
        configuration.Reload();
        Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
        Assert.IsFalse(logger.IsEnabled(LogLevel.Information));
        logger.LogInformation("disabled after corrected reload");
        logger.LogWarning("other providers accepted corrected policy");
        Assert.AreEqual(3, first.Events);
        Assert.AreEqual(2, retained.Events);
        CollectionAssert.AreEqual(new[] { "before malformed reload", "startup retained previous policy",
            "host retained previous policy", "other providers accepted corrected policy" }, fixture.Messages());
    }

    [TestMethod]
    public async Task MalformedRetainedProviderReloadDuringBuildKeepsPreviousStartupPolicy()
    {
        const string alias = "RetainedBuildProbe";
        const string defaultRule = "Logging:LogLevel:Default";
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder(new() { [defaultRule] = "Information" });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddSingleton<ILoggerProvider>(_ =>
        {
            entered.SetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            return CreateAliasedProvider(alias);
        });
        builder.AddClcLogging(fixture.Logging);
        var startup = fixture.Logging.Logger;
        Assert.IsTrue(startup.IsEnabled(LogLevel.Information));
        var building = Task.Run(builder.Build);
        bool enabledAfterReload;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var configuration = (IConfigurationRoot)builder.Configuration;
            configuration[defaultRule] = "None";
            configuration["Logging:" + alias + ":LogLevel:*broken*"] = "None";
            configuration.Reload();
            enabledAfterReload = startup.IsEnabled(LogLevel.Information);
        }
        finally { release.SetResult(); }

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            using var host = await building.WaitAsync(TimeSpan.FromSeconds(10));
        });
        StringAssert.Contains(failure.Message, "wildcard");
        Assert.IsTrue(enabledAfterReload);
        Assert.IsTrue(startup.IsEnabled(LogLevel.Information));
        startup.LogInformation("startup retained previous policy after failed build");
        CollectionAssert.AreEqual(new[] { "startup retained previous policy after failed build" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("", true)]
    [DataRow(DerivedAliasProvider.Alias, false)]
    [DataRow(DerivedAliasProvider.Alias, true)]
    public void RetainedProviderIgnoresAliasesTheNativeFactoryIgnores(string alias, bool addAfterBuild)
    {
        using var fixture = new LoggingFixture();
        using AliasProbeProvider retained = alias.Length == 0 ? new EmptyAliasProvider() : new DerivedAliasProvider();
        var builder = fixture.Builder();
        if (!addAfterBuild) { builder.Logging.AddProvider(retained); }
        builder.Services.Configure<LoggerFilterOptions>(options =>
        {
            options.MinLevel = LogLevel.None;
            options.Rules.Add(new LoggerFilterRule(alias, Category, LogLevel.Information, null));
        });
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        if (addAfterBuild) { factory.AddProvider(retained); }

        var logger = factory.CreateLogger(Category);
        Assert.IsFalse(logger.IsEnabled(LogLevel.Information));
        logger.LogInformation("ignored alias must not enable logging");
        Assert.AreEqual(0, retained.Events);
    }

    private static (HostApplicationBuilder Builder, FilterMonitor Monitor) PrepareBlockedScopeTest(
        LoggingFixture fixture, BlockingProvider blocking)
    {
        var builder = fixture.Builder();
        var monitor = new FilterMonitor { Read = () => new LoggerFilterOptions { MinLevel = LogLevel.Information } };
        builder.Logging.AddProvider(blocking);
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        builder.AddClcLogging(fixture.Logging);
        return (builder, monitor);
    }

    private static async Task WithBlockedNativeRefresh(BlockingProvider blocking, ILoggerFactory factory, ILogger startup,
        FilterMonitor monitor, Action afterBlock)
    {
        var creating = Task.Run(() => factory.CreateLogger(BlockingProvider.Category));
        Task? dispatching = null;
        try
        {
            await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var captureScopes = monitor.CurrentValue.CaptureScopes;
            dispatching = Task.Run(() => monitor.Notify(new LoggerFilterOptions
            {
                MinLevel = LogLevel.Trace,
                CaptureScopes = captureScopes
            }, Options.DefaultName));
            Assert.IsTrue(SpinWait.SpinUntil(() => startup.IsEnabled(LogLevel.Trace), TimeSpan.FromSeconds(10)));
            Assert.IsFalse(dispatching.IsCompleted);
            afterBlock();
        }
        finally
        {
            blocking.Release.SetResult();
            await creating.WaitAsync(TimeSpan.FromSeconds(10));
            if (dispatching is not null) { await dispatching.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }

    private static AliasProbeProvider CreateAliasedProvider(string alias)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(alias), AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule(alias).DefineType("Probe.SameName", TypeAttributes.Public, typeof(AliasProbeProvider));
        type.SetCustomAttribute(new CustomAttributeBuilder(typeof(ProviderAliasAttribute).GetConstructor([typeof(string)])!, [alias]));
        return (AliasProbeProvider)Activator.CreateInstance(type.CreateType()!)!;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LiveDenialTakesPrecedenceOverAnEarlierShutdownSample(bool explicitPolicy)
    {
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = true;
        bool Decide(LogLevel level)
        {
            if (level == LogLevel.Warning)
            {
                sampled.TrySetResult();
                resume.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            return Volatile.Read(ref allow);
        }

        using var fixture = new LoggingFixture(options =>
        {
            if (explicitPolicy) { options.StartupTeardownPolicy = level => Decide(level); }
        });
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter(Category, level => explicitPolicy || Decide(level));
        using var host = builder.Build();
        var startup = fixture.Logging.Logger;
        var shuttingDown = Task.Run(host.Dispose);
        try
        {
            await sampled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Volatile.Write(ref allow, false);
            Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
        }
        finally
        {
            resume.SetResult();
            await shuttingDown.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
        startup.LogInformation("disabled by the newer live decision");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void CallerRetainsTheFinalFilterWhenNativeFactoryConstructionFails()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter(Category, LogLevel.None);
        builder.Services.Configure<LoggerFactoryOptions>(options =>
            options.ActivityTrackingOptions = (ActivityTrackingOptions)int.MaxValue);

        Assert.ThrowsExactly<ArgumentException>(() => builder.Build());
        Assert.IsFalse(startup.IsEnabled(LogLevel.Information));
        startup.LogInformation("disabled after failed factory construction");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    public async Task ThrowingServiceDisposalClosesOnlyThePackageOwnedInstance(bool web, bool async, bool conflict)
    {
        using var fixture = new LoggingFixture();
        using var unrelated = new LoggingFixture();
        var directory = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : fixture.Builder();
        builder.Logging.ClearProviders();
        var layout = new TrackingLayout();
        var target = new TrackingTarget();
        builder.AddClcLogging(ConfigurationFixture.Paths(directory), options =>
        {
            options.Layout = layout;
            options.ConfigureNLog = configuration =>
            {
                configuration.AddTarget("tracking", target);
                configuration.AddRuleForAllLevels(target, Category);
            };
        });
        if (conflict) { builder.Services.AddSingleton(unrelated.Logging); }
        builder.Services.AddSingleton<ThrowingDisposer>(_ => async ? new AsyncThrowingDisposer() : new ThrowingDisposer());
        var host = BuildHost(builder);
        var owned = host.Services.GetServices<ClcLogging>().First();
        Assert.AreSame(conflict ? unrelated.Logging : owned, host.Services.GetRequiredService<ClcLogging>());
        Assert.IsTrue(owned.Logger.IsEnabled(LogLevel.Critical));
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        logger.LogCritical("package-owned output");
        var throwing = host.Services.GetRequiredService<ThrowingDisposer>();

        if (async)
        {
            Assert.AreSame(throwing.Failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ((IAsyncDisposable)host).DisposeAsync().AsTask()));
        }
        else { Assert.AreSame(throwing.Failure, Assert.ThrowsExactly<InvalidOperationException>(host.Dispose)); }
        host.Dispose();

        if (OperatingSystem.IsWindows())
        {
            using var released = new FileStream(fixture.TodayFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owned.Logger);
        Assert.AreEqual(1, layout.Closures);
        Assert.AreEqual(1, target.Closures);
        Assert.IsFalse(File.Exists(unrelated.TodayFile));
        Assert.IsTrue(unrelated.Logging.Logger.IsEnabled(LogLevel.Critical));
        using var replacement = ClcLogging.CreateForDirectory(directory);
        var replacementBuilder = fixture.Builder();
        replacementBuilder.AddClcLogging(replacement);
        using var replacementHost = replacementBuilder.Build();
        replacement.Logger.LogCritical("replacement output");
        CollectionAssert.AreEqual(new[] { "package-owned output", "replacement output" }, fixture.Messages());
    }

    [TestMethod]
    public void FailedBuildClosesThePackageInstanceEvenWithAnotherRegistrationAndNoProvider()
    {
        using var fixture = new LoggingFixture();
        using var unrelated = new LoggingFixture();
        var builder = fixture.Builder();
        var directory = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        var layout = new TrackingLayout();
        builder.AddClcLogging(ConfigurationFixture.Paths(directory), options => options.Layout = layout);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(unrelated.Logging);
        builder.Services.AddSingleton<IHostLifetime>(services =>
        {
            var owned = services.GetServices<ClcLogging>().First();
            owned.Logger.LogCritical("package-owned construction output");
            throw new InvalidOperationException("lifetime construction failed");
        });

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        Assert.AreEqual("lifetime construction failed", failure.Message);
        Assert.AreEqual(1, layout.Closures);
        CollectionAssert.AreEqual(new[] { "package-owned construction output" }, fixture.Messages());
        Assert.IsTrue(unrelated.Logging.Logger.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(unrelated.TodayFile));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerLoggingSurvivesExceptionalDisposal(bool web)
    {
        using var fixture = new LoggingFixture();
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : fixture.Builder();
        builder.Logging.ClearProviders();
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter(Category, LogLevel.Warning);
        builder.Services.AddSingleton<ThrowingDisposer>();
        var host = BuildHost(builder);
        var throwing = host.Services.GetRequiredService<ThrowingDisposer>();

        Assert.AreSame(throwing.Failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ((IAsyncDisposable)host).DisposeAsync().AsTask()));
        Assert.IsFalse(fixture.Logging.Logger.IsEnabled(LogLevel.Information));
        fixture.Logging.Logger.LogCritical("caller output after failure");
        CollectionAssert.AreEqual(new[] { "caller output after failure" }, fixture.Messages());
    }

    [TestMethod]
    public void DisposalReportsBothHostAndFilterCleanupFailuresAndClosesTargets()
    {
        using var fixture = new LoggingFixture();
        var monitorFailure = new InvalidOperationException("subscription disposal failed");
        var monitor = new FilterMonitor { OnUnsubscribe = () => throw monitorFailure };
        var builder = fixture.Builder();
        var layout = new TrackingLayout();
        builder.Services.AddSingleton<IOptionsMonitor<LoggerFilterOptions>>(monitor);
        builder.Services.AddSingleton<ThrowingDisposer>();
        builder.AddClcLogging(ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!),
            options => options.Layout = layout);
        var host = builder.Build();
        var throwing = host.Services.GetRequiredService<ThrowingDisposer>();

        var errors = Assert.ThrowsExactly<AggregateException>(host.Dispose).InnerExceptions;
        CollectionAssert.AreEqual(new Exception[] { throwing.Failure, monitorFailure }, errors.ToArray());
        Assert.AreEqual(1, layout.Closures);
    }

    [TestMethod]
    public void DelegateFactoryFailsBeforeItsIndependentFilteringCanBeUsed()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddSingleton<ILoggerFactory>(_ => throw new InvalidOperationException("factory should not run"));
        var failure = Assert.ThrowsExactly<NotSupportedException>(() => builder.Build());
        StringAssert.Contains(failure.Message, "Microsoft LoggerFactory");
    }

    private static IHost BuildHost(IHostApplicationBuilder builder) =>
        builder is WebApplicationBuilder app ? app.Build() : ((HostApplicationBuilder)builder).Build();

    private static LoggerFilterOptions Policy(LogLevel level, Func<string?, string?, LogLevel, bool>? predicate = null) =>
        new() { Rules = { new LoggerFilterRule(typeof(NLogLoggerProvider).FullName, Category, level, predicate) } };

    private static void AssertAgreement(ClcLogging logging, ILogger startup, ILogger host, bool enabled)
    {
        Assert.AreEqual(enabled, host.IsEnabled(LogLevel.Critical));
        Assert.AreEqual(enabled, startup.IsEnabled(LogLevel.Critical));
        Assert.AreEqual(enabled, logging.Logger.IsEnabled(LogLevel.Critical));
        startup.LogCritical(enabled ? "enabled startup" : "disabled startup");
        host.LogCritical(enabled ? "enabled host" : "disabled host");
    }

    private sealed class FilterChanges(string name) : IOptionsChangeTokenSource<LoggerFilterOptions>
    {
        private CancellationTokenSource _next = new();
        public string Name => name;
        public IChangeToken GetChangeToken() => new CancellationChangeToken(_next.Token);
        public void Reload()
        {
            using var previous = Interlocked.Exchange(ref _next, new CancellationTokenSource());
            previous.Cancel();
        }
    }

    [ProviderAlias(Alias)]
    private sealed class BlockingProvider(bool record = false) : ILoggerProvider
    {
        public const string Category = "BlockNativeFactory";
        public const string Alias = "BlockingTestProvider";
        public int Events { get; private set; }
        public Action? BeforeReturn { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string category)
        {
            if (category == Category)
            {
                Entered.SetResult();
                Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                BeforeReturn?.Invoke();
            }
            return record ? new RecordingLogger(this) : NullLogger.Instance;
        }

        public void Dispose() { }

        private sealed class RecordingLogger(BlockingProvider provider) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => true;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => provider.Events++;
        }
    }

    public class AliasProbeProvider : ILoggerProvider, ILogger
    {
        public int Events { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Events++;
    }

    [ProviderAlias("")]
    private sealed class EmptyAliasProvider : AliasProbeProvider;

    private sealed class DerivedAliasAttribute() : ProviderAliasAttribute(DerivedAliasProvider.Alias);

    [DerivedAlias]
    private sealed class DerivedAliasProvider : AliasProbeProvider
    {
        public const string Alias = "DerivedAliasProbe";
    }

    private sealed class ExternalScopeRecorder : ILoggerProvider, ISupportExternalScope, ILogger
    {
        private IExternalScopeProvider? _scopes;
        public string? RecordedScope { get; private set; }
        public bool Disposed { get; private set; }
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public IDisposable Push(string scope) => _scopes!.Push(scope);
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() => Disposed = true;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            RecordedScope = null;
            _scopes?.ForEachScope((scope, recorder) => recorder.RecordedScope = scope as string, this);
        }
    }

    private sealed class FilterMonitor : IOptionsMonitor<LoggerFilterOptions>
    {
        private event Action<LoggerFilterOptions, string?>? Changed;
        public Func<LoggerFilterOptions> Read { get; set; } = () => new();
        public Action? OnUnsubscribe { get; init; }
        public LoggerFilterOptions CurrentValue => Read();
        public LoggerFilterOptions Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<LoggerFilterOptions, string?> listener)
        {
            Changed += listener;
            return new Subscription(() =>
            {
                Changed -= listener;
                OnUnsubscribe?.Invoke();
            });
        }

        public void Notify(LoggerFilterOptions options, string? name) => Changed?.Invoke(options, name);

        private sealed class Subscription(Action unsubscribe) : IDisposable
        {
            public void Dispose() => unsubscribe();
        }
    }

    private sealed class TrackingLayout : Layout
    {
        public int Closures { get; private set; }
        protected override string GetFormattedMessage(NLog.LogEventInfo logEvent) => "test - " + logEvent.FormattedMessage;
        protected override void CloseLayout() => Closures++;
    }

    private sealed class TrackingTarget : Target
    {
        public int Closures { get; private set; }
        protected override void CloseTarget() => Closures++;
    }

    private class ThrowingDisposer : IDisposable
    {
        public InvalidOperationException Failure { get; } = new("disposal failed");
        public void Dispose() => throw Failure;
    }

    private sealed class AsyncThrowingDisposer : ThrowingDisposer, IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(Failure);
    }
}
