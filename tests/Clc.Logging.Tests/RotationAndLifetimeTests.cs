using System.Globalization;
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
    public void SameDayWritesAppendToOneFileInOrder()
    {
        using var fixture = new LoggingFixture();
        using var host = fixture.Build();
        var logger = host.Services.GetRequiredService<ILogger<RotationAndLifetimeTests>>();
        var payload = new string('x', 600);
        for (var i = 0; i < 30; i++) { logger.LogInformation("Event {Index} {Payload}", i, payload); }
        Assert.AreEqual(fixture.TodayFile, Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").Single());
        CollectionAssert.AreEqual(Enumerable.Range(0, 30).Select(i => $"Event {i} {payload}").ToArray(), fixture.Messages());
    }

    [TestMethod]
    [DataRow("records")]
    [DataRow("rec[0]+.${level}")]
    public void AgeRetentionRemovesOnlyExpiredConventionalFiles(string app)
    {
        // Unix also permits wildcard characters in the directory name.
        if (!OperatingSystem.IsWindows() && app.Contains('[')) { app += "*?"; }
        using var fixture = new LoggingFixture(applicationName: app);
        var directory = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var expired = new[] { "2000-02-29.log", "2000-01-01.log" };
        var unrelated = new[]
        {
            "notes.log", $"{app}-2000-01-01.log", $"{app}-2000-01-01.001.log", "2000-01-01.001.log",
            "2001-02-29.log", "2000-1-01.log", "2000-01-02.LOG", "2000-01-03.txt"
        };
        foreach (var name in expired.Concat(unrelated).Append(Path.GetFileName(fixture.TodayFile)))
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllText(path, name + Environment.NewLine);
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
    public void RestartAppendsPastTheFormerDefaultSizeLimit()
    {
        using var fixture = new LoggingFixture();
        Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        const long previousSize = 50 * 1024 * 1024 + 1;
        using (var file = File.Create(fixture.TodayFile)) { file.SetLength(previousSize); }
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("after restart"); }
        fixture.Logging.Dispose();
        Assert.AreEqual(fixture.TodayFile, Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").Single());
        using var stream = File.OpenRead(fixture.TodayFile);
        stream.Position = previousSize;
        using var reader = new StreamReader(stream);
        StringAssert.Contains(reader.ReadToEnd(), "after restart");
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
        using var host = fixture.Build(new() { ["Logging:File:RetentionDays"] = "1" });
        var logger = config!.LogFactory.GetLogger("App");
        for (var day = 1; day <= 3; day++)
        {
            logger.Log(new NLog.LogEventInfo(NLog.LogLevel.Info, "App", $"day {day}") { TimeStamp = new DateTime(2000, 1, day) });
        }
        CollectionAssert.AreEquivalent(new[] { "day 1", "day 2", "day 3" }, fixture.Messages());
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    public void NativeArchiveLimitCannotDeleteUnrelatedFilesOrOverrideRetention(int limit, bool reset)
    {
        NLog.Targets.FileTarget? target = null;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            target = configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!;
            target.MaxArchiveFiles = limit;
            target.DeleteOldFileOnStartup = reset;
            if (reset) { target.KeepFileOpen = false; }
        });
        var directory = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var today = DateTime.Today;
        string Daily(int offset) => Path.Combine(directory.FullName, today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        var protectedNames = new[] { "notes.log", "2000-02-30.log", "report.001.log", "test-app-2000-01-01.log", "2000-01-01.001.log" };
        void AssertProtectedFiles()
        {
            foreach (var name in protectedNames) { Assert.AreEqual(name, File.ReadAllText(Path.Combine(directory.FullName, name))); }
        }

        foreach (var name in protectedNames) { File.WriteAllText(Path.Combine(directory.FullName, name), name); }
        File.WriteAllText(Daily(-3), "expired");
        File.WriteAllText(Daily(-2), "cutoff");
        File.WriteAllText(Daily(-1), "recent");
        File.WriteAllText(Daily(0), "previous" + Environment.NewLine);

        using (var host = fixture.Build(new() { ["Logging:File:RetentionDays"] = "2" }))
        {
            fixture.Logging.Logger.LogInformation("first");
            AssertProtectedFiles();
            Assert.IsFalse(File.Exists(Daily(-3)));
            if (reset)
            {
                Assert.IsFalse(File.Exists(Daily(-2)));
                Assert.IsFalse(File.Exists(Daily(-1)));
                File.WriteAllText(Daily(-1), "recent");
            }
            else { Assert.AreEqual("cutoff", File.ReadAllText(Daily(-2))); }
            Assert.IsNotNull(target);
            Assert.AreEqual(-1, target.MaxArchiveFiles);
            fixture.Logging.Logger.LogInformation("second");
        }
        fixture.Logging.Dispose();
        Assert.AreEqual(limit, target.MaxArchiveFiles);
        Assert.AreEqual(reset, target.DeleteOldFileOnStartup);
        Assert.AreEqual("recent", File.ReadAllText(Daily(-1)));
        AssertProtectedFiles();
        var lines = File.ReadAllLines(Daily(0));
        Assert.AreEqual(reset ? 2 : 3, lines.Length);
        if (!reset) { Assert.AreEqual("previous", lines[0]); }
        StringAssert.EndsWith(lines[^2], " - first");
        StringAssert.EndsWith(lines[^1], " - second");
    }

    [TestMethod]
    public void PendingStartupResetWaitsForWriterOwnershipAndRunsOnlyOnce()
    {
        using var capture = new ErrorCapture();
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            var file = configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!;
            file.MaxArchiveFiles = 1;
            file.DeleteOldFileOnStartup = true;
            file.KeepFileOpen = false;
        });
        var blocker = Directory.CreateDirectory(Path.Combine(fixture.Logging.DirectoryPath, ".clc-logging-writer.lock"));
        var expired = Path.Combine(fixture.Logging.DirectoryPath, "2000-01-01.log");
        var notes = Path.Combine(fixture.Logging.DirectoryPath, "notes.log");
        File.WriteAllText(fixture.TodayFile, "previous");
        File.WriteAllText(expired, "expired");
        File.WriteAllText(notes, "untouched");
        using (var host = fixture.Build())
        {
            fixture.Logging.Logger.LogInformation("blocked");
            Assert.AreEqual("previous", File.ReadAllText(fixture.TodayFile));
            Assert.AreEqual("expired", File.ReadAllText(expired));
            Assert.AreEqual("untouched", File.ReadAllText(notes));
            blocker.Delete();
            fixture.Logging.Logger.LogInformation("recovered");
            fixture.Logging.Logger.LogInformation("next");
        }
        fixture.Logging.Dispose();
        StringAssert.EndsWith(capture.Lines().Single(), " - blocked");
        Assert.IsFalse(File.Exists(expired));
        Assert.AreEqual("untouched", File.ReadAllText(notes));
        var lines = File.ReadAllLines(fixture.TodayFile);
        Assert.AreEqual(2, lines.Length);
        StringAssert.EndsWith(lines[0], " - recovered");
        StringAssert.EndsWith(lines[1], " - next");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StartupDeletionOnlyResetsOwnedLogs(bool wrapFileName)
    {
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            var file = configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!;
            if (wrapFileName) { file.FileName = new NLog.Layouts.CompoundLayout { Layouts = { file.FileName } }; }
            file.DeleteOldFileOnStartup = true;
            file.KeepFileOpen = false;
        });
        var directory = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var unrelated = Path.ChangeExtension(fixture.TodayFile, ".001.log");
        var notes = Path.Combine(directory.FullName, "notes.log");
        var old = Path.Combine(directory.FullName, DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        File.WriteAllText(unrelated, "operator notes");
        File.WriteAllText(notes, "more notes");
        File.WriteAllText(old, "old daily file");
        File.WriteAllText(fixture.TodayFile, "old active file");
        using (var host = fixture.Build())
        {
            fixture.Logging.Logger.LogInformation("fresh");
            fixture.Logging.Logger.LogInformation("second");
        }
        fixture.Logging.Dispose();
        Assert.AreEqual("operator notes", File.ReadAllText(unrelated));
        Assert.AreEqual("more notes", File.ReadAllText(notes));
        Assert.IsFalse(File.Exists(old));
        var lines = File.ReadAllLines(fixture.TodayFile);
        Assert.AreEqual(2, lines.Length);
        StringAssert.EndsWith(lines[0], " - fresh");
        StringAssert.EndsWith(lines[1], " - second");
    }

    [TestMethod]
    [DataRow("custom.log")]
    [DataRow("other/2000-01-01.log")]
    public void CustomStartupPathResetsOnlyTheRequestedFile(string relativePath)
    {
        string? output = null;
        using var fixture = new LoggingFixture(options => options.ConfigureNLog = configuration =>
        {
            var file = configuration.FindTargetByName<NLog.Targets.FileTarget>("file")!;
            file.FileName = NLog.Layouts.Layout.FromLiteral(output!);
            file.DeleteOldFileOnStartup = true;
        });
        output = Path.GetFullPath(relativePath, fixture.Logging.DirectoryPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var numbered = Path.ChangeExtension(output, ".001.log");
        File.WriteAllText(output, "previous");
        File.WriteAllText(numbered, "numbered");
        File.WriteAllText(fixture.TodayFile, "daily");
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("fresh"); }
        fixture.Logging.Dispose();
        Assert.AreEqual("numbered", File.ReadAllText(numbered));
        Assert.AreEqual("daily", File.ReadAllText(fixture.TodayFile));
        StringAssert.EndsWith(File.ReadAllLines(output).Single(), " - fresh");
    }

    [TestMethod]
    public void RetentionUsesFilenameDatesAndKeepsTheCutoffDay()
    {
        using var fixture = new LoggingFixture();
        var directory = fixture.Logging.DirectoryPath;
        Directory.CreateDirectory(directory);
        var today = DateTime.Today;
        string LogPath(int offset) => Path.Combine(directory, today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        File.WriteAllText(LogPath(-3), "recently restored");
        var retained = new[] { LogPath(-2), LogPath(-1), LogPath(1) };
        foreach (var path in retained)
        {
            File.WriteAllText(path, "keep");
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-40));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40));
        }

        using var host = fixture.Build(new() { ["Logging:File:RetentionDays"] = "2" });
        fixture.Logging.Logger.LogInformation("current");
        Assert.IsFalse(File.Exists(LogPath(-3)));
        foreach (var path in retained) { Assert.AreEqual("keep", File.ReadAllText(path)); }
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
            Assert.AreEqual(DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".log", Path.GetFileName(path));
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
