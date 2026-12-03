using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clc.Logging.Tests;

[TestClass]
public sealed class CrossProcessOwnershipTests
{
    [TestMethod]
    public void OverlapSurvivesRolloverAndHandsOffAfterNormalExit()
    {
        using var fixture = new LoggingFixture();
        var directory = Path.GetDirectoryName(fixture.Logging.DirectoryPath)!;
        using var first = new Child(directory);
        using var second = new Child(directory);
        var fileEvents = new List<string>();
        var stderrEvents = new List<string>();

        first.Write("evt-first");
        var canaries = Enumerable.Range(1, 21).Select(i =>
            Path.Combine(fixture.Logging.DirectoryPath, $"test-app-2000-01-01.{i:000}.log")).ToArray();
        foreach (var path in canaries) { File.WriteAllText(path, "canary"); }
        var before = Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").ToDictionary(path => path, ReadBytes);
        second.Write("evt-overlap-1");
        stderrEvents.Add("evt-overlap-1");
        CollectionAssert.AreEquivalent(before.Keys.ToArray(), Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log"));
        foreach (var (path, bytes) in before) { CollectionAssert.AreEqual(bytes, ReadBytes(path), path); }
        foreach (var path in canaries) { File.Delete(path); }

        for (var i = 0; i < 4; i++)
        {
            var message = $"evt-roll-{i}-" + new string('x', 700);
            first.Write(message);
            fileEvents.Add(message);
        }
        fileEvents.Insert(0, "evt-first");
        Assert.IsTrue(Directory.GetFiles(fixture.Logging.DirectoryPath, "*.log").Length > 1);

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

        public Child(string applicationDirectory)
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

        public void Write(string message)
        {
            _process.StandardInput.WriteLine("WRITE " + message);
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
