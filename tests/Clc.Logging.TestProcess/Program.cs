using Clc.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

NLog.LogFactory? factory = null;
using var logging = ClcLogging.CreateForDirectory(args[0], options =>
{
    options.File.Subdirectory = args.ElementAtOrDefault(1);
    options.ConfigureNLog = configuration => factory = configuration.LogFactory;
});
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.AddClcLogging(logging);
using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Child");
Console.WriteLine("READY");
while (Console.ReadLine() is { } command && command != "EXIT")
{
    if (command.StartsWith("DATED ", StringComparison.Ordinal))
    {
        var date = DateTime.ParseExact(command[6..16], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        factory!.GetLogger("Child").Log(new NLog.LogEventInfo(NLog.LogLevel.Info, "Child", command[17..]) { TimeStamp = date });
    }
    else if (command.StartsWith("WRITE ", StringComparison.Ordinal)) { logger.LogInformation("{Message}", command[6..]); }
    else { throw new ArgumentException("Unknown test command."); }
    logging.Flush();
    Console.WriteLine("DONE");
}
