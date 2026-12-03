using Clc.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using var logging = ClcLogging.CreateForDirectory(args[0], options =>
{
    options.File.MaxFileSizeBytes = 1024;
    options.File.MaxArchiveFiles = 20;
});
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.AddClcLogging(logging);
using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Child");
Console.WriteLine("READY");
while (Console.ReadLine() is { } command && command != "EXIT")
{
    if (!command.StartsWith("WRITE ", StringComparison.Ordinal)) { throw new ArgumentException("Unknown test command."); }
    logger.LogInformation("{Message}", command[6..]);
    logging.Flush();
    Console.WriteLine("DONE");
}
