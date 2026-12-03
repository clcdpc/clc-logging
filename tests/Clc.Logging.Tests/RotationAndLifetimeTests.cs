using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class RotationAndLifetimeTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void SizeRolloverAppliesFileCap(int cap)
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new() { ["Logging:File:MaxFileSizeBytes"] = "1024", ["Logging:File:MaxArchiveFiles"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var logger = host.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>();
        for (var i = 0; i < 30; i++) { logger.LogInformation("Event {Index} {Payload}", i, new string('x', 600)); }
        var files = Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log");
        Assert.AreEqual(cap, files.Length);
        if (cap == 1) { Assert.AreEqual(fixture.TodayFile, files.Single()); }
        var records = fixture.Messages();
        Assert.IsTrue(records.Length < 30);
        Assert.IsTrue(records.Any(record => record.StartsWith("Event 29 ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SizeRolloverWithoutRetentionLossPreservesEveryEvent()
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build(new() { ["Logging:File:MaxFileSizeBytes"] = "1024" });
        var logger = host.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>();
        for (var i = 0; i < 12; i++) { logger.LogInformation("Event {Index} {Payload}", i, new string('x', 700)); }
        var files = Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log");
        Assert.IsTrue(files.Length > 1);
        Assert.IsTrue(files.Any(path => System.Text.RegularExpressions.Regex.IsMatch(path, @"\.\d{3}\.log$")));
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 12).ToArray(), fixture.Messages().Select(record => int.Parse(record.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture)).ToArray());
    }

    [TestMethod]
    [DataRow("records")]
    [DataRow("rec[0]+.${level}")]
    public void AgeRetentionRemovesOnlyExpiredConventionalFiles(string app)
    {
        // Unix also permits wildcard characters in the actual filename.
        if (!OperatingSystem.IsWindows() && app.Contains('[')) { app += "*?"; }
        using var fixture = new LoggingFixture(applicationName: app);
        var directory = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var expired = new[] { $"{app}-2000-02-29.log", $"{app}-2000-01-01.001.log", $"{app}-2000-01-01.1000.log" };
        var unrelated = new[]
        {
            $"{app}-notes.log", $"{app}-other-2000-01-01.log", $"{app}s-2000-01-01.log", "other-app-2000-01-01.log",
            $"{app}-2001-02-29.log", $"{app}-2000-1-01.log", $"{app}-2000-01-01.01.log",
            $"{app}-2000-01-01.000.log", $"{app}-2000-01-01.0001.log", $"{app}-2000-01-01.001x.log"
        };
        foreach (var name in expired.Concat(unrelated).Append(Path.GetFileName(fixture.TodayFile)))
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllText(path, name + Environment.NewLine);
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-40));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40));
        }
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("current"); }
        fixture.Logging.Dispose();
        foreach (var name in expired) { Assert.IsFalse(File.Exists(Path.Combine(directory.FullName, name)), name); }
        foreach (var name in unrelated) { Assert.AreEqual(name + Environment.NewLine, File.ReadAllText(Path.Combine(directory.FullName, name))); }
        var lines = File.ReadAllLines(fixture.TodayFile);
        Assert.AreEqual(Path.GetFileName(fixture.TodayFile), lines[0]);
        StringAssert.EndsWith(lines[1], " - current");
    }

    [TestMethod]
    public void RestartAppendsToAnUnderSizeDailyFile()
    {
        using var fixture = new LoggingFixture();
        Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        File.WriteAllText(fixture.TodayFile, "previous daily entry\n");
        var archive = Path.ChangeExtension(fixture.TodayFile, ".001.log");
        File.WriteAllText(archive, "previous archive");
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("after restart"); }
        fixture.Logging.Dispose();
        StringAssert.Contains(File.ReadAllText(fixture.TodayFile), "after restart");
        Assert.AreEqual("previous archive", File.ReadAllText(archive));
    }

    [TestMethod]
    public void RetentionPreservesEveryOpenDailyFile()
    {
        NLog.Config.LoggingConfiguration? config = null;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            config = configuration;
            configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!.OpenFileCacheSize = 3;
        });
        using var host = fixture.Build(new() { ["Logging:File:MaxArchiveFiles"] = "1" });
        var logger = config!.LogFactory.GetLogger("App");
        for (var day = 1; day <= 3; day++)
        {
            logger.Log(new NLog.LogEventInfo(NLog.LogLevel.Info, "App", $"day {day}") { TimeStamp = new DateTime(2026, 1, day) });
        }
        CollectionAssert.AreEquivalent(new[] { "day 1", "day 2", "day 3" }, fixture.Messages());
    }

    [TestMethod]
    public void StartupDeletionOnlyResetsOwnedLogs()
    {
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
            configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!.DeleteOldFileOnStartup = true);
        var directory = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var unrelated = Path.Combine(directory.FullName, "test-app-notes.log");
        var old = Path.Combine(directory.FullName, "test-app-2000-01-01.log");
        File.WriteAllText(unrelated, "operator notes");
        File.WriteAllText(old, "old daily file");
        File.WriteAllText(fixture.TodayFile, "old active file");
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("fresh"); }
        fixture.Logging.Dispose();
        Assert.AreEqual("operator notes", File.ReadAllText(unrelated));
        Assert.IsFalse(File.Exists(old));
        var line = File.ReadAllLines(fixture.TodayFile).Single();
        StringAssert.EndsWith(line, " - fresh");
    }

    [TestMethod]
    public void ArchiveCapCountsOnlyOwnedArchives()
    {
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            var target = configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!;
            Assert.AreEqual(300, target.MaxArchiveFiles);
            target.MaxArchiveFiles = 2;
        }, applicationName: "records");
        var directory = fixture.Logging.DirectoryPath;
        Directory.CreateDirectory(directory);
        var archives = new[] { "records-2000-01-01.log", "records-2000-01-02.999.log", "records-2000-01-02.1000.log" };
        var unrelated = new[] { "records-notes.log", "records-other-2000-01-01.log", "records-2000-13-01.123.log" };
        foreach (var name in archives.Concat(unrelated)) { File.WriteAllText(Path.Combine(directory, name), name); }
        using var host = fixture.Build();
        fixture.Logging.Logger.LogInformation("current");
        Assert.IsFalse(File.Exists(Path.Combine(directory, archives[0])));
        foreach (var name in archives.Skip(1).Concat(unrelated)) { Assert.AreEqual(name, File.ReadAllText(Path.Combine(directory, name))); }
        Assert.IsTrue(File.Exists(fixture.TodayFile));
    }

    [TestMethod]
    public async Task HostShutdownAndServiceDisposalCanStillLogAndOuterDisposalIsIdempotent()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddHostedService<ShutdownService>();
        using (var host = builder.Build())
        {
            await host.StartAsync();
            await host.StopAsync();
        }
        fixture.Logging.Logger.LogInformation("after host disposal");
        fixture.Logging.Dispose();
        fixture.Logging.Dispose();
        fixture.Logging.Flush();
        fixture.Logging.Flush();
        var text = File.ReadAllText(fixture.TodayFile);
        StringAssert.Contains(text, "service start");
        StringAssert.Contains(text, "service stop");
        StringAssert.Contains(text, "service dispose");
        StringAssert.Contains(text, "after host disposal");
    }

    [TestMethod]
    public void HostInstancesOwnIndependentFactoriesAndNeverConfigureGlobalNLog()
    {
        var global = NLog.LogManager.Configuration;
        using var first = new LoggingFixture();
        using var second = new LoggingFixture();
        using var firstHost = first.Build();
        using var secondHost = second.Build();
        firstHost.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>().LogInformation("first");
        secondHost.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>().LogInformation("second-before");
        firstHost.Dispose();
        first.Logging.Dispose();
        secondHost.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>().LogInformation("second-after");
        CollectionAssert.AreEqual(new[] { "second-before", "second-after" }, second.Messages());
        Assert.AreSame(global, NLog.LogManager.Configuration);
    }

    [TestMethod]
    public async Task ConcurrentHostsWriteOnlyToTheirOwnFactories()
    {
        using var first = new LoggingFixture();
        using var second = new LoggingFixture();
        await Task.WhenAll(WriteEvents(first, "first"), WriteEvents(second, "second"));
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 100).Select(i => $"first {i}").ToArray(), first.Messages());
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 100).Select(i => $"second {i}").ToArray(), second.Messages());

        static Task WriteEvents(LoggingFixture fixture, string name) => Task.Run(() =>
        {
            using var host = fixture.Build();
            var logger = host.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>();
            for (var i = 0; i < 100; i++) { logger.LogInformation("{Name} {Index}", name, i); }
        });
    }

    [TestMethod]
    public void FatalLoggingUsesCustomLayoutDespiteDisabledMicrosoftFiltersAndSuppressesRepeatedCalls()
    {
        using var fixture = new LoggingFixture(options => options.Layout = new NLog.Layouts.SimpleLayout("${level}|${message}|${exception:format=message}"));
        using var host = fixture.Build(new() { ["Logging:LogLevel:Default"] = "None" });
        host.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>().LogCritical("hidden");
        var error = new InvalidOperationException("fatal detail");
        Parallel.For(0, 10, _ => fixture.Logging.LogFatal(error));
        fixture.Logging.LogFatal(new InvalidOperationException("another detail"));
        fixture.Logging.Flush();
        fixture.Logging.Flush();
        CollectionAssert.AreEqual(new[]
        {
            "Fatal|Application startup or execution failed.|fatal detail",
            "Fatal|Application startup or execution failed.|another detail"
        }, fixture.Lines());
    }

    [TestMethod]
    public void BuilderOwnedInstanceIsDisposedWithItsHostAndFiltersCanBeAddedAfterSetup()
    {
        using var capture = new ErrorCapture();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:File:Enabled"] = "false" });
        builder.AddClcLogging("clc-logging-owned-test");
        builder.Logging.AddFilter("Suppressed", LogLevel.None);
        var host = builder.Build();
        var instance = host.Services.GetRequiredService<ClcLogging>();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Suppressed.Child").LogCritical("hidden");
        factory.CreateLogger("App").LogInformation("visible");
        host.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => instance.LogFatal(new InvalidOperationException()));
        Assert.AreEqual(1, capture.Lines().Length);
        StringAssert.Contains(capture.ToString(), "visible");
    }

    [TestMethod]
    public async Task FatalHandlerSuppressesOnlyRepeatedFatalCallsOnTheSameException()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        builder.AddClcLogging(fixture.Logging);
        builder.Services.AddHostedService<FailingService>();
        using var host = builder.Build();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.StartAsync());
        fixture.Logging.LogFatal(error);
        fixture.Logging.LogFatal(error);
        var text = fixture.Text();
        Assert.AreEqual(1, fixture.Lines().Count(line => line.Contains("[FATAL]", StringComparison.Ordinal)));
        // The host's earlier error remains an independent event.
        Assert.AreEqual(2, fixture.Lines().Count(line => line.Contains("System.InvalidOperationException: synthetic startup failure", StringComparison.Ordinal)));
        StringAssert.Contains(text, "synthetic startup failure");
    }

    [TestMethod]
    public void ExistingDirectoryNamesAreLiteralAndNativeFiltersCanReload()
    {
        var root = Path.Combine(Path.GetTempPath(), "Clc.Logging.Tests", Guid.NewGuid().ToString("N"));
        var application = Path.Combine(root, "literal-${level}");
        try
        {
            using var logging = ClcLogging.CreateForDirectory(application);
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:LogLevel:App"] = "Debug" });
            builder.AddClcLogging(logging);
            using var host = builder.Build();
            builder.Configuration["Logging:LogLevel:App"] = "None";
            ((IConfigurationRoot)builder.Configuration).Reload();
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogDebug("hidden");
            builder.Configuration["Logging:LogLevel:App"] = "Debug";
            ((IConfigurationRoot)builder.Configuration).Reload();
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogDebug("enabled again");
            host.Dispose();
            logging.Dispose();
            var path = Directory.GetFiles(Path.Combine(application, "Logs"), "*.log").Single();
            StringAssert.StartsWith(Path.GetFileName(path), "literal-${level}-");
            StringAssert.Contains(File.ReadAllText(path), "enabled again");
            Assert.IsFalse(File.ReadAllText(path).Contains("hidden", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("synthetic startup failure");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ShutdownService(ILogger<ShutdownService> logger) : IHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) { logger.LogInformation("service start"); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) { logger.LogInformation("service stop"); return Task.CompletedTask; }
        public void Dispose() => logger.LogInformation("service dispose");
    }
}
