using System.Globalization;
using Clc.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NLog.Config;
using NLog.Layouts;
using NLog.Targets;
using NLog.Targets.Wrappers;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class CustomizationTests
{
    [TestMethod]
    public void SimpleLayoutOutputIsUnchangedAndSharedByFileAndStderrFallback()
    {
        using var capture = new ErrorCapture();
        var layout = new SimpleLayout("${level} | ${logger} | ${message}");
        using var fixture = new LoggingFixture(options => options.Layout = layout);
        fixture.Logging.Logger.LogInformation("bootstrap");
        Assert.AreEqual("Info | Clc.Logging.Startup | bootstrap", capture.Lines().Single());
        Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        using var blocker = new FileStream(fixture.TodayFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var host = fixture.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        logger.LogInformation("blocked {Count}", 3);
        Assert.AreEqual("Info | App | blocked 3", capture.Lines().Last());
        blocker.Dispose();
        logger.LogInformation("recovered {Count}", 4);
        CollectionAssert.AreEqual(new[] { "Info | App | recovered 4" }, fixture.Lines());
        Assert.IsFalse(capture.ToString().Contains("recovered", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ConsumerLayoutControlsSanitizationAndReceivesOnlyPermittedEvents()
    {
        using var capture = new ErrorCapture();
        var layout = new SyntheticSafeLayout();
        using var fixture = new LoggingFixture(options => options.Layout = layout);
        fixture.Logging.Logger.LogInformation("bootstrap synthetic-secret");
        StringAssert.Contains(capture.ToString(), "safe:bootstrap [removed]");
        Assert.IsFalse(capture.ToString().Contains("synthetic-secret", StringComparison.Ordinal));
        using (var host = fixture.Build())
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App");
            logger.LogDebug("suppressed synthetic-secret");
            logger.LogInformation("configured synthetic-secret");
            Assert.AreEqual(2, layout.RenderCalls);
            CollectionAssert.AreEqual(new[] { "safe:configured [removed]" }, fixture.Lines());
            Assert.IsTrue(layout.Initializations >= 2, "NLog must initialize the reused layout for each phase.");
        }
        fixture.Logging.Logger.LogInformation("after host synthetic-secret");
        fixture.Logging.Dispose();
        Assert.AreEqual(layout.Initializations, layout.Closures);
        Assert.IsFalse(fixture.Text().Contains("synthetic-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public void NativeLayoutCanReadStructuredPropertiesScopesEventIdsAndTemplates()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new SimpleLayout(
            "${message:raw=true}|${event-properties:Count}|${scopeproperty:CorrelationId}|${scopenested}|${event-properties:EventId}|${event-properties:EventName}"));
        using var host = fixture.Build();
        var logger = host.Services.GetRequiredService<ILogger<CustomizationTests>>();
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "correlation-42" });
        using var nested = logger.BeginScope("operation-scope");
        logger.LogInformation(new EventId(42, "Lookup"), "Lookup {Count}", 3);
        Assert.AreEqual("Lookup {Count}|3|correlation-42|operation-scope|42|Lookup", fixture.Lines().Single());
    }

    [TestMethod]
    public void ScopeFromDisabledCategoryDoesNotEnterAnotherCategorysEvent()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new SimpleLayout("${message}|${scopeproperty:Context}"));
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Logging.AddFilter("NoScope", LogLevel.None);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var disabled = factory.CreateLogger("NoScope");
        var allowed = factory.CreateLogger("OtherCategory");

        using (disabled.BeginScope(new Dictionary<string, object?> { ["Context"] = "disabled scope" }))
        {
            allowed.LogInformation("cross-category event");
        }
        using (allowed.BeginScope(new Dictionary<string, object?> { ["Context"] = "allowed scope" }))
        {
            allowed.LogInformation("same-category event");
        }

        CollectionAssert.AreEqual(new[] { "cross-category event|", "same-category event|allowed scope" }, fixture.Lines());
    }

    [TestMethod]
    public void CallerOptionsRunAtCreationAndAfterConfigurationAndAdvancedCallbackRunsOnlyOnce()
    {
        var optionsCalls = 0;
        var nativeCalls = 0;
        using var fixture = new LoggingFixture(options =>
        {
            optionsCalls++;
            if (optionsCalls == 1)
            {
                Assert.AreEqual(50 * 1024 * 1024, options.File.MaxFileSizeBytes);
                Assert.IsFalse(options.LogLevels.ContainsKey("App"));
            }
            else
            {
                Assert.AreEqual(2048, options.File.MaxFileSizeBytes);
                Assert.AreEqual(2, options.File.RetentionDays);
                Assert.AreEqual(4, options.File.MaxArchiveFiles);
                Assert.AreEqual(LogLevel.Debug, options.LogLevels["App"]);
            }
            options.Layout = new SimpleLayout("phase-layout:${message}");
            options.ConfigureNLog = configuration =>
            {
                nativeCalls++;
                var file = configuration.FindTargetByName<FileTarget>("file");
                Assert.IsNotNull(file);
                Assert.AreEqual(2048L, file.ArchiveAboveSize);
            };
        });
        Assert.AreEqual(1, optionsCalls);
        Assert.AreEqual(0, nativeCalls);
        using var host = fixture.Build(new()
        {
            ["Logging:File:MaxFileSizeBytes"] = "2048",
            ["Logging:File:RetentionDays"] = "2",
            ["Logging:File:MaxArchiveFiles"] = "4",
            ["Logging:LogLevel:App"] = "Debug"
        });
        Assert.AreEqual(2, optionsCalls);
        Assert.AreEqual(1, nativeCalls);
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogDebug("configured");
        Assert.AreEqual("phase-layout:configured", fixture.Lines().Single());
    }

    [TestMethod]
    public void HostOwnedOptionsRunOnceAfterConfiguredPathsAndSettingsExist()
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var builder = Host.CreateApplicationBuilder();
        ConfigurationFixture.Initialize(builder, paths, """{"Logging":{"File":{"Enabled":false},"LogLevel":{"App":"Trace"}}}""");
        var calls = 0;
        builder.AddClcLogging(options =>
        {
            calls++;
            Assert.IsFalse(options.File.Enabled);
            Assert.AreEqual(LogLevel.Trace, options.LogLevels["App"]);
        });
        using var host = builder.Build();
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void HostOwnsLayoutLifetimeEvenIfItsNLogProviderIsExplicitlyRemoved()
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var layout = new SyntheticSafeLayout();
        var builder = fixture.Builder();
        builder.AddClcLogging(paths, options => options.Layout = layout);
        builder.Logging.ClearProviders();
        using (var host = builder.Build())
        {
            Assert.IsFalse(host.Services.GetServices<ILoggerProvider>().Any());
            Assert.AreEqual(1, layout.Initializations);
            Assert.AreEqual(0, layout.Closures);
        }
        Assert.AreEqual(1, layout.Closures);
    }

    [TestMethod]
    public void NativeCallbackSeesDefaultsBeforeActivationAndCanModifyTargetsAndRules()
    {
        var global = NLog.LogManager.Configuration;
        var additional = new MemoryTarget("additional") { Layout = "extra:${message}" };
        LoggingConfiguration? final = null;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            final = configuration;
            Assert.AreNotSame(configuration, configuration.LogFactory.Configuration);
            var file = configuration.FindTargetByName<FileTarget>("file");
            var stderr = configuration.FindTargetByName<ConsoleTarget>("stderr");
            Assert.IsNotNull(file);
            Assert.IsNotNull(stderr);
            Assert.AreSame(file.Layout, stderr.Layout);
            Assert.IsInstanceOfType<SimpleLayout>(file.Layout);
            Assert.AreEqual(1, configuration.LoggingRules.Count);
            file.Layout = new SimpleLayout("modified:${message}");
            configuration.LoggingRules[0].SetLoggingLevels(NLog.LogLevel.Error, NLog.LogLevel.Fatal);
            configuration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, additional);
        });
        using var host = fixture.Build();
        Assert.IsNotNull(final);
        Assert.AreSame(final, final.LogFactory.Configuration);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        logger.LogInformation("info");
        logger.LogError("error");
        CollectionAssert.AreEqual(new[] { "modified:error" }, fixture.Lines());
        CollectionAssert.AreEqual(new[] { "extra:info", "extra:error" }, additional.Logs.ToArray());
        Assert.AreSame(global, NLog.LogManager.Configuration);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NativeCallbackCanReplaceAllConventionalTargetsIncludingWithFilesDisabled(bool disabled)
    {
        using var capture = new ErrorCapture();
        var replacement = new MemoryTarget("replacement") { Layout = "replacement:${message}" };
        using var fixture = new LoggingFixture(options =>
        {
            options.File.Enabled = !disabled;
            options.ConfigureNLog = configuration =>
            {
                configuration.LoggingRules.Clear();
                foreach (var target in configuration.AllTargets.ToArray()) { configuration.RemoveTarget(target.Name); }
                configuration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, replacement);
            };
        });
        using var host = fixture.Build();
        host.Services.GetRequiredService<ILogger<CustomizationTests>>().LogInformation("custom only");
        CollectionAssert.AreEqual(new[] { "replacement:custom only" }, replacement.Logs.ToArray());
        Assert.IsFalse(Directory.Exists(fixture.Logging.DirectoryPath));
        Assert.AreEqual("", capture.ToString());
    }

    [TestMethod]
    public void DailyFilenamesAndTimestampOffsetsFollowNativeEventTimestamps()
    {
        LoggingConfiguration? configuration = null;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = value => configuration = value);
        using var host = fixture.Build();
        Assert.IsNotNull(configuration);
        var file = configuration.FindTargetByName<FileTarget>("file");
        Assert.IsNotNull(file);
        Assert.IsFalse(file.Encoding.GetPreamble().Any());
        Assert.AreEqual(50 * 1024 * 1024L, file.ArchiveAboveSize);
        Assert.AreEqual(0, file.MaxArchiveDays);
        Assert.AreEqual(-1, file.MaxArchiveFiles);
        var logger = configuration.LogFactory.GetLogger("Native.App");
        var yesterday = DateTime.Today.AddDays(-1).AddHours(12);
        logger.Log(new NLog.LogEventInfo(NLog.LogLevel.Info, "Native.App", "yesterday") { TimeStamp = yesterday });
        logger.Log(new NLog.LogEventInfo(NLog.LogLevel.Info, "Native.App", "today") { TimeStamp = DateTime.Today.AddHours(12) });
        var yesterdayFile = Path.Combine(fixture.Logging.DirectoryPath, $"test-app-{yesterday:yyyy-MM-dd}.log");
        StringAssert.Contains(File.ReadAllText(yesterdayFile), "yesterday");
        StringAssert.Contains(fixture.Text(), "today");
        Assert.IsTrue(File.Exists(fixture.TodayFile));
        foreach (var utc in new[]
        {
            new DateTime(2026, 3, 8, 6, 59, 0, DateTimeKind.Utc),
            new DateTime(2026, 3, 8, 7, 1, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc)
        })
        {
            var entry = new NLog.LogEventInfo(NLog.LogLevel.Info, "Native.App", "test") { TimeStamp = utc };
            var rendered = file.Layout.Render(entry);
            var timestamp = DateTimeOffset.ParseExact(rendered[..30], "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
            Assert.AreEqual(utc, timestamp.UtcDateTime);
            Assert.AreEqual(TimeZoneInfo.Local.GetUtcOffset(utc), timestamp.Offset);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InvalidFinalFilterOptionsLeaveOwnedTargetsInactive(bool clearProviders)
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var layout = new SyntheticSafeLayout();
        var builder = fixture.Builder();
        builder.AddClcLogging(paths, options => options.Layout = layout);
        if (clearProviders) { builder.Logging.ClearProviders(); }
        builder.Services.AddOptions<LoggerFilterOptions>().Validate<ClcLogging>((_, instance) =>
        {
            Assert.AreEqual(fixture.Logging.DirectoryPath, instance.DirectoryPath);
            return false;
        }, "invalid final policy");

        var error = Assert.ThrowsExactly<OptionsValidationException>(() => builder.Build());
        StringAssert.Contains(error.Message, "invalid final policy");
        Assert.AreEqual(0, layout.Initializations);
        Assert.AreEqual(0, layout.Closures);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void LoggerFactoryAndRuleFailuresPrecedeOwnedTargetActivation(bool malformedWildcard, bool clearProviders)
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var layout = new SyntheticSafeLayout();
        var builder = fixture.Builder();
        builder.AddClcLogging(paths, options => options.Layout = layout);
        if (clearProviders) { builder.Logging.ClearProviders(); }
        if (malformedWildcard)
        {
            builder.Logging.AddFilter("Bad*Name*", LogLevel.None);
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
            StringAssert.Contains(error.Message, "wildcard");
        }
        else
        {
            builder.Services.AddOptions<LoggerFactoryOptions>().Validate(_ => false, "invalid logger factory");
            Assert.ThrowsExactly<OptionsValidationException>(() => builder.Build());
        }
        Assert.AreEqual(0, layout.Initializations);
        Assert.AreEqual(0, layout.Closures);
    }

    [TestMethod]
    public void FailedTargetActivationReleasesOnlyContainerOwnedProviders()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var owned = new TrackedProvider();
        using var external = new TrackedProvider();
        builder.Services.AddSingleton<ILoggerProvider>(_ => owned);
        builder.Logging.AddProvider(external);
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        builder.AddClcLogging(paths, options => options.ConfigureNLog = config =>
        {
            config.LogFactory.ConfigurationChanged += (_, args) =>
            {
                if (args.ActivatedConfiguration == config) { throw new InvalidOperationException("target activation failed"); }
            };
        });
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        Assert.AreEqual("target activation failed", error.Message);
        Assert.AreEqual(1, owned.Disposals);
        Assert.AreEqual(0, external.Disposals);
    }

    [TestMethod]
    public void InvalidRetainedProviderWildcardLeavesOwnedLayoutUnopened()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var layout = new SyntheticSafeLayout();
        builder.Services.AddSingleton<ILoggerProvider, TrackedProvider>();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        builder.AddClcLogging(paths, options => options.Layout = layout);
        builder.Logging.AddFilter<TrackedProvider>("Bad*Name*", LogLevel.None);
        builder.Services.AddSingleton<IHostLifetime>(sp =>
        {
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Application");
            throw new AssertFailedException("Expected native logger creation to reject the wildcard.");
        });

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        StringAssert.Contains(error.Message, "wildcard");
        Assert.AreEqual(0, layout.Initializations);
        Assert.AreEqual(0, layout.Closures);
    }

    private sealed class TrackedProvider : ILoggerProvider, ILogger
    {
        public int Disposals { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
        public void Dispose() => Disposals++;
    }

    [TestMethod]
    public void ThrowingHostLifetimeClosesOwnedTargetsAfterItsFirstWrite()
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var layout = new SyntheticSafeLayout();
        var builder = fixture.Builder();
        builder.AddClcLogging(paths, options => options.Layout = layout);
        builder.Services.AddSingleton<IHostLifetime>(services =>
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Application").LogCritical("during build");
            throw new InvalidOperationException("lifetime construction failed");
        });

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        Assert.AreEqual("lifetime construction failed", error.Message);
        CollectionAssert.AreEqual(new[] { "safe:during build" }, fixture.Lines());
        Assert.AreEqual(1, layout.Initializations);
        Assert.AreEqual(1, layout.Closures);
    }

    [TestMethod]
    public void BuildFailureClosesOwnedTargetsEvenWhenAnotherServiceThrowsDuringCleanup()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var layout = new SyntheticSafeLayout();
        NLog.LogFactory? factory = null;
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        builder.AddClcLogging(paths, options =>
        {
            options.Layout = layout;
            options.ConfigureNLog = config => factory = config.LogFactory;
        });
        builder.Services.AddSingleton<ThrowingDisposable>();
        builder.Services.AddSingleton<IHostLifetime>(services =>
        {
            _ = services.GetRequiredService<ThrowingDisposable>();
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Application").LogCritical("during build");
            throw new InvalidOperationException("host construction failed");
        });

        try
        {
            var error = Assert.ThrowsExactly<AggregateException>(() => builder.Build());
            CollectionAssert.AreEqual(new[] { "host construction failed", "service cleanup failed" },
                error.InnerExceptions.Select(exception => exception.Message).ToArray());
            CollectionAssert.AreEqual(new[] { "safe:during build" }, fixture.Lines());
            Assert.AreEqual(1, layout.Initializations);
            Assert.AreEqual(1, layout.Closures);
        }
        finally { factory?.Dispose(); }
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("service cleanup failed");
    }

    [TestMethod]
    public void OwnedTargetsRemainInactiveAcrossFailedDependencyValidation()
    {
        using var fixture = new LoggingFixture();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var layout = new SyntheticSafeLayout();
        for (var i = 0; i < 3; i++)
        {
            var builder = fixture.Builder();
            builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true }));
            builder.AddClcLogging(paths, options => options.Layout = layout);
            builder.Services.AddSingleton<InvalidService>();
            var error = Assert.ThrowsExactly<AggregateException>(() => builder.Build());
            StringAssert.Contains(error.ToString(), nameof(MissingService));
            Assert.AreEqual(0, layout.Initializations);
            Assert.AreEqual(0, layout.Closures);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FailedTargetActivationClosesResourcesAndCallerCanRetry(bool owned)
    {
        using var capture = new ErrorCapture();
        var layout = new SyntheticSafeLayout();
        var fail = true;
        void Configure(ClcLoggingOptions options)
        {
            options.ConfigureNLog = configuration =>
            {
                configuration.FindTargetByName<FileTarget>("file")!.Layout = layout;
                if (fail)
                {
                    configuration.LogFactory.ConfigurationChanged += FailOnActivation;
                }
                void FailOnActivation(object? sender, LoggingConfigurationChangedEventArgs args)
                {
                    if (args.ActivatedConfiguration != configuration) { return; }
                    configuration.LogFactory.ConfigurationChanged -= FailOnActivation;
                    throw new InvalidOperationException("injected activation failure");
                }
            };
        }
        using var fixture = new LoggingFixture(Configure);
        var builder = fixture.Builder();
        var services = builder.Services.ToArray();
        if (owned)
        {
            var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
            builder.AddClcLogging(paths, Configure);
            Assert.AreEqual(0, layout.Initializations);
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
            Assert.AreEqual("injected activation failure", error.Message);
        }
        else
        {
            var startup = fixture.Logging.Logger;
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddClcLogging(fixture.Logging));
            Assert.AreEqual("injected activation failure", error.Message);
            CollectionAssert.AreEqual(services, builder.Services.ToArray());
            startup.LogInformation("back on stderr");
            StringAssert.Contains(capture.ToString(), "back on stderr");
        }
        Assert.AreEqual(1, layout.Initializations);
        Assert.AreEqual(1, layout.Closures);
        if (!owned)
        {
            fail = false;
            builder.AddClcLogging(fixture.Logging);
            using (var host = builder.Build())
            {
                Assert.AreEqual(1, host.Services.GetServices<ILoggerProvider>().Count());
                fixture.Logging.Logger.LogInformation("retry succeeded");
                CollectionAssert.AreEqual(new[] { "safe:retry succeeded" }, fixture.Lines());
            }
            fixture.Logging.Dispose();
            Assert.AreEqual(2, layout.Closures);
        }
    }

    [TestMethod]
    public void ThrowingNativeConfigurationCallbackLeavesBootstrapAndBuilderUsable()
    {
        var layout = new SyntheticSafeLayout();
        using var capture = new ErrorCapture();
        var fail = true;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            configuration.FindTargetByName<FileTarget>("file")!.Layout = layout;
            if (fail) { throw new InvalidOperationException("injected configuration failure"); }
        });
        var startup = fixture.Logging.Logger;
        var builder = fixture.Builder();
        var original = builder.Services.ToArray();
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddClcLogging(fixture.Logging));
        Assert.AreEqual(0, layout.Initializations);
        CollectionAssert.AreEqual(original, builder.Services.ToArray());
        startup.LogInformation("bootstrap survived");
        StringAssert.Contains(capture.ToString(), "bootstrap survived");
        fail = false;
        builder.AddClcLogging(fixture.Logging);
        using var host = builder.Build();
        startup.LogInformation("configured");
        CollectionAssert.AreEqual(new[] { "safe:configured" }, fixture.Lines());
    }

    private sealed class MissingService;
    private sealed class InvalidService(MissingService missing)
    {
        public MissingService Missing { get; } = missing;
    }

    // Test-only consumer policy; Clc.Logging knows nothing about this transformation.
    private sealed class SyntheticSafeLayout : Layout
    {
        public int Initializations { get; private set; }
        public int Closures { get; private set; }
        public int RenderCalls { get; private set; }
        private bool _initialized;
        protected override void InitializeLayout()
        {
            base.InitializeLayout();
            _initialized = true;
            Initializations++;
        }
        protected override string GetFormattedMessage(NLog.LogEventInfo logEvent)
        {
            Assert.IsTrue(_initialized);
            RenderCalls++;
            return "safe:" + logEvent.FormattedMessage.Replace("synthetic-secret", "[removed]", StringComparison.Ordinal);
        }
        protected override void CloseLayout()
        {
            _initialized = false;
            Closures++;
            base.CloseLayout();
        }
    }
}
