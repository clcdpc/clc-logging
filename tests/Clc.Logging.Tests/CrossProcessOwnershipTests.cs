using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class CrossProcessOwnershipTests
{
    [TestMethod]
    public void WebAndWorkerRollIndependentlyAndHandOffOnlyTheirOwnDestination()
    {
        using var fixture = new LoggingFixture(applicationName: Path.Combine("clc-apps", "overdrive-weeder"));
        var logs = fixture.Logging.DirectoryPath;
        var root = Path.GetDirectoryName(logs)!;
        var workerLogs = Directory.CreateDirectory(Path.Combine(logs, "Worker")).FullName;
        var unrelated = Path.Combine(fixture.Root, "CLC");
        var unrelatedLogs = Directory.CreateDirectory(Path.Combine(unrelated, "overdrive-weeder", "Logs"));
        var unrelatedFile = Path.Combine(unrelatedLogs.FullName, "2000-01-01.log");
        File.WriteAllText(unrelatedFile, "unrelated");
        var expiredWeb = Path.Combine(logs, "2000-01-01.log");
        var expiredWorker = Path.Combine(workerLogs, "2000-01-01.log");
        var history = Path.Combine(logs, "overdrive-service-2000-01-01.log");
        File.WriteAllText(expiredWeb, "web");
        File.WriteAllText(expiredWorker, "worker");
        File.WriteAllText(history, "history");

        using var web = new Child(root);
        using var worker = new Child(root, "Worker");
        using var nextWeb = new Child(root);
        using var nextWorker = new Child(root, "Worker");
        web.Write("evt-web", "2099-06-01");
        Assert.IsFalse(File.Exists(expiredWeb));
        Assert.AreEqual("worker", File.ReadAllText(expiredWorker));
        File.WriteAllText(expiredWeb, "web again");
        worker.Write("evt-worker", "2099-06-01");
        Assert.IsFalse(File.Exists(expiredWorker));
        Assert.AreEqual("web again", File.ReadAllText(expiredWeb));
        foreach (var directory in new[] { logs, workerLogs })
        {
            Assert.IsTrue(File.Exists(Path.Combine(directory, ".clc-logging-writer.lock")));
        }

        Parallel.Invoke(() => web.Write("evt-web-roll", "2099-06-02"), () => worker.Write("evt-worker-roll", "2099-06-02"));
        nextWeb.Write("evt-web-blocked", "2099-06-02");
        nextWorker.Write("evt-worker-blocked", "2099-06-02");
        Assert.AreEqual("", web.Exit());
        nextWeb.Write("evt-web-new", "2099-06-02");
        nextWorker.Write("evt-worker-still-blocked", "2099-06-02");
        worker.Write("evt-worker-still-owner", "2099-06-02");
        worker.Kill();
        nextWorker.Write("evt-worker-new", "2099-06-02");
        AssertEvents(["evt-web-blocked"], nextWeb.Exit());
        AssertEvents(["evt-worker-blocked", "evt-worker-still-blocked"], nextWorker.Exit());
        Assert.AreEqual("history", File.ReadAllText(history));
        CollectionAssert.AreEqual(new[] { unrelatedFile }, Directory.GetFiles(unrelated, "*", SearchOption.AllDirectories));
        Assert.AreEqual("unrelated", File.ReadAllText(unrelatedFile));
        AssertEvents(["evt-web"], File.ReadAllText(Path.Combine(logs, "2099-06-01.log")));
        AssertEvents(["evt-worker"], File.ReadAllText(Path.Combine(workerLogs, "2099-06-01.log")));
        AssertEvents(["evt-web-roll", "evt-web-new"], File.ReadAllText(Path.Combine(logs, "2099-06-02.log")));
        AssertEvents(["evt-worker-roll", "evt-worker-still-owner", "evt-worker-new"],
            File.ReadAllText(Path.Combine(workerLogs, "2099-06-02.log")));
    }

    [TestMethod]
    public void OverlapPreservesTheDailyFileAndHandsOffAfterNormalExit()
    {
        using var fixture = new LoggingFixture();
        var directory = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        using var first = new Child(directory);
        using var second = new Child(directory);
        var fileEvents = new List<string>();
        var stderrEvents = new List<string>();

        first.Write("evt-first");
        var expired = Path.Combine(fixture.Logging.DirectoryPath, "2000-01-01.log");
        File.WriteAllText(expired, "canary");
        var before = Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").ToDictionary(path => path, ReadBytes);
        second.Write("evt-overlap-1");
        stderrEvents.Add("evt-overlap-1");
        CollectionAssert.AreEquivalent(before.Keys.ToArray(), Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log"));
        foreach (var (path, bytes) in before) { CollectionAssert.AreEqual(bytes, ReadBytes(path), path); }

        for (var i = 0; i < 4; i++)
        {
            var message = $"evt-large-{i}-" + new string('x', 700);
            first.Write(message);
            fileEvents.Add(message);
        }
        fileEvents.Insert(0, "evt-first");
        Assert.IsTrue(File.Exists(expired));

        before = Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").ToDictionary(path => path, ReadBytes);
        second.Write("evt-overlap-2");
        stderrEvents.Add("evt-overlap-2");
        CollectionAssert.AreEquivalent(before.Keys.ToArray(), Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log"));
        foreach (var (path, bytes) in before) { CollectionAssert.AreEqual(bytes, ReadBytes(path), path); }

        Assert.AreEqual(string.Empty, first.Exit());
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Logging.DirectoryPath, ".clc-logging-writer.lock")));
        second.Write("evt-second");
        fileEvents.Add("evt-second");
        var stderr = second.Exit();
        Assert.IsFalse(File.Exists(expired));
        Assert.AreEqual(fixture.TodayFile, Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").Single());
        AssertEvents(stderrEvents, stderr);
        AssertEvents(fileEvents, fixture.Messages());
        AssertEvents(fileEvents.Concat(stderrEvents), fixture.Messages().Concat(Messages(stderr)));
    }

    [TestMethod]
    public void AbruptExitReleasesPersistentLockFile()
    {
        using var fixture = new LoggingFixture();
        var directory = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        using var first = new Child(directory);
        using var second = new Child(directory);
        first.Write("evt-before-kill");
        second.Write("evt-during-kill");
        first.Kill();
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Logging.DirectoryPath, ".clc-logging-writer.lock")));
        second.Write("evt-after-kill");
        var stderr = second.Exit();
        AssertEvents(["evt-during-kill"], stderr);
        AssertEvents(["evt-before-kill", "evt-after-kill"], fixture.Messages());
        AssertEvents(["evt-before-kill", "evt-during-kill", "evt-after-kill"], fixture.Messages().Concat(Messages(stderr)));
    }

    private static void AssertEvents(IEnumerable<string> expected, string output) => AssertEvents(expected, Messages(output));

    private static void AssertEvents(IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var events = actual.Where(message => message.StartsWith("evt-", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(expected.ToArray(), events, "actual events: " + string.Join(" | ", events));
    }

    private static string[] Messages(string output) => output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line[(line.IndexOf(" - ", StringComparison.Ordinal) + 3)..]).ToArray();

    private static byte[] ReadBytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    private sealed class Child : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
        private readonly Process _process;
        private readonly Task<string> _stderr;

        public Child(string applicationDirectory, string? subdirectory = null)
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var helper = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "../../../../Clc.Logging.TestProcess/bin", configuration, "net10.0", "Clc.Logging.TestProcess.dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(helper);
            start.ArgumentList.Add(applicationDirectory);
            if (subdirectory is not null) { start.ArgumentList.Add(subdirectory); }
            _process = Process.Start(start)!;
            _stderr = _process.StandardError.ReadToEndAsync();
            try { Assert.AreEqual("READY", ReadLine()); }
            catch
            {
                if (!_process.HasExited) { Kill(); }
                _process.Dispose();
                throw;
            }
        }

        public void Write(string message, string? date = null)
        {
            _process.StandardInput.WriteLine(date is null ? $"WRITE {message}" : $"DATED {date} {message}");
            Assert.AreEqual("DONE", ReadLine());
        }

        public string Exit()
        {
            _process.StandardInput.WriteLine("EXIT");
            _process.WaitForExitAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
            Assert.AreEqual(0, _process.ExitCode);
            return _stderr.WaitAsync(Timeout).GetAwaiter().GetResult();
        }

        public void Kill()
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExitAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
        }

        private string? ReadLine() => _process.StandardOutput.ReadLineAsync().WaitAsync(Timeout).GetAwaiter().GetResult();

        public void Dispose()
        {
            if (!_process.HasExited) { Kill(); }
            _process.Dispose();
        }
    }
}
