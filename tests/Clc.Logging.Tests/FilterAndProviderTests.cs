using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NLog.Extensions.Logging;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class FilterAndProviderTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HostConfigurationDoesNotOverrideEarlierApplicationFilters(bool disableDefaults)
    {
        using var fixture = new LoggingFixture();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = disableDefaults });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:App"] = "Error",
            ["Logging:NLog:LogLevel:ProviderApp"] = "Error"
        });
        builder.Logging.AddFilter("App", LogLevel.Debug)
            .AddFilter<NLogLoggerProvider>("ProviderApp", LogLevel.Debug);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("App").LogDebug("earlier application filter");
        factory.CreateLogger("ProviderApp").LogDebug("earlier provider filter");
        CollectionAssert.AreEquivalent(new[] { "earlier application filter", "earlier provider filter" }, fixture.Messages());
    }

    [TestMethod]
    public void UnrelatedConfigurationDoesNotSuppressStandardLoggingBindingAndBothSectionsReload()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder(new()
        {
            ["OtherLogging:LogLevel:OtherApp"] = "Warning",
            ["Logging:LogLevel:App"] = "Error"
        });
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("OtherLogging"));
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var app = factory.CreateLogger("App");
        var other = factory.CreateLogger("OtherApp");
        app.LogInformation("hidden");
        app.LogError("app error");
        other.LogInformation("hidden");
        other.LogWarning("other warning");
        CollectionAssert.AreEquivalent(new[] { "app error", "other warning" }, fixture.Messages());

        builder.Configuration["Logging:LogLevel:App"] = "Information";
        builder.Configuration["OtherLogging:LogLevel:OtherApp"] = "None";
        ((IConfigurationRoot)builder.Configuration).Reload();
        app.LogInformation("app reloaded");
        other.LogCritical("hidden");
        CollectionAssert.AreEquivalent(new[] { "app error", "other warning", "app reloaded" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void ApplicationFiltersBeforeOrAfterRegistrationWinWithUnrelatedConfiguration(bool disableDefaults, bool after)
    {
        using var fixture = new LoggingFixture();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = disableDefaults });
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OtherLogging:LogLevel:OtherApp"] = "Error",
            ["Logging:LogLevel:App"] = "Error",
            ["Logging:NLog:LogLevel:ProviderApp"] = "Error"
        });
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("OtherLogging"));
        if (!after)
        {
            builder.Logging.AddFilter("App", LogLevel.Debug)
                .AddFilter<NLogLoggerProvider>("ProviderApp", LogLevel.Debug);
        }
        builder.AddClcLogging(fixture.Logging);
        if (after)
        {
            builder.Logging.AddFilter("App", LogLevel.Debug)
                .AddFilter<NLogLoggerProvider>("ProviderApp", LogLevel.Debug);
        }
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("App").LogDebug("application filter");
        factory.CreateLogger("ProviderApp").LogDebug("provider filter");
        CollectionAssert.AreEquivalent(new[] { "application filter", "provider filter" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StandardHostFilteringDoesNotDuplicateEventsOrAccumulateRulesOnReload(bool addClcLogging)
    {
        using var fixture = new LoggingFixture();
        using var provider = new RecordingProvider();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:App"] = "Error",
            ["Logging:LogLevel:EarlierApp"] = "Error",
            ["Logging:LogLevel:LaterApp"] = "Error"
        });
        builder.Logging.ClearProviders().AddProvider(provider).AddFilter("EarlierApp", LogLevel.Debug);
        if (addClcLogging) { builder.AddClcLogging(fixture.Logging); }
        builder.Logging.AddFilter("LaterApp", LogLevel.Debug);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var app = factory.CreateLogger("App");
        var earlier = factory.CreateLogger("EarlierApp");
        var later = factory.CreateLogger("LaterApp");
        app.LogInformation("hidden");
        app.LogError("app error");
        earlier.LogDebug("earlier filter");
        later.LogDebug("later filter");
        var expected = new List<string> { "app error", "earlier filter", "later filter" };
        CollectionAssert.AreEqual(expected, provider.Messages);
        if (addClcLogging) { CollectionAssert.AreEqual(expected, fixture.Messages()); }

        var filters = host.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>();
        var ruleCount = filters.CurrentValue.Rules.Count;
        for (var reload = 0; reload < 3; reload++)
        {
            builder.Configuration["Logging:LogLevel:App"] = reload % 2 == 0 ? "Information" : "Error";
            ((IConfigurationRoot)builder.Configuration).Reload();
            Assert.AreEqual(ruleCount, filters.CurrentValue.Rules.Count);
            Assert.AreEqual(reload % 2 == 0, app.IsEnabled(LogLevel.Information));
            app.LogInformation($"app reload {reload}");
            earlier.LogDebug($"earlier reload {reload}");
            later.LogDebug($"later reload {reload}");
            if (reload % 2 == 0) { expected.Add($"app reload {reload}"); }
            expected.Add($"earlier reload {reload}");
            expected.Add($"later reload {reload}");
            CollectionAssert.AreEqual(expected, provider.Messages);
            if (addClcLogging) { CollectionAssert.AreEqual(expected, fixture.Messages()); }
        }
    }

    [TestMethod]
    [DataRow("MyApp.*", "MyApp.Component")]
    [DataRow("*MyApp", "Component.MyApp")]
    [DataRow("MyApp.*Service", "MyApp.ComponentService")]
    public void GeneralWildcardsLeaveAllCategoriesToNativeFiltering(string wildcard, string applicationCategory)
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new() { [$"Logging:LogLevel:{wildcard}"] = "Trace" });
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger(applicationCategory).LogTrace("application trace");
        factory.CreateLogger("Microsoft.Component").LogInformation("microsoft information");
        factory.CreateLogger("Microsoft.Component").LogWarning("microsoft warning");
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogDebug("hidden");
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogInformation("lifetime information");
        factory.CreateLogger("System.Net.Http.HttpClient").LogInformation("http information");
        factory.CreateLogger("System.Net.Http.HttpClient").LogWarning("http warning");
        CollectionAssert.AreEquivalent(new[]
        {
            "application trace", "microsoft information", "microsoft warning", "lifetime information", "http information", "http warning"
        }, fixture.Messages());
    }

    [TestMethod]
    [DataRow("Microsoft*", "Microsoft.Component")]
    [DataRow("*Lifetime", "Microsoft.Hosting.Lifetime")]
    [DataRow("mIcRoSoFt.*Lifetime", "Microsoft.Hosting.Lifetime")]
    [DataRow("System.*Http", "System.Net.Http")]
    [DataRow("*", "Microsoft.Component")]
    [DataRow("*", "Microsoft.Hosting.Lifetime")]
    [DataRow("*", "System.Net.Http.HttpClient")]
    public void MatchingWildcardsOverrideConventionalDefaults(string wildcard, string category)
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new() { [$"Logging:LogLevel:{wildcard}"] = "Trace" });
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category).LogTrace("explicit wildcard");
        CollectionAssert.AreEqual(new[] { "explicit wildcard" }, fixture.Messages());
    }

    [TestMethod]
    public void ProviderWildcardDoesNotSuppressOtherProvidersConventionalDefaults()
    {
        using var fixture = new LoggingFixture();
        using var provider = new RecordingProvider();
        var builder = fixture.Builder();
        builder.Logging.AddProvider(provider).AddFilter<NLogLoggerProvider>("Microsoft*", LogLevel.Trace);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Component");
        logger.LogTrace("provider trace");
        logger.LogInformation("provider information");
        logger.LogWarning("shared warning");
        CollectionAssert.AreEqual(new[] { "shared warning" }, provider.Messages);
        CollectionAssert.AreEqual(new[] { "provider trace", "provider information", "shared warning" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExplicitCategoryFiltersRetainNativePrecedenceOverWildcards(bool after)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder(new()
        {
            ["Logging:LogLevel:Microsoft*"] = "Trace",
            ["Logging:LogLevel:System.*Http"] = "Trace"
        });
        if (!after) { builder.Logging.AddFilter("Microsoft.Component", LogLevel.Error).AddFilter("System.Net.Http", LogLevel.Error); }
        builder.AddClcLogging(fixture.Logging);
        if (after) { builder.Logging.AddFilter("Microsoft.Component", LogLevel.Error).AddFilter("System.Net.Http", LogLevel.Error); }
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Component").LogWarning("hidden");
        factory.CreateLogger("Microsoft.Component").LogError("microsoft error");
        factory.CreateLogger("System.Net.Http").LogWarning("hidden");
        factory.CreateLogger("System.Net.Http").LogError("http error");
        CollectionAssert.AreEquivalent(new[] { "microsoft error", "http error" }, fixture.Messages());
    }

    [TestMethod]
    public void ExistingProviderAndProviderSpecificFiltersSurviveAlongsideNLog()
    {
        using var fixture = new LoggingFixture();
        using var provider = new RecordingProvider();
        var builder = fixture.Builder();
        builder.Logging.AddProvider(provider)
            .AddFilter<RecordingProvider>("App", LogLevel.Error)
            .AddFilter<NLogLoggerProvider>("App", LogLevel.Debug)
            .AddFilter("App.Quiet", LogLevel.None);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var providers = host.Services.GetServices<ILoggerProvider>().ToArray();
        Assert.IsTrue(providers.Contains(provider));
        Assert.AreEqual(1, providers.OfType<NLogLoggerProvider>().Count());
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("App").LogDebug("debug");
        factory.CreateLogger("App").LogError("error");
        factory.CreateLogger("App.Quiet").LogCritical("provider-specific rules have native precedence");
        CollectionAssert.AreEqual(new[] { "error", "provider-specific rules have native precedence" }, provider.Messages);
        CollectionAssert.AreEqual(new[] { "debug", "error", "provider-specific rules have native precedence" }, fixture.Messages());
        var rules = host.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules;
        Assert.IsTrue(rules.Any(rule => rule.CategoryName == "App.Quiet" && rule.LogLevel == LogLevel.None));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BroadApplicationRulesBeforeOrAfterRegistrationOverrideConventionalCategories(bool after)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        if (!after) { builder.Logging.AddFilter((_, level) => level >= LogLevel.Debug); }
        builder.AddClcLogging(fixture.Logging);
        if (after) { builder.Logging.AddFilter((_, level) => level >= LogLevel.Debug); }
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Component").LogDebug("microsoft debug");
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogDebug("lifetime debug");
        factory.CreateLogger("System.Net.Http.HttpClient").LogDebug("http debug");
        CollectionAssert.AreEquivalent(new[] { "microsoft debug", "lifetime debug", "http debug" }, fixture.Messages());
    }

    [TestMethod]
    public void ExplicitDefaultAndParentCategoryConfigurationOverrideConventionalDefaults()
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new()
        {
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft"] = "Debug",
            ["Logging:LogLevel:Microsoft.Quiet"] = "None",
            ["Logging:LogLevel:System"] = "Error"
        });
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("App").LogTrace("app trace");
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogDebug("lifetime debug");
        factory.CreateLogger("Microsoft.Quiet.Child").LogCritical("hidden");
        factory.CreateLogger("System.Net.Http.HttpClient").LogWarning("hidden");
        factory.CreateLogger("System.Net.Http.HttpClient").LogError("http error");
        CollectionAssert.AreEquivalent(new[] { "app trace", "lifetime debug", "http error" }, fixture.Messages());
    }

    [TestMethod]
    public void LaterSpecificFiltersAndNoneRetainNativePrecedence()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Logging.AddFilter("Microsoft", LogLevel.Error).AddFilter("App", LogLevel.Trace);
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Debug)
            .AddFilter("App.Quiet", LogLevel.None).AddFilter("App", LogLevel.Warning);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogDebug("lifetime debug");
        factory.CreateLogger("Microsoft.Other").LogWarning("hidden");
        factory.CreateLogger("App").LogInformation("hidden");
        factory.CreateLogger("App.Quiet.Child").LogCritical("hidden");
        factory.CreateLogger("App.Other").LogWarning("app warning");
        CollectionAssert.AreEquivalent(new[] { "lifetime debug", "app warning" }, fixture.Messages());
    }

    [TestMethod]
    public void ProviderConfigurationAndNativeWildcardRulesArePreserved()
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new()
        {
            ["Logging:LogLevel:*"] = "Trace",
            ["Logging:NLog:LogLevel:App"] = "Error",
            ["Logging:NLog:LogLevel:App.Detail"] = "Debug"
        });
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Hosting.Lifetime").LogTrace("native wildcard");
        factory.CreateLogger("App").LogWarning("hidden");
        factory.CreateLogger("App.Detail").LogDebug("provider category");
        CollectionAssert.AreEquivalent(new[] { "native wildcard", "provider category" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(LogLevel.Trace)]
    [DataRow(LogLevel.None)]
    public void ApplicationMinimumIsNeverReset(LogLevel minimum)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Logging.SetMinimumLevel(minimum);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        Assert.AreEqual(minimum, host.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.MinLevel);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Hosting.Lifetime");
        Assert.AreEqual(minimum == LogLevel.Trace, logger.IsEnabled(LogLevel.Trace));
        Assert.AreEqual(minimum == LogLevel.Trace, logger.IsEnabled(LogLevel.Critical));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ConsumersCanExplicitlyClearProvidersBeforeOrAfterRegistration(bool after)
    {
        using var fixture = new LoggingFixture();
        var builder = Host.CreateApplicationBuilder();
        using var provider = new RecordingProvider();
        builder.Logging.AddProvider(provider);
        if (!after) { builder.Logging.ClearProviders(); }
        builder.AddClcLogging(fixture.Logging);
        if (after) { builder.Logging.ClearProviders().AddProvider(provider); }
        using var host = builder.Build();
        var providers = host.Services.GetServices<ILoggerProvider>().ToArray();
        Assert.AreEqual(1, providers.Length);
        Assert.AreEqual(!after, providers[0] is NLogLoggerProvider);
        host.Services.GetRequiredService<ILogger<FilterAndProviderTests>>().LogInformation("explicit collection");
        if (after) { CollectionAssert.AreEqual(new[] { "explicit collection" }, provider.Messages); }
        else { CollectionAssert.AreEqual(new[] { "explicit collection" }, fixture.Messages()); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GeneralWildcardSuppressesHttpClientForBothProviders(bool programmatic)
    {
        using var fixture = new LoggingFixture();
        using var retained = new RecordingProvider();
        var builder = fixture.Builder();
        builder.Logging.AddProvider(retained);
        if (programmatic) { builder.Logging.AddFilter("*Client", LogLevel.None); }
        else { builder.Configuration["Logging:LogLevel:*Client"] = "None"; }
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var http = factory.CreateLogger("System.Net.Http.HttpClient");
        Assert.IsFalse(http.IsEnabled(LogLevel.Critical));
        http.LogError("hidden error");
        http.LogCritical("hidden critical");
        factory.CreateLogger("System.Net.Http.Other").LogInformation("visible");
        CollectionAssert.AreEqual(new[] { "visible" }, retained.Messages);
        CollectionAssert.AreEqual(retained.Messages, fixture.Messages());
    }

    [TestMethod]
    public void ReloadIntroducesChangesAndRemovesGeneralWildcard()
    {
        using var fixture = new LoggingFixture();
        using var retained = new RecordingProvider();
        var builder = fixture.Builder();
        builder.Logging.AddProvider(retained);
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var http = factory.CreateLogger("System.Net.Http.HttpClient");
        var other = factory.CreateLogger("Microsoft.Other");

        void Reload(string? wildcardLevel)
        {
            builder.Configuration["Logging:LogLevel:*Client"] = wildcardLevel;
            ((IConfigurationRoot)builder.Configuration).Reload();
        }

        Assert.IsFalse(other.IsEnabled(LogLevel.Information));
        Reload("None");
        other.LogInformation("wildcard disables defaults");
        http.LogCritical("hidden");
        Reload("Debug");
        http.LogDebug("changed wildcard");
        Reload(null);
        other.LogInformation("hidden again");
        http.LogInformation("hidden by restored http default");
        http.LogWarning("restored default");
        CollectionAssert.AreEqual(new[] { "wildcard disables defaults", "changed wildcard", "restored default" }, retained.Messages);
        CollectionAssert.AreEqual(retained.Messages, fixture.Messages());
    }

    [TestMethod]
    [DataRow("Worker")]
    [DataRow("Web")]
    [DataRow("NoDefaults")]
    [DataRow("ExplicitBinding")]
    public void NativeBindingMatchesPlainHostRuleOrderAndReloadNotifications(string kind)
    {
        var plain = Observe(addPackage: false);
        var package = Observe(addPackage: true);
        Assert.IsTrue(plain.Notifications > 0);
        Assert.AreEqual(plain.Notifications, package.Notifications);
        CollectionAssert.AreEqual(plain.Rules, package.Rules);
        CollectionAssert.AreEqual(new[] { LogLevel.Error, LogLevel.Debug, LogLevel.Warning }, package.Rules);

        (int Notifications, LogLevel?[] Rules) Observe(bool addPackage)
        {
            using var fixture = new LoggingFixture();
            IHostApplicationBuilder builder = kind switch
            {
                "Web" => WebApplication.CreateBuilder(),
                "Worker" => Host.CreateApplicationBuilder(),
                _ => fixture.Builder()
            };
            builder.Configuration["Logging:LogLevel:Compared"] = "Error";
            using var foreign = new ConfigurationManager();
            foreign["Logging:LogLevel:Foreign"] = "Critical";
            builder.Logging.AddConfiguration(foreign.GetSection("Logging"));
            if (kind == "ExplicitBinding" || (kind == "NoDefaults" && !addPackage))
            {
                builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
            }
            builder.Logging.ClearProviders().AddProvider(new RecordingProvider()).AddFilter("Compared", LogLevel.Debug);
            if (addPackage) { builder.AddClcLogging(fixture.Logging); }
            builder.Logging.AddFilter("Compared", LogLevel.Warning);
            using var host = BuildHost(builder);
            var monitor = host.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>();
            var count = 0;
            using var subscription = monitor.OnChange(_ => count++);
            var rules = monitor.CurrentValue.Rules.Where(rule => rule.CategoryName == "Compared").Select(rule => rule.LogLevel).ToArray();
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            Assert.IsFalse(factory.CreateLogger("Foreign").IsEnabled(LogLevel.Error));
            var cached = factory.CreateLogger("Reloaded");
            Assert.IsTrue(cached.IsEnabled(LogLevel.Critical));
            builder.Configuration["Logging:LogLevel:Reloaded"] = "None";
            ((IConfigurationRoot)builder.Configuration).Reload();
            Assert.IsFalse(cached.IsEnabled(LogLevel.Critical));
            return (count, rules);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void CapturedStartupLoggerFollowsRegistrationHostReloadAndDisposal(bool web, bool disabledAtDisposal)
    {
        using var fixture = new LoggingFixture();
        using var retained = new RecordingProvider();
        const string key = "Logging:LogLevel:Clc.Logging.Startup";
        var early = fixture.Logging.Logger;
        Assert.IsTrue(early.IsEnabled(LogLevel.Information));
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : Host.CreateApplicationBuilder();
        builder.Configuration[key] = "None";
        builder.Logging.ClearProviders().AddProvider(retained);
        builder.AddClcLogging(fixture.Logging);
        AssertDisabled();
        using (var host = BuildHost(builder))
        {
            AssertDisabled();
            builder.Configuration[key] = "Trace";
            ((IConfigurationRoot)builder.Configuration).Reload();
            Assert.IsTrue(early.IsEnabled(LogLevel.Trace));
            early.LogTrace("enabled by reload");
            if (disabledAtDisposal)
            {
                builder.Configuration[key] = "None";
                ((IConfigurationRoot)builder.Configuration).Reload();
            }
        }
        if (disabledAtDisposal)
        {
            AssertDisabled();
            fixture.Logging.LogFatal(new Exception("outer fatal handler"));
            StringAssert.Contains(fixture.Text(), "outer fatal handler");
        }
        else
        {
            Assert.IsTrue(early.IsEnabled(LogLevel.Trace));
            early.LogTrace("after host disposal");
            CollectionAssert.AreEqual(new[] { "enabled by reload", "after host disposal" }, fixture.Messages());
        }
        Assert.IsFalse(fixture.Text().Contains("ordinary critical", StringComparison.Ordinal));
        Assert.AreEqual(0, retained.Messages.Count);
        fixture.Logging.Dispose();
        Assert.IsFalse(early.IsEnabled(LogLevel.Critical));
        early.LogCritical("disposed");
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = fixture.Logging.Logger);

        void AssertDisabled()
        {
            foreach (var logger in new[] { early, fixture.Logging.Logger })
            {
                Assert.IsFalse(logger.IsEnabled(LogLevel.Critical));
                logger.LogCritical("ordinary critical");
            }
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void HostProgrammaticRulesFilterStartupBeforeAndAfterRegistration(bool after, bool providerSpecific)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var early = fixture.Logging.Logger;
        void Disable()
        {
            if (providerSpecific) { builder.Logging.AddFilter<NLogLoggerProvider>("*Startup", LogLevel.None); }
            else { builder.Logging.AddFilter("Clc.Logging.Startup", LogLevel.None); }
        }
        if (!after) { Disable(); }
        builder.AddClcLogging(fixture.Logging);
        Assert.AreEqual(after, early.IsEnabled(LogLevel.Critical));
        if (after) { Disable(); }
        using (var host = builder.Build())
        {
            Assert.IsFalse(early.IsEnabled(LogLevel.Critical));
            early.LogCritical("hidden");
        }
        Assert.IsFalse(early.IsEnabled(LogLevel.Critical));
        early.LogCritical("still hidden");
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public void StartupUsesCallbackOverridesThenResolvesServiceDependentHostPolicy()
    {
        using var fixture = new LoggingFixture(options => options.LogLevels["Clc.Logging.Startup"] = LogLevel.Debug);
        var startup = fixture.Logging.Logger;
        var builder = fixture.Builder(new() { ["Logging:LogLevel:Clc.Logging.Startup"] = "None" });
        builder.AddClcLogging(fixture.Logging);
        startup.LogDebug("callback override");
        builder.Services.AddSingleton(new LoggerFilterRule(null, "Clc.Logging.Startup", LogLevel.Error, null));
        builder.Services.AddOptions<LoggerFilterOptions>().PostConfigure<LoggerFilterRule>((options, rule) => options.Rules.Add(rule));
        using (var host = builder.Build())
        {
            Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
            startup.LogWarning("hidden");
            startup.LogError("host policy");
        }
        startup.LogWarning("still hidden");
        CollectionAssert.AreEqual(new[] { "callback override", "host policy" }, fixture.Messages());
    }

    [TestMethod]
    public void StartupMinimumLevelAndNativeEventDataSurviveHostDisposal()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new NLog.Layouts.SimpleLayout(
            "${message:raw=true}|${event-properties:Count}|${scopeproperty:Request}|${event-properties:EventId}|${event-properties:EventName}|${exception:format=message}"));
        var startup = fixture.Logging.Logger;
        using var scope = startup.BeginScope(new Dictionary<string, object?> { ["Request"] = "early" });
        var builder = fixture.Builder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.AddClcLogging(fixture.Logging);
        using (var host = builder.Build()) { Assert.IsFalse(startup.IsEnabled(LogLevel.Warning)); }
        startup.LogWarning("hidden");
        startup.LogError(new EventId(7, "Lookup"), new Exception("detail"), "Found {Count}", 3);
        CollectionAssert.AreEqual(new[] { "Found {Count}|3|early|7|Lookup|detail" }, fixture.Lines());
    }

    [TestMethod]
    public void CallerKeepsFinalStartupPredicateDecisionsAfterItsDependencyIsDisposed()
    {
        using var fixture = new LoggingFixture();
        var startup = fixture.Logging.Logger;
        var builder = fixture.Builder();
        builder.Services.AddSingleton<LevelGate>();
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, services) =>
        {
            var gate = services.GetRequiredService<LevelGate>();
            options.Rules.Add(new LoggerFilterRule(typeof(NLogLoggerProvider).FullName, "*Startup", null,
                (_, _, level) => gate.Allows(level)));
        });
        LevelGate gate;
        using (var host = builder.Build())
        {
            gate = host.Services.GetRequiredService<LevelGate>();
            Assert.IsTrue(startup.IsEnabled(LogLevel.Warning));
            gate.Enabled = LogLevel.Debug;
            Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
            Assert.IsTrue(startup.IsEnabled(LogLevel.Debug));
            gate.Enabled = LogLevel.Critical;
        }
        Assert.IsTrue(gate.Disposed);
        foreach (var logger in new[] { startup, fixture.Logging.Logger })
        {
            Assert.IsFalse(logger.IsEnabled(LogLevel.Debug));
            logger.LogDebug("hidden");
            Assert.IsTrue(logger.IsEnabled(LogLevel.Critical));
            logger.LogCritical("caller after host");
        }
        CollectionAssert.AreEqual(new[] { "caller after host", "caller after host" }, fixture.Messages());
    }

    private sealed class LevelGate : IDisposable
    {
        public LogLevel Enabled { get; set; } = LogLevel.Warning;
        public bool Disposed { get; private set; }
        public bool Allows(LogLevel level)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            return level == Enabled;
        }
        public void Dispose() => Disposed = true;
    }

    [TestMethod]
    public void PostConfiguredWildcardSuppressesBothProvidersAndDefaultsReturnOnReload()
    {
        using var fixture = new LoggingFixture();
        using var retained = new RecordingProvider();
        var builder = fixture.Builder();
        builder.Logging.AddProvider(retained);
        builder.AddClcLogging(fixture.Logging);
        var disableClients = true;
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            if (disableClients) { options.Rules.Add(new LoggerFilterRule(null, "*Client", LogLevel.None, null)); }
        });
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("System.Net.Http.HttpClient");
        Assert.IsFalse(logger.IsEnabled(LogLevel.Critical));
        logger.LogCritical("hidden by wildcard");
        disableClients = false;
        ((IConfigurationRoot)builder.Configuration).Reload();
        Assert.IsFalse(logger.IsEnabled(LogLevel.Information));
        logger.LogWarning("restored default");
        CollectionAssert.AreEqual(new[] { "restored default" }, retained.Messages);
        CollectionAssert.AreEqual(retained.Messages, fixture.Messages());
    }

    [TestMethod]
    public void BootstrapDefersPostConfigurationThatNeedsAnEarlierService()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder(new() { ["Logging:LogLevel:Clc.Logging.Startup"] = "None" });
        builder.Services.AddSingleton<LevelGate>();
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<LevelGate>((options, gate) => options.MinLevel = gate.Enabled);
        var calls = 0;
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            Assert.AreEqual(LogLevel.Warning, options.MinLevel);
            calls++;
        });

        builder.AddClcLogging(fixture.Logging);
        Assert.AreEqual(0, calls);
        Assert.IsFalse(fixture.Logging.Logger.IsEnabled(LogLevel.Critical));
        using var host = builder.Build();
        Assert.AreEqual(1, calls);
        Assert.IsFalse(fixture.Logging.Logger.IsEnabled(LogLevel.Critical));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ConcurrentReloadDuringBindingLookupDoesNotDuplicateTheNativeBinding(bool readAfterReload)
    {
        Assert.AreEqual(Observe(false), Observe(true));

        (int Rules, int Notifications) Observe(bool package)
        {
            using var fixture = new LoggingFixture();
            var builder = fixture.Builder(new() { ["Logging:LogLevel:Compared"] = "Error" });
            var root = (IConfigurationRoot)builder.Configuration;
            var bound = new ReloadingSection(root.GetSection("Logging"), root, readAfterReload);
            builder.Logging.AddConfiguration(bound);
            bound.ReloadOnNextRead = true;
            if (package) { builder.AddClcLogging(fixture.Logging); }
            Assert.AreEqual(!package, bound.ReloadOnNextRead);
            bound.ReloadOnNextRead = false;
            using var host = builder.Build();
            var monitor = host.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>();
            var changes = 0;
            using var subscription = monitor.OnChange(_ => changes++);
            root.Reload();
            var rules = monitor.CurrentValue.Rules.Count(rule => rule.CategoryName == "Compared");
            Assert.AreEqual(1, rules);
            return (rules, changes);
        }
    }

    private sealed class ReloadingSection(IConfigurationSection section, IConfigurationRoot root, bool readAfterReload) : IConfigurationSection
    {
        public bool ReloadOnNextRead { get; set; }
        public string Key => section.Key;
        public string Path => section.Path;
        public string? Value { get => section.Value; set => section.Value = value; }
        public string? this[string key] { get => section[key]; set => section[key] = value; }
        public IEnumerable<IConfigurationSection> GetChildren() => section.GetChildren();
        public IConfigurationSection GetSection(string key) => section.GetSection(key);
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken()
        {
            var token = section.GetReloadToken();
            if (ReloadOnNextRead)
            {
                ReloadOnNextRead = false;
                root.Reload();
                if (readAfterReload) { return section.GetReloadToken(); }
            }
            return token;
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void ApplicationSelectedOptionsFactoryKeepsFinalFilterPrecedence(bool closed, bool after)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        void RegisterFactory()
        {
            if (closed) { builder.Services.AddTransient<IOptionsFactory<LoggerFilterOptions>, OptionsFactory<LoggerFilterOptions>>(); }
            else { builder.Services.AddTransient(typeof(IOptionsFactory<>), typeof(ApplicationFactory<>)); }
        }
        if (!after) { RegisterFactory(); }
        builder.AddClcLogging(fixture.Logging);
        if (after) { RegisterFactory(); }
        var hideClients = true;
        builder.Services.PostConfigure<LoggerFilterOptions>(o =>
        {
            if (hideClients) { o.Rules.Add(new LoggerFilterRule(null, "*Client", LogLevel.None, null)); }
        });
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var client = factory.CreateLogger("System.Net.Http.HttpClient");
        Assert.IsFalse(client.IsEnabled(LogLevel.Critical));
        client.LogCritical("hidden by wildcard");
        hideClients = false;
        ((IConfigurationRoot)builder.Configuration).Reload();
        Assert.IsTrue(client.IsEnabled(LogLevel.Warning));
        Assert.IsFalse(client.IsEnabled(LogLevel.Information));
        if (!closed)
        {
            var sensitive = factory.CreateLogger("Sensitive");
            Assert.IsFalse(sensitive.IsEnabled(LogLevel.Critical));
            sensitive.LogCritical("hidden by application factory");
        }
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    private sealed class ApplicationFactory<T>(IEnumerable<IConfigureOptions<T>> setups,
        IEnumerable<IPostConfigureOptions<T>> post, IEnumerable<IValidateOptions<T>> validations) : IOptionsFactory<T> where T : class
    {
        private readonly OptionsFactory<T> _factory = new(setups, post, validations);
        public T Create(string name)
        {
            var options = _factory.Create(name);
            if (options is LoggerFilterOptions filters) { filters.Rules.Add(new LoggerFilterRule(null, "Sensitive", LogLevel.None, null)); }
            return options;
        }
    }

    [TestMethod]
    public void FilterOptionsCanEnumerateLoggingProviders()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, sp) =>
        {
            Assert.AreEqual(1, sp.GetServices<ILoggerProvider>().OfType<NLogLoggerProvider>().Count());
            options.MinLevel = LogLevel.Error;
        });
        using var host = builder.Build();
        Assert.IsFalse(fixture.Logging.Logger.IsEnabled(LogLevel.Warning));
        fixture.Logging.Logger.LogError("provider-aware filter");
        CollectionAssert.AreEqual(new[] { "provider-aware filter" }, fixture.Messages());
    }

    [TestMethod]
    public void UnrelatedConstrainedOptionsSetupPreservesRegistrationTimeAddFilter()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.Services.AddTransient(typeof(IConfigureOptions<>), typeof(OtherSetup<>));
        builder.Logging.AddFilter("Clc.Logging.Startup", LogLevel.None);
        var startup = fixture.Logging.Logger;
        builder.AddClcLogging(fixture.Logging);
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        startup.LogCritical("hidden before Build");
        using var host = builder.Build();
        Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(File.Exists(fixture.TodayFile));
    }

    private interface IOtherOptions;
    private sealed class OtherSetup<T> : IConfigureOptions<T> where T : class, IOtherOptions
    {
        public void Configure(T options) => Assert.Fail("This setup only applies to IOtherOptions.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TeardownKeepsLastSuccessfulDecisionForLateFilterDependencies(bool firstResolvedOnReload)
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var startup = fixture.Logging.Logger;
        builder.Services.AddSingleton<LevelGate>();
        builder.AddClcLogging(fixture.Logging);
        var reloaded = false;
        builder.Services.AddOptions<LoggerFilterOptions>().Configure<IServiceProvider>((options, services) =>
        {
            if (firstResolvedOnReload && !reloaded) { return; }
            var gate = firstResolvedOnReload ? services.GetRequiredService<LevelGate>() : null;
            options.Rules.Add(new LoggerFilterRule(null, "Clc.Logging.Startup", null,
                (_, _, level) => (gate ?? services.GetRequiredService<LevelGate>()).Allows(level)));
        });
        using (var host = builder.Build())
        {
            reloaded = true;
            if (firstResolvedOnReload) { ((IConfigurationRoot)builder.Configuration).Reload(); }
            var gate = host.Services.GetRequiredService<LevelGate>();
            gate.Enabled = LogLevel.Critical;
            Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
            Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        }
        Assert.IsTrue(startup.IsEnabled(LogLevel.Critical));
        Assert.IsFalse(startup.IsEnabled(LogLevel.Warning));
        startup.LogWarning("hidden");
        startup.LogCritical("retained");
        CollectionAssert.AreEqual(new[] { "retained" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExplicitLoggerFactoryOptionsPreserveStartupAttachmentAndReload(bool web)
    {
        using var fixture = new LoggingFixture();
        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : fixture.Builder();
        builder.Logging.ClearProviders();
        var startup = fixture.Logging.Logger;
        builder.Services.AddSingleton<IOptions<LoggerFactoryOptions>>(Options.Create(new LoggerFactoryOptions()));
        builder.AddClcLogging(fixture.Logging);
        const string key = "Logging:LogLevel:Clc.Logging.Startup";
        builder.Configuration[key] = "None";
        using (var host = BuildHost(builder))
        {
            var native = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Clc.Logging.Startup");
            Assert.IsFalse(native.IsEnabled(LogLevel.Critical));
            Assert.IsFalse(startup.IsEnabled(LogLevel.Critical));
            startup.LogCritical("hidden");
            builder.Configuration[key] = "Trace";
            ((IConfigurationRoot)builder.Configuration).Reload();
            Assert.IsTrue(native.IsEnabled(LogLevel.Trace));
            Assert.IsTrue(startup.IsEnabled(LogLevel.Trace));
            startup.LogTrace("reloaded");
        }
        startup.LogTrace("retained");
        CollectionAssert.AreEqual(new[] { "reloaded", "retained" }, fixture.Messages());
    }

    private static IHost BuildHost(IHostApplicationBuilder builder) =>
        builder is WebApplicationBuilder web ? web.Build() : ((HostApplicationBuilder)builder).Build();

    private sealed class RecordingProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages);
        public void Dispose() { }
        private sealed class RecordingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Add(formatter(state, exception));
        }
    }
}
