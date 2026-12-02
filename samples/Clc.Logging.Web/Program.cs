using Clc.Configuration;
using Clc.Logging;
using Microsoft.Extensions.Logging;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
{
    Console.Error.WriteLine("Usage: Clc.Logging.Web <absolute-application-directory>");
    return 1;
}

var builder = WebApplication.CreateBuilder();
var paths = ConfigurationFixture.InitializeSample(builder, args[0]);
if (paths is null) { return 1; }
// Normal startup calls builder.AddClcConfiguration("clc-my-web") first.
// Existing framework providers remain alongside NLog; plaintext goes to Logs/*.log.
builder.AddClcLogging();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using (var app = builder.Build())
{
    var logging = app.Services.GetRequiredService<ClcLogging>();
    if (!ReferenceEquals(paths, builder.GetClcApplicationPaths()) ||
        logging.DirectoryPath != Path.Combine(paths.ApplicationDataDirectory, "Logs") ||
        logging.ApplicationName != Path.GetFileName(paths.ApplicationDataDirectory)) {
        throw new InvalidOperationException("Web did not reuse configured application paths.");
    }
    app.MapGet("/", (ILoggerFactory factory) =>
    {
        var logger = factory.CreateLogger("Web.Sample");
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "web-smoke" });
        logger.LogInformation(new EventId(20, "WebRequest"), "Web served {Count}", 1);
        return "ok";
    });
    await app.StartAsync();
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    if (await client.GetStringAsync(app.Urls.Single()) != "ok") { throw new InvalidOperationException("Unexpected HTTP response."); }
    await app.StopAsync();
}
Console.WriteLine("Web package consumer passed.");
return 0;
