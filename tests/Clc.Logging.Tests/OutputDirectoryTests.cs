using System.Diagnostics;
using Clc.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NLog.Filters;
using NLog.Layouts;
using NLog.Targets;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class OutputDirectoryTests
{
    [TestMethod]
    [DataRow("clc", "clc-api", "clc-api", null)]
    [DataRow("clc-apps", "clc-api", "clc-api", null)]
    [DataRow("clc-apps", "sms-renewal", "sms-renewal-preview", "Worker-2")]
    public void WebUsesTheEffectiveNestedRootAndPreservesApplicationFilters(string parent, string defaultName, string id, string? subdirectory)
    {
        using var fixture = new LoggingFixture(applicationName: Path.Combine(parent, id));
        var root = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        var paths = ConfigurationFixture.Paths(root);
        var builder = WebApplication.CreateBuilder();
        ConfigurationFixture.Initialize(builder, paths, applicationDirectoryName: defaultName);
        builder.Logging.ClearProviders();
        builder.AddClcLogging(options =>
        {
            options.File.Subdirectory = subdirectory;
            options.ConfigureNLog = configuration =>
            {
                configuration.LoggingRules.Single().Filters.Add(new WhenMethodFilter(entry =>
                    entry.LoggerName == "Microsoft.AspNetCore.Hosting.Diagnostics" &&
                    Equals(entry.Properties["EventId"], 6) ? FilterResult.Ignore : FilterResult.Log));
            };
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var output = subdirectory is null ? Path.Combine(root, "Logs") : Path.Combine(root, "Logs", subdirectory);
        using (var app = builder.Build())
        {
            var logging = app.Services.GetRequiredService<ClcLogging>();
            Assert.AreEqual(id, logging.ApplicationName);
            Assert.AreEqual(output, logging.DirectoryPath);
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
            logger.LogInformation("synthetic private URL");
            logger.LogError(new EventId(6), "synthetic startup detail");
            logger.LogWarning(new EventId(7), "safe diagnostic");
        }
        CollectionAssert.AreEquivalent(new[]
        {
            paths.ConfigurationFilePath, Path.Combine(output, ".clc-logging-writer.lock"),
            Path.Combine(output, Path.GetFileName(fixture.TodayFile))
        }, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        StringAssert.EndsWith(File.ReadAllLines(Directory.GetFiles(output, "*.log").Single()).Single(), " - safe diagnostic");
    }

    [TestMethod]
    public void RequestCategoryUsesManagedOutputAndKeepsOtherCategoriesOnTheApplicationTarget()
    {
        var console = new MemoryTarget("application") { Layout = "${message}" };
        using var fixture = new LoggingFixture(options =>
        {
            options.File.Subdirectory = "Requests";
            options.ConfigureNLog = configuration =>
            {
                configuration.LoggingRules.Single().LoggerNamePattern = "Clc.Api.RequestLoggingMiddleware";
                configuration.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, console);
            };
        });
        using var host = fixture.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("App").LogInformation("operational");
        factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").LogInformation("synthetic raw URL");
        factory.CreateLogger("Clc.Api.RequestLoggingMiddleware").LogInformation("GET /items/{Route}", "{id}");
        CollectionAssert.AreEqual(new[] { "GET /items/{id}" }, fixture.Messages());
        CollectionAssert.AreEqual(new[] { "operational", "GET /items/{id}" }, console.Logs.ToArray());
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!, Path.GetFileName(fixture.TodayFile))));
    }

    [TestMethod]
    public void CallerKeepsBootstrapDirectoryOnFailureAndUsesFinalSelectionAfterRetry()
    {
        using var capture = new ErrorCapture();
        using var fixture = new LoggingFixture(applicationName: Path.Combine("clc-apps", "clc-api-preview"));
        var logs = fixture.Logging.DirectoryPath;
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(logs)!);
        var name = "Bootstrap";
        using var logging = ClcLogging.Create(paths, options => options.File.Subdirectory = name);
        var logger = logging.Logger;
        var builder = fixture.Builder();
        name = "../Config";
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddClcLogging(logging));
        Assert.AreEqual(Path.Combine(logs, "Bootstrap"), logging.DirectoryPath);
        logger.LogWarning("before registration");
        Assert.IsFalse(Directory.Exists(logs));
        name = "Worker";
        builder.AddClcLogging(logging);
        logger.LogInformation("before build");
        using (var host = builder.Build()) { logger.LogInformation("during host"); }
        logger.LogInformation("after host");
        logging.Dispose();
        logger.LogInformation("after owner");
        Assert.AreEqual(Path.Combine(logs, "Worker"), logging.DirectoryPath);
        StringAssert.EndsWith(capture.Lines().Single(), " - before registration");
        var file = Directory.GetFiles(logs, "*.log", SearchOption.AllDirectories).Single();
        Assert.AreEqual(logging.DirectoryPath, Path.GetDirectoryName(file));
        CollectionAssert.AreEqual(new[] { "before build", "during host", "after host" },
            File.ReadAllLines(file).Select(line => line.Split(" - ").Last()).ToArray());
    }

    [TestMethod]
    public void UnsafeNamesFailBeforeNativeCallbacksOrHostChanges()
    {
        using var fixture = new LoggingFixture();
        var builder = fixture.Builder();
        var paths = ConfigurationFixture.Paths(Path.GetDirectoryName(fixture.Logging.DirectoryPath)!);
        var original = builder.Services.ToArray();
        foreach (var name in new[]
        {
            "", ".", "..", " ", " Worker", "Worker.", "Worker ", "A/B", @"A\B", @"C:\Temp", "C:Logs", "/tmp", @"\\host\logs",
            "%2e%2e", "%2f", "${shortdate}", "A\0B", "a|b", "a*", "a:b", "a?", "con", "NUL", "Aux.log", "PRN",
            "com1", "COM¹", "lPt9", "CONOUT$", ".clc-logging-writer.lock", "2000-01-01.log", new string('a', 256)
        })
        {
            void Configure(ClcLoggingOptions options)
            {
                options.File.Subdirectory = name;
                options.ConfigureNLog = _ => Assert.Fail("Unexpected callback");
            }
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddClcLogging(paths, Configure), name);
            StringAssert.Contains(error.Message, "File.Subdirectory");
            CollectionAssert.AreEqual(original, builder.Services.ToArray());
        }
        Assert.IsFalse(Directory.Exists(fixture.Logging.DirectoryPath));
        builder.AddClcLogging(paths, o => o.File.Subdirectory = "Worker_1");
        using var host = builder.Build();
        host.Services.GetRequiredService<ClcLogging>().Logger.LogInformation("valid");
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Logging.DirectoryPath, "Worker_1", Path.GetFileName(fixture.TodayFile))));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LinkedDirectoryFallsBackWithoutCleaningAndRecovers(bool linkParent)
    {
        using var capture = new ErrorCapture();
        using var fixture = new LoggingFixture(options => options.File.Subdirectory = "Worker");
        var output = fixture.Logging.DirectoryPath;
        var logs = Path.GetDirectoryName(output)!;
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(logs)!, "History")).FullName;
        var link = linkParent ? logs : output;
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var expired = Path.Combine(other, "2000-01-01.log");
        File.WriteAllText(expired, "history");
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/d", "/c", "mklink", "/J", link, other },
                CreateNoWindow = true,
                RedirectStandardOutput = true
            })!;
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode);
        }
        else { Directory.CreateSymbolicLink(link, other); }
        using var host = fixture.Build();
        fixture.Logging.Logger.LogInformation("blocked");
        StringAssert.EndsWith(capture.Lines().Single(), " - blocked");
        Assert.AreEqual(expired, Directory.GetFileSystemEntries(other).Single());
        Directory.Delete(link);
        fixture.Logging.Logger.LogInformation("recovered");
        CollectionAssert.AreEqual(new[] { "recovered" }, fixture.Messages());
        Assert.AreEqual(1, capture.Lines().Length);
    }

    [TestMethod]
    public void NamedResetOnlyCleansClosedDailyFilesInItsOwnDirectory()
    {
        using var fixture = new LoggingFixture(options =>
        {
            options.File.Subdirectory = "Worker";
            options.ConfigureNLog = configuration => configuration.FindTargetByName<FileTarget>("file")!.DeleteOldFileOnStartup = true;
        });
        var worker = fixture.Logging.DirectoryPath;
        var logs = Path.GetDirectoryName(worker)!;
        var protectedFiles = new[]
        {
            Path.Combine(logs, "2000-01-01.log"), Path.Combine(logs, "Web", "2000-01-01.log"),
            Path.Combine(worker, "History", "2000-01-01.log"), Path.Combine(worker, "overdrive-service-2000-01-01.log")
        };
        foreach (var path in protectedFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "preserved");
        }
        var recent = Path.Combine(worker, "2099-01-01.log");
        File.WriteAllText(recent, "reset");
        File.WriteAllText(fixture.TodayFile, "reset");
        using (var host = fixture.Build()) { fixture.Logging.Logger.LogInformation("fresh"); }
        fixture.Logging.Dispose();
        StringAssert.EndsWith(File.ReadAllLines(fixture.TodayFile).Single(), " - fresh");
        Assert.IsFalse(File.Exists(recent));
        foreach (var path in protectedFiles) { Assert.AreEqual("preserved", File.ReadAllText(path)); }
    }

    [TestMethod]
    public void UnixFileLinksCannotRedirectLockOrDailyOutput()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var capture = new ErrorCapture();
        using var fixture = new LoggingFixture(options => options.File.Subdirectory = "Worker");
        var worker = Directory.CreateDirectory(fixture.Logging.DirectoryPath);
        var other = Path.Combine(worker.Parent!.FullName, "history");
        var lease = Path.Combine(worker.FullName, ".clc-logging-writer.lock");
        var expired = Path.Combine(worker.FullName, "2000-01-01.log");
        File.WriteAllText(other, "history");
        File.CreateSymbolicLink(lease, other);
        File.CreateSymbolicLink(expired, other);
        File.CreateSymbolicLink(fixture.TodayFile, other);
        using var host = fixture.Build();
        fixture.Logging.Logger.LogInformation("blocked lock");
        File.Delete(lease);
        fixture.Logging.Logger.LogInformation("blocked file");
        File.Delete(fixture.TodayFile);
        fixture.Logging.Logger.LogInformation("recovered");
        Assert.AreEqual(2, capture.Lines().Length);
        StringAssert.EndsWith(capture.Lines()[0], " - blocked lock");
        StringAssert.EndsWith(capture.Lines()[1], " - blocked file");
        Assert.AreEqual("history", File.ReadAllText(other));
        Assert.AreEqual(other, new FileInfo(expired).LinkTarget);
        StringAssert.EndsWith(File.ReadAllLines(fixture.TodayFile).Single(), " - recovered");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("service.log")]
    public void NamedWriterCannotResetRootAndLegacyOverrideCannotBypassNamedLease(string? customName)
    {
        using var capture = new ErrorCapture();
        string? workerFile = null;
        using var fixture = new LoggingFixture(options =>
        {
            options.File.Subdirectory = "Worker";
            if (customName is not null)
            {
                options.ConfigureNLog = configuration =>
                {
                    var file = configuration.FindTargetByName<FileTarget>("file")!;
                    file.FileName = Layout.FromLiteral(workerFile!);
                    file.KeepFileOpen = false;
                };
            }
        });
        workerFile = customName is null ? fixture.TodayFile : Path.Combine(fixture.Logging.DirectoryPath, customName);
        var logs = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        var root = Path.GetDirectoryName(logs)!;
        var webFile = Path.Combine(logs, Path.GetFileName(fixture.TodayFile));
        using var worker = fixture.Build();
        fixture.Logging.Logger.LogInformation("worker");
        File.WriteAllText(webFile, "web");
        var expired = Path.Combine(fixture.Logging.DirectoryPath, "2000-01-01.log");
        File.WriteAllText(expired, "untouched");

        using var named = Redirect("Other", webFile);
        named.Services.GetRequiredService<ClcLogging>().Logger.LogInformation("outside selection");
        Assert.AreEqual("web", File.ReadAllText(webFile));
        using var legacy = Redirect(null, workerFile);
        var logger = legacy.Services.GetRequiredService<ClcLogging>().Logger;
        logger.LogInformation("competing");
        Assert.AreEqual(2, capture.Lines().Length);
        StringAssert.EndsWith(capture.Lines()[0], " - outside selection");
        StringAssert.EndsWith(capture.Lines()[1], " - competing");
        worker.Dispose();
        fixture.Logging.Dispose();
        StringAssert.EndsWith(File.ReadAllLines(workerFile).Single(), " - worker");
        logger.LogInformation("acquired");
        legacy.Dispose();
        StringAssert.EndsWith(File.ReadAllLines(workerFile).Single(), " - acquired");
        Assert.AreEqual("untouched", File.ReadAllText(expired));
        Assert.AreEqual("web", File.ReadAllText(webFile));

        IHost Redirect(string? name, string path)
        {
            var builder = fixture.Builder();
            builder.AddClcLogging(ConfigurationFixture.Paths(root), options =>
            {
                options.File.Subdirectory = name;
                options.ConfigureNLog = configuration =>
                {
                    var file = configuration.FindTargetByName<FileTarget>("file")!;
                    file.FileName = Layout.FromLiteral(path);
                    file.DeleteOldFileOnStartup = true;
                };
            });
            return builder.Build();
        }
    }
}
