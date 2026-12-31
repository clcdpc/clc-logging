using Clc.Configuration;
using Clc.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Layouts;
using NLog.Targets;

// Only the fixture needs an absolute temporary root. Normal startup uses
// builder.AddClcConfiguration("clc-scheduler-worker") before AddClcLogging().
if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--custom-layout") || !Path.IsPathFullyQualified(args[0]))
{
    Console.Error.WriteLine("Usage: Clc.Logging.Worker <absolute-application-directory> [--custom-layout]");
    return 1;
}

var builder = Host.CreateApplicationBuilder();
var paths = ConfigurationFixture.InitializeSample(builder, args[0]);
if (paths is null) { return 1; }
MemoryTarget? additional = null;
if (args.Length == 2)
{
    additional = new MemoryTarget("package-check") { Layout = "${message}" };
    builder.AddClcLogging(options =>
    {
        options.Layout = new SimpleLayout("${level} | ${logger} | ${message} | ${event-properties:EventId} | ${scopeproperty:CorrelationId}");
        options.File.Subdirectory = "Worker";
        options.ConfigureNLog = configuration => configuration.AddRuleForAllLevels(additional);
    });
}
else
{
    builder.AddClcLogging();
}
builder.Services.AddHostedService<Worker>();
using (var host = builder.Build())
{
    var logging = host.Services.GetRequiredService<ClcLogging>();
    var logs = Path.Combine(paths.ApplicationDataDirectory, "Logs");
    if (!ReferenceEquals(paths, builder.GetClcApplicationPaths()) ||
        logging.DirectoryPath != (additional is null ? logs : Path.Combine(logs, "Worker")) ||
        logging.ApplicationName != Path.GetFileName(paths.ApplicationDataDirectory)) {
        throw new InvalidOperationException("Worker did not reuse configured application paths.");
    }
    await host.RunAsync();
}
if (additional is not null && !additional.Logs.Contains("Worker disposed"))
{
    throw new InvalidOperationException("Native NLog target lost the Worker disposal event.");
}
Console.WriteLine("Worker package consumer passed.");
return 0;

sealed class Worker(ILogger<Worker> logger, IHostApplicationLifetime lifetime) : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "worker-smoke" });
        logger.LogInformation(new EventId(10, "WorkerStarted"), "Worker processed {Count}", 3);
        lifetime.ApplicationStarted.Register(lifetime.StopApplication);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Worker stopping");
        return Task.CompletedTask;
    }

    public void Dispose() => logger.LogInformation("Worker disposed");
}
